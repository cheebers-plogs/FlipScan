using System.Diagnostics;
using System.Text.Json;
using Dalamud.Plugin.Services;

namespace FlipScan;

/// <summary>
/// Universalis HTTP client. Universalis limits: 25 req/s and 8 simultaneous
/// connections, so requests are throttled to ~22 req/s and 8 in flight.
/// </summary>
public sealed class UniversalisClient : IDisposable
{
    private const string ApiBase = "https://universalis.app/api";
    private const int MaxConnections = 8;
    private const double MinIntervalMs = 45; // ~22 req/s, safely under 25

    private static readonly SemaphoreSlim Gate = new(MaxConnections, MaxConnections);
    private static long _lastStartTicks;

    private readonly HttpClient _http;
    private readonly IPluginLog _log;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public UniversalisClient(IPluginLog log)
    {
        _log = log;
        _http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(25),
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("FlipScan-Dalamud/1.0 (personal market research)");
    }

    private const string NamesUrl =
        "https://raw.githubusercontent.com/michiel-schoofs/" +
        "FFXIV-Marketable-Item-List/main/output.csv";

    /// <summary>
    /// Full marketable item pool: a plain list of item ids (the scan pool).
    /// /api/marketable returns a bare JSON array of ints, not objects.
    /// </summary>
    public async Task<List<int>> GetMarketableIdsAsync(CancellationToken ct)
    {
        var ids = await GetJsonAsync<List<int>>($"{ApiBase}/marketable", ct);
        return ids ?? new List<int>();
    }

    /// <summary>
    /// Item id -&gt; english name, from the third-party marketable-item CSV
    /// (semicolon-delimited, columns ID;Name_EN;...). Best-effort: returns an
    /// empty dictionary on failure so the scanner can fall back to ids.
    /// </summary>
    public async Task<Dictionary<int, string>> GetNamesAsync(CancellationToken ct)
    {
        var names = new Dictionary<int, string>();
        string? text;
        try
        {
            using var resp = await _http.GetAsync(NamesUrl, HttpCompletionOption.ResponseContentRead, ct);
            if (!resp.IsSuccessStatusCode) return names;
            text = await resp.Content.ReadAsStringAsync(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _log.Warning(ex, "FlipScan: item-name list unavailable; using item ids only");
            return names;
        }

        if (string.IsNullOrEmpty(text)) return names;

        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0) continue;
            var cols = line.Split(';');
            if (cols.Length < 2) continue;
            if (!int.TryParse(cols[0], out var id) || id <= 0) continue; // skips header
            var name = cols[1].Trim();
            if (name.Length > 0 && !names.ContainsKey(id))
                names[id] = name;
        }
        return names;
    }

    /// <summary>
    /// Item name via the item's Universalis page title
    /// ("&lt;title&gt;Name - Universalis&lt;/title&gt;"). Fallback for ids the
    /// third-party name list does not know about; null when unavailable.
    /// </summary>
    public async Task<string?> GetItemNameAsync(int itemId, CancellationToken ct)
    {
        try
        {
            var text = await GetStringAsync($"https://universalis.app/market/{itemId}", ct);
            if (string.IsNullOrEmpty(text)) return null;
            var start = text.IndexOf("<title>", StringComparison.OrdinalIgnoreCase);
            if (start < 0) return null;
            start += "<title>".Length;
            var end = text.IndexOf("</title>", start, StringComparison.OrdinalIgnoreCase);
            if (end < 0) return null;
            var title = text.Substring(start, end - start).Trim();
            const string suffix = " - Universalis";
            if (title.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                title = title[..^suffix.Length].Trim();
            return title.Length > 0 ? title : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _log.Debug(ex, $"FlipScan: page-title name lookup failed for {itemId}");
            return null;
        }
    }

    /// <summary>
    /// Market data for a batch of item ids on a world or datacenter.
    /// Returns an empty dictionary on failure (never throws for HTTP errors).
    /// </summary>
    public async Task<Dictionary<int, ItemMarketData>> GetItemsAsync(
        string source, IReadOnlyList<int> ids, int listings, int entries, CancellationToken ct)
    {
        var result = new Dictionary<int, ItemMarketData>();
        if (ids.Count == 0) return result;

        var url = $"{ApiBase}/{Uri.EscapeDataString(source)}/{string.Join(',', ids)}" +
                  $"?listings={listings}&entries={entries}";
        var text = await GetStringAsync(url, ct);
        if (string.IsNullOrEmpty(text)) return result;

        try
        {
            var multi = JsonSerializer.Deserialize<ItemsResponse>(text, JsonOpts);
            if (multi?.Items != null)
            {
                foreach (var it in multi.Items)
                {
                    if (it.HasData && it.ItemId > 0) result[it.ItemId] = it;
                }
                return result;
            }

            var single = JsonSerializer.Deserialize<ItemMarketData>(text, JsonOpts);
            if (single != null && single.ItemId > 0 && single.HasData)
                result[single.ItemId] = single;
        }
        catch (JsonException ex)
        {
            _log.Warning(ex, $"FlipScan: bad JSON from {url}");
        }

        return result;
    }

    private async Task<T?> GetJsonAsync<T>(string url, CancellationToken ct) where T : class
    {
        var text = await GetStringAsync(url, ct);
        if (string.IsNullOrEmpty(text)) return null;
        try
        {
            return JsonSerializer.Deserialize<T>(text, JsonOpts);
        }
        catch (JsonException ex)
        {
            _log.Warning(ex, $"FlipScan: bad JSON from {url}");
            return null;
        }
    }

    private async Task<string?> GetStringAsync(string url, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            await ThrottleAsync(ct);
            try
            {
                using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseContentRead, ct);
                if (!resp.IsSuccessStatusCode)
                    throw new HttpRequestException($"HTTP {(int)resp.StatusCode}");
                return await resp.Content.ReadAsStringAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (attempt < 2)
            {
                _log.Debug(ex, $"FlipScan: retry {attempt + 1} for {url}");
                await Task.Delay(1000 * (attempt + 1), ct);
            }
            catch (Exception ex)
            {
                _log.Warning(ex, $"FlipScan: request failed for {url}");
                return null;
            }
        }
    }

    private static async Task ThrottleAsync(CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var now = Stopwatch.GetTimestamp();
                var last = Interlocked.Read(ref _lastStartTicks);
                var elapsedMs = (now - last) * 1000.0 / Stopwatch.Frequency;
                if (elapsedMs >= MinIntervalMs)
                {
                    if (Interlocked.CompareExchange(ref _lastStartTicks, now, last) == last)
                        break;
                }
                else
                {
                    await Task.Delay(5, ct);
                }
            }
        }
        finally
        {
            Gate.Release();
        }
    }

    public void Dispose()
    {
        _http.Dispose();
    }
}