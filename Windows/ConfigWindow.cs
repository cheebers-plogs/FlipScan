using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;

namespace FlipScan.Windows;

public sealed class ConfigWindow : Window
{
    /// <summary>Selectable buy sources; Universalis accepts these names.</summary>
    private static readonly string[] Datacenters =
        { "Chaos", "Primal", "Elemental", "Crystal", "Aether", "Dynamis", "Light" };

    private readonly Plugin _plugin;
    private readonly bool[] _dcChecked = new bool[Datacenters.Length];
    private string[] _worldOptions = Array.Empty<string>();
    private string _sellWorld = "";
    private int _sellWorldIndex;
    private double _taxPercent;
    private int _minProfitPerUnit;
    private int _minExpectedProfit;
    private double _maxMarginPercent;
    private double _minVelocity;
    private int _minUnits;
    private int _horizonDays;
    private int _candidatesToRefine;
    private int _batchSize;
    private bool _loaded;

    public ConfigWindow(Plugin plugin)
        : base("Flip Scan Settings##flipscanconfig")
    {
        _plugin = plugin;
        Size = new Vector2(430, 480);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public override void Draw()
    {
        var cfg = _plugin.Configuration;
        if (!_loaded)
        {
            LoadFromConfig(cfg);
            _loaded = true;
        }

        var save = false;

        ImGui.Text("Market scan settings");
        ImGui.Separator();

        if (_worldOptions.Length == 0)
        {
            _worldOptions = Plugin.GetAllWorldNames();
            if (_worldOptions.Length == 0 && _sellWorld.Length > 0)
                _worldOptions = new[] { _sellWorld };
            else if (_sellWorld.Length > 0 &&
                     Array.FindIndex(_worldOptions, w => w == _sellWorld) < 0)
                _worldOptions = _worldOptions.Append(_sellWorld).OrderBy(w => w, StringComparer.OrdinalIgnoreCase).ToArray();
            _sellWorldIndex = Math.Max(0, Array.FindIndex(_worldOptions, w => w == _sellWorld));
        }

        ImGui.SetNextItemWidth(200 * ImGuiHelpers.GlobalScale);
        if (ImGui.Combo("Sell world##sellworld", ref _sellWorldIndex, _worldOptions, _worldOptions.Length))
        {
            _sellWorld = _worldOptions[_sellWorldIndex];
            cfg.SellWorld = _sellWorld;
            save = true;
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("The world you list on. Defaults to your home world.");

        ImGui.Text("Buy from datacenters:");
        for (var i = 0; i < Datacenters.Length; i++)
        {
            if (i > 0)
            {
                if (i % 4 == 0) ImGui.NewLine();
                else ImGui.SameLine(0, 14);
            }
            if (ImGui.Checkbox(Datacenters[i] + $"##dc{i}", ref _dcChecked[i]))
            {
                RebuildBuySources(cfg);
                save = true;
            }
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Check the datacenters you want to buy from.");

        if (!_dcChecked.Any(c => c))
            ImGui.TextColored(new Vector4(0.95f, 0.45f, 0.40f, 1f),
                "Pick at least one buy source or scans will do nothing.");

        ImGuiHelpers.ScaledDummy(6.0f);

        if (ImGui.DragDouble("Tax %", ref _taxPercent, 0.1f))
        {
            cfg.TaxPercent = _taxPercent;
            save = true;
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Market board tax charged to the seller (5% in Limsa/Gridania/Ul'dah).");

        if (ImGui.DragInt("Min profit / unit", ref _minProfitPerUnit, 10))
        {
            cfg.MinProfitPerUnit = _minProfitPerUnit;
            save = true;
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Minimum net gil per unit to count as a flip.");

        if (ImGui.DragInt("Min expected profit", ref _minExpectedProfit, 500))
        {
            cfg.MinExpectedProfit = _minExpectedProfit;
            save = true;
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Flips with less total expected profit over the horizon are dropped, so slow one-off sales don't clutter the list.");

        if (ImGui.DragDouble("Max margin %", ref _maxMarginPercent, 10f))
        {
            cfg.MaxMarginPercent = _maxMarginPercent;
            save = true;
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Spreads above this are treated as mis-listed or unobtainable.");

        if (ImGui.DragDouble("Min velocity (units/day)", ref _minVelocity, 0.05f))
        {
            cfg.MinVelocity = _minVelocity;
            save = true;
        }

        if (ImGui.DragInt("Min units available", ref _minUnits, 1))
        {
            cfg.MinUnits = _minUnits;
            save = true;
        }

        if (ImGui.DragInt("Horizon (days)", ref _horizonDays, 1))
        {
            cfg.HorizonDays = _horizonDays;
            save = true;
        }

        ImGuiHelpers.ScaledDummy(6.0f);
        ImGui.TextDisabled("Advanced");
        if (ImGui.DragInt("Candidates to refine", ref _candidatesToRefine, 10))
        {
            cfg.CandidatesToRefine = _candidatesToRefine;
            save = true;
        }
        if (ImGui.DragInt("Batch size", ref _batchSize, 5))
        {
            cfg.BatchSize = _batchSize;
            save = true;
        }

        ImGuiHelpers.ScaledDummy(6.0f);
        if (save) cfg.Save();
        ImGui.TextDisabled("Settings save automatically.");
    }

    /// <summary>Checked datacenters -> BuySourcesText.</summary>
    private void RebuildBuySources(Configuration cfg)
    {
        var parts = new List<string>();
        for (var i = 0; i < Datacenters.Length; i++)
            if (_dcChecked[i]) parts.Add(Datacenters[i]);
        cfg.BuySourcesText = string.Join(", ", parts);
    }

    private void LoadFromConfig(Configuration cfg)
    {
        _sellWorld = cfg.SellWorld;
        if (string.IsNullOrWhiteSpace(_sellWorld))
        {
            // No sell world set yet - default to the character's home world.
            _sellWorld = Plugin.GetHomeWorldName();
            if (_sellWorld.Length > 0)
            {
                cfg.SellWorld = _sellWorld;
                cfg.Save();
            }
        }
        _taxPercent = cfg.TaxPercent;
        _minProfitPerUnit = cfg.MinProfitPerUnit;
        _minExpectedProfit = cfg.MinExpectedProfit;
        _maxMarginPercent = cfg.MaxMarginPercent;
        _minVelocity = cfg.MinVelocity;
        _minUnits = cfg.MinUnits;
        _horizonDays = cfg.HorizonDays;
        _candidatesToRefine = cfg.CandidatesToRefine;
        _batchSize = cfg.BatchSize;

        var tokens = cfg.BuySourcesText.Split(',',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var t in tokens)
        {
            var idx = Array.FindIndex(Datacenters,
                d => string.Equals(d, t, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) _dcChecked[idx] = true;
        }
    }
}