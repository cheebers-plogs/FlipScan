using System;
using Dalamud.Configuration;

namespace FlipScan;

[Serializable]
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    /// <summary>World you list on (the sell world). Empty = resolved to your home world on first use.</summary>
    public string SellWorld { get; set; } = "";

    /// <summary>Comma-separated worlds or datacenters to buy from.</summary>
    public string BuySourcesText { get; set; } = "Chaos, Light";

    /// <summary>Market board tax in percent (5 = 5%).</summary>
    public double TaxPercent { get; set; } = 5.0;

    /// <summary>Minimum net gil per unit to count as a flip.</summary>
    public int MinProfitPerUnit { get; set; } = 150;

    /// <summary>Drop flips whose total expected profit over the horizon is below this (gil).</summary>
    public int MinExpectedProfit { get; set; } = 5000;

    /// <summary>Drop suspicious spreads above this margin percent.</summary>
    public double MaxMarginPercent { get; set; } = 250.0;

    /// <summary>Minimum units sold per day on the sell world.</summary>
    public double MinVelocity { get; set; } = 0.3;

    /// <summary>Ignore flips with fewer units available at the buy price.</summary>
    public int MinUnits { get; set; } = 2;

    /// <summary>Minimum units a single buy listing must hold.</summary>
    public int MinStock { get; set; } = 1;

    /// <summary>Days to plan the flip over.</summary>
    public int HorizonDays { get; set; } = 7;

    /// <summary>How many screened candidates to refine with full listings.</summary>
    public int CandidatesToRefine { get; set; } = 150;

    /// <summary>Item ids per request (Universalis max is 60).</summary>
    public int BatchSize { get; set; } = 40;

    public string[] BuySources =>
        BuySourcesText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    // The below exists just to make saving less cumbersome.
    public void Save()
    {
        Plugin.PluginInterface.SavePluginConfig(this);
    }
}