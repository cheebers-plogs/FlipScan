using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using Dalamud.Plugin.Services;

namespace FlipScan;

/// <summary>
/// Two-pass flip scanner, mirroring ffxiv_flip_scan.py:
///  1. Screen every marketable item with aggregate calls per datacenter,
///     keep items where the sell world's min price beats a source world's
///     and the sell world has real demand.
///  2. Refine the top candidates with full listings + sale history and
///     compute buy price, realistic list price, net after tax, velocity, risk.
/// </summary>
public sealed class FlipScanner
{
    private const long DaySeconds = 86400;

    private readonly Plugin _plugin;
    private readonly UniversalisClient _client;
    private readonly IPluginLog _log;
    private readonly string _poolCachePath;

    private CancellationTokenSource? _cts;

    public volatile ScanState State = ScanState.Idle;
    public volatile string StatusText = "Idle.";
    public double Progress; // 0..1 while running
    public ScanResult? LastResult { get; private set; }

    // item id -> name, cached on disk (refresh once per patch is plenty)
    private Dictionary<int, string>? _pool;
    private DateTimeOffset _poolFetchedAt;

    // ids the third-party name list does not know about, resolved via the
    // Universalis page title and persisted so we only fetch them once
    private readonly object _nameLock = new();
    private Dictionary<int, string> _nameOverrides = new();
    private readonly string _nameOverridePath;
    private int _nameFillRunning;

    public FlipScanner(Plugin plugin, UniversalisClient client)
    {
        _plugin = plugin;
        _client = client;
        _log = Plugin.Log;
        var configDir = Plugin.PluginInterface.GetPluginConfigDirectory();
        _poolCachePath = Path.Combine(configDir, "marketable.json");
        _nameOverridePath = Path.Combine(configDir, "name_overrides.json");
        LoadPoolFromDisk();
        LoadNameOverrides();
        if (_pool is { Count: > 0 }) StartNameFill();
    }

    /// <summary>Display name for an item id (pool -&gt; overrides -&gt; id).</summary>
    public string GetName(int itemId)
    {
        lock (_nameLock)
        {
            if (_nameOverrides.TryGetValue(itemId, out var overrideName))
                return overrideName;
        }
        if (_pool is { } pool && pool.TryGetValue(itemId, out var name) && name != itemId.ToString())
            return name;
        return itemId.ToString();
    }

    public int PoolCount => _pool?.Count ?? 0;
    public DateTimeOffset PoolFetchedAt => _poolFetchedAt;

    public void Cancel()
    {
        _cts?.Cancel();
    }

    /// <summary>Force a re-download of the marketable item pool.</summary>
    public async Task<Dictionary<int, string>> ForceRefreshPoolAsync()
    {
        return await EnsurePoolAsync(true, CancellationToken.None);
    }

    // ------------------------------------------------------------------ pool

    private void LoadPoolFromDisk()
    {
        try
        {
            if (!File.Exists(_poolCachePath)) return;
            var cache = JsonSerializer.Deserialize<PoolCache>(
                File.ReadAllText(_poolCachePath),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (cache?.Items != null && cache.Items.Count > 0)
            {
                _pool = cache.Items;
                _poolFetchedAt = DateTimeOffset.TryParse(cache.Fetched, out var dt)
                    ? dt : DateTimeOffset.MinValue;
            }
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "FlipScan: could not read pool cache");
        }
    }

    private void SavePoolToDisk()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_poolCachePath)!);
            File.WriteAllText(_poolCachePath, JsonSerializer.Serialize(new PoolCache
            {
                Fetched = DateTimeOffset.UtcNow.ToString("O"),
                Items = _pool!,
            }));
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "FlipScan: could not write pool cache");
        }
    }

    private async Task<Dictionary<int, string>> EnsurePoolAsync(bool force, CancellationToken ct)
    {
        var stale = DateTimeOffset.UtcNow - _poolFetchedAt > TimeSpan.FromDays(7);
        if (_pool is { Count: > 0 } && !force && !stale)
            return _pool;

        StatusText = force ? "Refreshing item pool..." : "Downloading item pool (first run)...";
        var ids = await _client.GetMarketableIdsAsync(ct);
        if (ids.Count == 0)
            throw new InvalidOperationException("Could not download the marketable item list from Universalis.");

        // Names are best-effort; fall back to the id as the display name.
        var names = await _client.GetNamesAsync(ct);
        var pool = new Dictionary<int, string>(ids.Count);
        foreach (var id in ids.Distinct())
            pool[id] = names.TryGetValue(id, out var n) ? n : id.ToString();

        _pool = pool;
        _poolFetchedAt = DateTimeOffset.UtcNow;
        SavePoolToDisk();
        StartNameFill();
        return pool;
    }

    private sealed class PoolCache
    {
        public string Fetched { get; set; } = "";
        public Dictionary<int, string> Items { get; set; } = new();
    }

    // ------------------------------------------------------- item names

    private void LoadNameOverrides()
    {
        try
        {
            if (!File.Exists(_nameOverridePath)) return;
            var loaded = JsonSerializer.Deserialize<Dictionary<int, string>>(
                File.ReadAllText(_nameOverridePath));
            if (loaded != null) _nameOverrides = loaded;
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "FlipScan: could not read name overrides");
        }
    }

    private void SaveNameOverrides()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_nameOverridePath)!);
            lock (_nameLock)
            {
                File.WriteAllText(_nameOverridePath,
                    JsonSerializer.Serialize(_nameOverrides));
            }
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "FlipScan: could not write name overrides");
        }
    }

    /// <summary>
    /// Fire-and-forget background fill: resolve names for pool entries that
    /// only have an id placeholder, via each item's Universalis page title.
    /// Throttled and cached to disk so it runs once per unknown id.
    /// </summary>
    private void StartNameFill()
    {
        if (Interlocked.Exchange(ref _nameFillRunning, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try { await FillMissingNamesAsync(CancellationToken.None); }
            catch (Exception ex) { _log.Debug(ex, "FlipScan: name fill failed"); }
            finally { Interlocked.Exchange(ref _nameFillRunning, 0); }
        });
    }

    private async Task FillMissingNamesAsync(CancellationToken ct)
    {
        var pool = _pool;
        if (pool == null) return;

        List<int> missing;
        lock (_nameLock)
        {
            missing = pool
                .Where(kv => kv.Value == kv.Key.ToString() && !_nameOverrides.ContainsKey(kv.Key))
                .Select(kv => kv.Key)
                .OrderBy(k => k)
                .ToList();
        }
        if (missing.Count == 0) return;

        _log.Information($"FlipScan: resolving {missing.Count} item names from page titles");
        var resolved = 0;
        foreach (var id in missing)
        {
            ct.ThrowIfCancellationRequested();
            var name = await _client.GetItemNameAsync(id, ct);
            if (string.IsNullOrWhiteSpace(name)) continue;

            lock (_nameLock) _nameOverrides[id] = name;
            resolved++;

            // Persist incrementally so a mid-run exit keeps progress.
            if (resolved % 100 == 0) SaveNameOverrides();
            await Task.Delay(120, ct); // ~8 req/s, gentle on the page endpoint
        }

        SaveNameOverrides();
        _log.Information($"FlipScan: resolved {resolved}/{missing.Count} item names");
    }

    // ------------------------------------------------------------------ scan

    public async Task RunScanAsync(bool echoChat = false)
    {
        if (State == ScanState.Running)
        {
            Plugin.ChatGui.Print("[FlipScan] A scan is already running.");
            return;
        }

        var cfg = _plugin.Configuration;
        Plugin.EnsureSellWorldResolved(cfg);
        var sources = cfg.BuySources;
        if (sources.Length == 0)
        {
            Plugin.ChatGui.Print("[FlipScan] No buy sources configured (check /pflip settings).");
            return;
        }

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        State = ScanState.Running;
        Progress = 0;
        StatusText = "Starting...";

        try
        {
            var pool = await EnsurePoolAsync(false, ct);
            var names = pool;
            var ids = pool.Keys.OrderBy(k => k).ToList();
            var batch = Math.Clamp(cfg.BatchSize, 1, 60);
            var batches = Chunk(ids, batch).ToList();

            if (echoChat)
                Plugin.ChatGui.Print(
                    $"[FlipScan] Scanning {ids.Count:N0} items: buy from {string.Join(", ", sources)}" +
                    $" -> sell on {cfg.SellWorld}. This takes a minute or two.");

            // ---- pass 1: screen
            var candidates = new ConcurrentDictionary<int, double>();
            var done = 0;
            var total = batches.Count;
            var opts = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct };

            await Parallel.ForEachAsync(batches, opts, async (batchIds, tok) =>
            {
                try
                {
                    var sellTask = _client.GetItemsAsync(cfg.SellWorld, batchIds, 0, 12, tok);
                    var buyTasks = sources
                        .Select(s => _client.GetItemsAsync(s, batchIds, 0, 0, tok))
                        .ToArray();
                    await Task.WhenAll(new Task[] { sellTask }.Concat(buyTasks));

                    var sellMap = sellTask.Result;
                    var bestBuy = new Dictionary<int, int>();
                    foreach (var t in buyTasks)
                    {
                        foreach (var (id, d) in t.Result)
                        {
                            if (d.MinPrice is > 0 &&
                                (!bestBuy.TryGetValue(id, out var cur) || d.MinPrice < cur))
                            {
                                bestBuy[id] = d.MinPrice.Value;
                            }
                        }
                    }

                    var now = Now();
                    foreach (var (id, s) in sellMap)
                    {
                        if (!bestBuy.TryGetValue(id, out var bp)) continue;
                        var spread = (s.MinPrice ?? 0) - bp;
                        if (spread <= 0) continue;
                        var demand = Math.Max(
                            SellMetricsFor(s, false, now).Velocity,
                            SellMetricsFor(s, true, now).Velocity);
                        if (demand < cfg.MinVelocity) continue;
                        candidates[id] = spread * Math.Max(1.0, demand);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _log.Debug(ex, "FlipScan: screen batch failed");
                }

                var n = Interlocked.Increment(ref done);
                if (n % 25 == 0 || n == total)
                {
                    Progress = (double)n / total;
                    StatusText = $"Screening... {n * batch:N0}/{ids.Count:N0} items" +
                                 $" ({candidates.Count} with a spread)";
                }
            });

            ct.ThrowIfCancellationRequested();

            // ---- pass 2: refine
            var shortlist = candidates
                .OrderByDescending(kv => kv.Value)
                .Take(Math.Max(1, cfg.CandidatesToRefine))
                .Select(kv => kv.Key)
                .ToList();

            StatusText = $"Refining {shortlist.Count} candidates with full listings...";
            if (echoChat)
                Plugin.ChatGui.Print($"[FlipScan] Screening done, refining {shortlist.Count} candidates...");

            var rows = new ConcurrentBag<FlipRow>();
            var rdone = 0;
            var rtotal = Math.Max(1, (int)Math.Ceiling(shortlist.Count / 8.0));
            var refOpts = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct };

            await Parallel.ForEachAsync(Chunk(shortlist, 8).ToList(), refOpts, async (chunk, tok) =>
            {
                try
                {
                    var sellTask = _client.GetItemsAsync(cfg.SellWorld, chunk, 300, 40, tok);
                    var buyTasks = sources
                        .Select(s => _client.GetItemsAsync(s, chunk, 300, 10, tok))
                        .ToArray();
                    await Task.WhenAll(new Task[] { sellTask }.Concat(buyTasks));

                    var sellMap = sellTask.Result;
                    var buyBySource = new Dictionary<string, Dictionary<int, ItemMarketData>>();
                    for (var i = 0; i < sources.Length; i++)
                        buyBySource[sources[i]] = buyTasks[i].Result;

                    var now = Now();
                    foreach (var id in chunk)
                    {
                        if (!sellMap.TryGetValue(id, out var sell)) continue;
                        if (!buyBySource.Values.All(m => m.ContainsKey(id))) continue;
                        var name = names.TryGetValue(id, out var itemName) ? itemName : $"item {id}";
                        foreach (var row in Analyze(id, name, sell, buyBySource, cfg, now))
                            rows.Add(row);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _log.Debug(ex, "FlipScan: refine batch failed");
                }

                var n = Interlocked.Increment(ref rdone);
                Progress = 0.5 + 0.5 * n / rtotal;
                StatusText = $"Refining... {n}/{rtotal} batches";
            });

            ct.ThrowIfCancellationRequested();

            var final = rows
                .Where(r => r.UnitsAvailable >= cfg.MinUnits)
                .OrderByDescending(r => r.ExpectedProfit)
                .ThenBy(r => RiskOrder(r.Risk))
                .ThenByDescending(r => r.NetPerUnit)
                .Take(100)
                .ToList();

            LastResult = new ScanResult
            {
                Rows = final,
                GeneratedAt = DateTimeOffset.UtcNow,
                PoolSize = ids.Count,
                CandidateCount = candidates.Count,
                RefinedCount = shortlist.Count,
            };

            State = ScanState.Done;
            Progress = 1;
            StatusText = $"Done - {final.Count} flips.";

            if (echoChat)
            {
                if (final.Count == 0)
                {
                    Plugin.ChatGui.Print("[FlipScan] Nothing passed the filters. " +
                                         "Try lowering the tax-adjusted profit or velocity thresholds in /pflip settings.");
                }
                else
                {
                    Plugin.ChatGui.Print($"[FlipScan] Found {final.Count} flips. Open /pflip for the full table.");
                    foreach (var r in final.Take(3))
                    {
                        Plugin.ChatGui.Print(
                            $"[FlipScan] {GetName(r.ItemId)} ({r.Quality}): buy {r.BuyPrice:N0} on {r.BuyWorld}" +
                            $" -> list {r.ListAt:N0} on {cfg.SellWorld}" +
                            $" = {r.NetPerUnit:N0}/unit, {r.SalesPerDay:0.0}/day, risk {r.Risk}.");
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            State = ScanState.Cancelled;
            StatusText = "Cancelled.";
            Plugin.ChatGui.Print("[FlipScan] Scan cancelled.");
        }
        catch (Exception ex)
        {
            State = ScanState.Failed;
            StatusText = $"Failed: {ex.Message}";
            _log.Error(ex, "FlipScan: scan failed");
            Plugin.ChatGui.Print($"[FlipScan] Scan failed: {ex.Message}");
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
        }
    }

    // ------------------------------------------------------------------ detail

    /// <summary>Deep dive on one item (name or id); returns chat lines.</summary>
    public async Task<List<string>> DetailAsync(string query)
    {
        var cfg = _plugin.Configuration;
        var lines = new List<string>();
        var pool = _pool ?? await EnsurePoolAsync(false, CancellationToken.None);

        int itemId;
        if (int.TryParse(query, out itemId))
        {
            // ok
        }
        else
        {
            var want = query.Trim().ToLowerInvariant();
            var exact = pool.FirstOrDefault(kv =>
                kv.Value.Equals(want, StringComparison.OrdinalIgnoreCase));
            var partial = pool.FirstOrDefault(kv =>
                kv.Value.Contains(want, StringComparison.OrdinalIgnoreCase));
            if (exact.Key != 0) itemId = exact.Key;
            else if (partial.Key != 0) itemId = partial.Key;
            else return new List<string> { $"[FlipScan] No item match for '{query}'; pass an item id." };
        }

        var sources = cfg.BuySources;
        var sellMap = await _client.GetItemsAsync(cfg.SellWorld, new[] { itemId }, 300, 40, CancellationToken.None);
        if (!sellMap.TryGetValue(itemId, out var sell))
            return new List<string> { $"[FlipScan] No market data for item {itemId}." };

        var name = pool.TryGetValue(itemId, out var n) ? n : $"item {itemId}";
        lines.Add($"[FlipScan] === {name} ({itemId}) on {cfg.SellWorld} ===");

        var now = Now();
        foreach (var hq in new[] { false, true })
        {
            var m = SellMetricsFor(sell, hq, now);
            if (m.Ask == 0 && m.Realistic == 0) continue;
            lines.Add($"[FlipScan] {(hq ? "HQ" : "NQ")}: lowest ask {m.Ask:N0} | realistic {m.Realistic:N0} | " +
                      $"{m.Velocity:0.00} units/day | {m.Sold7d} sold in 7d | {m.Depth} listed");
        }

        foreach (var src in sources)
        {
            var dMap = await _client.GetItemsAsync(src, new[] { itemId }, 300, 10, CancellationToken.None);
            if (!dMap.TryGetValue(itemId, out var d)) continue;
            var offers = Offers(d, src, cfg.SellWorld);
            foreach (var hq in new[] { false, true })
            {
                var list = offers(hq);
                if (list.Count == 0) continue;
                var m = SellMetricsFor(sell, hq, now);
                var (price, _, world) = list[0];
                var net = (int)(m.Realistic * (1 - cfg.TaxPercent / 100.0)) - price;
                var depthAt = list.Where(o => o.Price <= price * 1.05).Sum(o => o.Qty);
                lines.Add($"[FlipScan] {(hq ? "HQ" : "NQ")}: cheapest {price:N0} on {world}" +
                          $" ({depthAt} units) -> net {net:N0}/unit");
                foreach (var (p, _, w) in list.Skip(1).Take(3))
                    lines.Add($"[FlipScan]     also {p:N0} x{w} on {src}");
            }
        }

        return lines;
    }

    // ------------------------------------------------------------------ analysis

    private sealed record SellQ(int Ask, int Realistic, double Velocity, int Sold7d,
                                double LastSaleAge, int Depth);

    private static SellQ SellMetricsFor(ItemMarketData data, bool hq, long now)
    {
        var live = (data.Listings ?? new List<Listing>())
            .Where(l => l.Hq == hq && l.Quantity > 0 && l.PricePerUnit > 0)
            .ToList();
        var sold = (data.RecentHistory ?? new List<HistoryEntry>())
            .Where(h => h.Hq == hq)
            .ToList();

        var lowest = live.Count > 0 ? live.Min(l => l.PricePerUnit) : 0;
        var units = sold.Sum(h => Math.Max(1, h.Quantity));
        var sold7 = sold.Where(h => h.Timestamp >= now - 7 * DaySeconds)
                        .Sum(h => Math.Max(1, h.Quantity));

        double velocity, lastSaleAge;
        int realistic;
        if (sold.Count > 0)
        {
            var newest = sold.Max(h => h.Timestamp);
            var oldest = sold.Min(h => h.Timestamp);
            var days = Math.Max((now - oldest) / (double)DaySeconds, 1.0);
            velocity = units / days;
            lastSaleAge = (now - newest) / (double)DaySeconds;
            var prices = sold.Select(h => (long)h.PricePerUnit).OrderBy(p => p).ToList();
            var median = prices.Count % 2 == 1
                ? prices[prices.Count / 2]
                : (prices[prices.Count / 2 - 1] + prices[prices.Count / 2]) / 2.0;
            var anchor = Math.Min(lowest == 0 ? long.MaxValue : lowest, (long)median);
            realistic = (int)(anchor * 0.97);
        }
        else
        {
            velocity = 0;
            lastSaleAge = 999;
            realistic = lowest > 0 ? (int)(lowest * 0.97) : 0;
        }

        var depth = live.Sum(l => l.Quantity);
        return new SellQ(lowest, realistic, Math.Round(velocity, 3), sold7,
            Math.Round(lastSaleAge, 1), depth);
    }

    /// <summary>Cheapest-first (price, qty, world) offers, excluding the sell world.</summary>
    private static Func<bool, List<(int Price, int Qty, string World)>> Offers(
        ItemMarketData data, string fallbackWorld, string excludeWorld)
    {
        var all = (data.Listings ?? new List<Listing>())
            .Where(l => !string.Equals(l.WorldName, excludeWorld, StringComparison.OrdinalIgnoreCase)
                        && l.Quantity > 0 && l.PricePerUnit > 0)
            .Select(l => (l.PricePerUnit, l.Quantity, l.WorldName ?? fallbackWorld, l.Hq))
            .ToList();

        return hq => all
            .Where(a => a.Hq == hq)
            .Select(a => (a.Item1, a.Item2, a.Item3))
            .OrderBy(a => a.Item1)
            .ToList();
    }

    private List<FlipRow> Analyze(
        int itemId, string name, ItemMarketData sell,
        Dictionary<string, Dictionary<int, ItemMarketData>> buyBySource,
        Configuration cfg, long now)
    {
        var rows = new List<FlipRow>();
        var tax = 1 - cfg.TaxPercent / 100.0;

        foreach (var hq in new[] { false, true })
        {
            var m = SellMetricsFor(sell, hq, now);
            if (m.Realistic <= 0 || m.Velocity < cfg.MinVelocity) continue;

            var options = new List<(int Price, string World, string Dc, int Qty)>();
            foreach (var (source, srcMap) in buyBySource)
            {
                if (!srcMap.TryGetValue(itemId, out var srcData)) continue;
                foreach (var (price, qty, world) in Offers(srcData, source, cfg.SellWorld)(hq))
                {
                    if (qty >= cfg.MinStock)
                        options.Add((price, world, source, qty));
                }
            }
            if (options.Count == 0) continue;
            options.Sort((a, b) => a.Price.CompareTo(b.Price));

            var (buyPrice, buyWorld, buyDc, _) = options[0];
            var net = (int)(m.Realistic * tax) - buyPrice;
            if (net < cfg.MinProfitPerUnit) continue;

            var margin = 100.0 * net / buyPrice;
            if (margin > cfg.MaxMarginPercent) continue;

            // Units actually available at (about) the buy price across all sources.
            var stock = 0;
            foreach (var (source, srcMap) in buyBySource)
            {
                if (!srcMap.TryGetValue(itemId, out var srcData)) continue;
                stock += Offers(srcData, source, cfg.SellWorld)(hq)
                    .Where(o => o.Price <= buyPrice * 1.05)
                    .Sum(o => o.Qty);
            }
            if (stock < cfg.MinUnits) continue;

            var units = Math.Min(stock, Math.Max(1, (int)(m.Velocity * cfg.HorizonDays)));
            var expected = net * units;
            if (expected < cfg.MinExpectedProfit) continue;

            var notes = new List<string>();
            if (m.LastSaleAge > 14) notes.Add("last sale >14 days ago");
            if (m.Depth > 60 && m.Velocity < 2) notes.Add("many competing listings on the sell world");
            if (stock <= 5) notes.Add($"only {stock} units at that price");
            var alts = string.Join(", ", options.Skip(1).Take(2).Select(o => $"{o.World} {o.Price:N0}"));
            if (alts.Length > 0) notes.Add($"also {alts}");

            // Risk = how likely the flip actually completes inside the horizon.
            string risk;
            if (stock >= 10 && m.Velocity >= 3 && m.LastSaleAge <= 7 && m.Depth <= 60)
                risk = "low";
            else if (stock >= 3 && m.Velocity >= 0.5 && m.LastSaleAge <= 14)
                risk = "medium";
            else
                risk = "high";

            rows.Add(new FlipRow
            {
                ItemId = itemId,
                Name = name,
                Hq = hq,
                BuyWorld = buyWorld,
                BuyDc = buyDc,
                BuyPrice = buyPrice,
                UnitsAvailable = stock,
                SellAsk = m.Ask,
                ListAt = m.Realistic,
                NetPerUnit = net,
                MarginPercent = Math.Round(margin, 1),
                SalesPerDay = m.Velocity,
                Sold7d = m.Sold7d,
                Units = units,
                ExpectedProfit = expected,
                DaysToClear = m.Velocity > 0 ? Math.Round(units / m.Velocity, 1) : 99,
                Risk = risk,
                Notes = string.Join("; ", notes),
            });
        }

        return rows;
    }

    // ------------------------------------------------------------------ helpers

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    /// <summary>Severity rank for risk sorting/filtering: low=0, medium=1, high=2.</summary>
    public static int RiskOrder(string risk) => risk switch
    {
        "low" => 0,
        "medium" => 1,
        _ => 2,
    };

    private static IEnumerable<List<T>> Chunk<T>(IReadOnlyList<T> source, int size)
    {
        for (var i = 0; i < source.Count; i += size)
            yield return source.Skip(i).Take(size).ToList();
    }
}