using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace FlipScan.Windows;

public sealed class MainWindow : Window
{
    private static readonly string[] HeaderLabels =
        { "Item", "Buy", "List at", "Net/unit", "Expected", "Risk" };

    private readonly Plugin _plugin;
    private string _filter = "";
    private bool _riskLow = true;
    private bool _riskMedium = true;
    private bool _riskHigh = true;
    private int _sortColumn = 4; // expected profit
    private bool _sortDescending = true;
    private ScanResult? _seenResult;
    private DateTimeOffset _copiedUntil = default;

    public MainWindow(Plugin plugin)
        : base("Universalis Flips##flipscan")
    {
        _plugin = plugin;
        Size = new Vector2(860, 460);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(640, 300),
        };
    }

    public override void Draw()
    {
        var scanner = _plugin.Scanner;
        var cfg = _plugin.Configuration;

        // ---- toolbar: scan + tools popup
        if (scanner.State == ScanState.Running)
        {
            if (ImGui.Button("Stop")) scanner.Cancel();
        }
        else
        {
            if (ImGui.Button("Scan")) _ = Task.Run(() => scanner.RunScanAsync());
        }
        ImGui.SameLine();
        if (ImGui.SmallButton("Tools##fliptools"))
            ImGui.OpenPopup("fliptoolspopup");
        if (ImGui.BeginPopup("fliptoolspopup"))
        {
            if (ImGui.Selectable("Refresh item pool"))
            {
                _ = Task.Run(async () =>
                {
                    try { await scanner.ForceRefreshPoolAsync(); }
                    catch { /* surfaced via chat */ }
                });
                ImGui.CloseCurrentPopup();
            }
            if (ImGui.Selectable("Settings..."))
            {
                _plugin.ToggleConfigUi();
                ImGui.CloseCurrentPopup();
            }
            ImGui.EndPopup();
        }

        ImGui.SameLine();
        ImGui.TextDisabled($"Pool {scanner.PoolCount:N0}");
        if (ImGui.IsItemHovered() && scanner.PoolFetchedAt != default)
            ImGui.SetTooltip($"Item pool cached {scanner.PoolFetchedAt:MMM d, HH:mm}.");

        // ---- status / progress
        if (scanner.State == ScanState.Running)
        {
            ImGui.ProgressBar((float)Math.Clamp(scanner.Progress, 0, 1), new Vector2(-1, 0),
                scanner.StatusText);
        }
        else if (scanner.LastResult != null)
        {
            var r = scanner.LastResult;
            ImGui.TextUnformatted(
                $"{r.Rows.Count} flips found {r.GeneratedAt:HH:mm}");
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(
                    $"Screened {r.PoolSize:N0} items, refined {r.RefinedCount}.\n" +
                    "Universalis data can lag up to 30 minutes - confirm in-game before buying.");
        }
        else
        {
            ImGui.TextDisabled("Press Scan to look for flips.");
        }

        // ---- filter row
        // Fresh scan results arrive sorted by risk, low -> high.
        if (!ReferenceEquals(scanner.LastResult, _seenResult))
        {
            _seenResult = scanner.LastResult;
            _sortColumn = 5;
            _sortDescending = false;
        }

        var rows = GetVisibleRows(scanner.LastResult);
        var total = scanner.LastResult?.Rows.Count ?? 0;

        ImGui.SetNextItemWidth(200 * ImGuiHelpers.GlobalScale);
        ImGui.InputText("Filter##flipfilter", ref _filter, 128);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Filter by item name or buy world.");
        ImGui.SameLine(0, 10);
        ImGui.TextUnformatted("Risk:");
        ImGui.SameLine(0, 6);
        ImGui.Checkbox("Low##risklow", ref _riskLow);
        ImGui.SameLine(0, 8);
        ImGui.Checkbox("Medium##riskmed", ref _riskMedium);
        ImGui.SameLine(0, 8);
        ImGui.Checkbox("High##riskhigh", ref _riskHigh);

        var showing = $"{rows.Count:N0} of {total:N0}";
        ImGui.SameLine(Math.Max(0f,
            ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize(showing).X));
        ImGui.TextDisabled(showing);

        // ---- results table (key columns only; click a row for details)
        var tableFlags = ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY |
                         ImGuiTableFlags.Resizable | ImGuiTableFlags.NoHostExtendX;

        if (ImGui.BeginTable("##fliptable", HeaderLabels.Length, tableFlags))
        {
            ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthFixed, 240);
            ImGui.TableSetupColumn("Buy", ImGuiTableColumnFlags.WidthFixed, 150);
            ImGui.TableSetupColumn("List at", ImGuiTableColumnFlags.WidthFixed, 85);
            ImGui.TableSetupColumn("Net/unit", ImGuiTableColumnFlags.WidthFixed, 85);
            ImGui.TableSetupColumn("Expected", ImGuiTableColumnFlags.WidthFixed, 95);
            ImGui.TableSetupColumn("Risk", ImGuiTableColumnFlags.WidthFixed, 70);

            // Custom sortable headers.
            ImGui.TableNextRow(ImGuiTableRowFlags.Headers);
            for (var i = 0; i < HeaderLabels.Length; i++)
            {
                ImGui.TableNextColumn();
                var label = _sortColumn == i
                    ? HeaderLabels[i] + (_sortDescending ? " v" : " ^")
                    : HeaderLabels[i];
                if (ImGui.SmallButton(label + $"##hdr{i}"))
                {
                    if (_sortColumn == i) _sortDescending = !_sortDescending;
                    else { _sortColumn = i; _sortDescending = true; }
                }
            }

            foreach (var row in rows)
            {
                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);

                var rowName = scanner.GetName(row.ItemId);
                ImGui.Selectable($"{rowName} ({row.Quality})##row{row.ItemId}{row.Quality}",
                    false, ImGuiSelectableFlags.SpanAllColumns);
                if (ImGui.IsItemHovered() && ImGui.IsMouseDoubleClicked(0))
                {
                    ImGui.SetClipboardText(BuildSummary(row, cfg));
                    _copiedUntil = DateTimeOffset.UtcNow.AddSeconds(1.5);
                }
                if (ImGui.IsItemHovered())
                {
                    ImGui.SetTooltip(_copiedUntil > DateTimeOffset.UtcNow
                        ? "Copied to clipboard!"
                        : BuildDetailsTooltip(row, cfg));
                }

                ImGui.TableSetColumnIndex(1);
                ImGui.TextUnformatted($"{row.BuyPrice:N0} on {row.BuyWorld}");

                ImGui.TableSetColumnIndex(2);
                ImGui.TextUnformatted($"{row.ListAt:N0}");

                ImGui.TableSetColumnIndex(3);
                ImGui.TextUnformatted($"{row.NetPerUnit:N0}");

                ImGui.TableSetColumnIndex(4);
                ImGui.TextUnformatted($"{row.ExpectedProfit:N0}");

                ImGui.TableSetColumnIndex(5);
                using (ImRaii.PushColor(ImGuiCol.Text, RiskColor(row.Risk)))
                {
                    ImGui.TextUnformatted(row.Risk);
                }
            }

            ImGui.EndTable();
        }

        if (rows.Count == 0 && scanner.State != ScanState.Running)
        {
            var filtering = _filter.Length > 0 || !(_riskLow && _riskMedium && _riskHigh);
            ImGui.TextDisabled(scanner.LastResult == null
                ? "No scan yet."
                : filtering
                    ? "No results match the filters."
                    : "No flips passed the filters on the last scan.");
        }

    }

    // ------------------------------------------------------------------ details

    /// <summary>Full flip details shown as a hover tooltip.</summary>
    private string BuildDetailsTooltip(FlipRow row, Configuration cfg)
    {
        var scanner = _plugin.Scanner;
        var name = scanner.GetName(row.ItemId);
        var text =
            $"{name} ({row.Quality}) - id {row.ItemId}\n" +
            $"Buy {row.BuyPrice:N0} on {row.BuyWorld}" +
            (row.BuyDc.Length > 0 ? $" ({row.BuyDc})" : "") +
            $" - {row.UnitsAvailable:N0} available\n" +
            $"List at {row.ListAt:N0} on {cfg.SellWorld} (ask {row.SellAsk:N0})" +
            $" - margin {row.MarginPercent:0}%\n" +
            $"{row.SalesPerDay:0.0}/day - {row.Sold7d} sold in 7d" +
            $" - buy {row.Units} - clears in ~{row.DaysToClear:0.#}d\n" +
            $"Expected {row.ExpectedProfit:N0} gil" +
            $" ({row.NetPerUnit:N0}/unit after {cfg.TaxPercent}% tax) - risk {row.Risk}";
        if (row.Notes.Length > 0)
            text += $"\nNotes: {row.Notes}";
        text += "\n(double-click to copy summary)";
        return text;
    }

    private string BuildSummary(FlipRow row, Configuration cfg)
    {
        var name = _plugin.Scanner.GetName(row.ItemId);
        return $"{name} ({row.Quality}): buy {row.BuyPrice:N0} on {row.BuyWorld}" +
               $" -> list {row.ListAt:N0} on {cfg.SellWorld}" +
               $" = {row.NetPerUnit:N0}/unit after {cfg.TaxPercent}% tax" +
               $" ({row.SalesPerDay:0.0}/day, {row.UnitsAvailable} units available, id {row.ItemId})";
    }

    // ------------------------------------------------------------------ helpers

    private List<FlipRow> GetVisibleRows(ScanResult? result)
    {
        if (result == null) return new List<FlipRow>();
        var scanner = _plugin.Scanner;
        var rows = result.Rows.AsEnumerable();
        if (_filter.Length > 0)
        {
            rows = rows.Where(r =>
                scanner.GetName(r.ItemId).Contains(_filter, StringComparison.OrdinalIgnoreCase) ||
                r.BuyWorld.Contains(_filter, StringComparison.OrdinalIgnoreCase));
        }

        rows = rows.Where(r => RiskAllowed(r.Risk));

        rows = _sortColumn switch
        {
            0 => _sortDescending
                ? rows.OrderByDescending(r => scanner.GetName(r.ItemId))
                : rows.OrderBy(r => scanner.GetName(r.ItemId)),
            1 => _sortDescending ? rows.OrderByDescending(r => r.BuyPrice) : rows.OrderBy(r => r.BuyPrice),
            2 => _sortDescending ? rows.OrderByDescending(r => r.ListAt) : rows.OrderBy(r => r.ListAt),
            3 => _sortDescending ? rows.OrderByDescending(r => r.NetPerUnit) : rows.OrderBy(r => r.NetPerUnit),
            4 => _sortDescending ? rows.OrderByDescending(r => r.ExpectedProfit) : rows.OrderBy(r => r.ExpectedProfit),
            5 => _sortDescending
                ? rows.OrderByDescending(r => FlipScanner.RiskOrder(r.Risk))
                : rows.OrderBy(r => FlipScanner.RiskOrder(r.Risk)),
            _ => rows,
        };

        return rows.ToList();
    }

    private bool RiskAllowed(string risk) => risk switch
    {
        "low" => _riskLow,
        "medium" => _riskMedium,
        _ => _riskHigh,
    };

    private static Vector4 RiskColor(string risk) => risk switch
    {
        "low" => new Vector4(0.35f, 0.85f, 0.40f, 1f),
        "medium" => new Vector4(0.95f, 0.80f, 0.30f, 1f),
        _ => new Vector4(0.95f, 0.45f, 0.40f, 1f),
    };
}