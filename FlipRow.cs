namespace FlipScan;

/// <summary>One flip opportunity (one item, one quality).</summary>
public sealed class FlipRow
{
    public int ItemId { get; init; }
    public string Name { get; init; } = "";
    public bool Hq { get; init; }

    public string BuyWorld { get; init; } = "";
    public string BuyDc { get; init; } = "";
    public int BuyPrice { get; init; }
    public int UnitsAvailable { get; init; }

    public int SellAsk { get; init; }
    public int ListAt { get; init; }
    public int NetPerUnit { get; init; }
    public double MarginPercent { get; init; }

    public double SalesPerDay { get; init; }
    public int Sold7d { get; init; }
    public int Units { get; init; }
    public int ExpectedProfit { get; init; }
    public double DaysToClear { get; init; }

    public string Risk { get; init; } = "";
    public string Notes { get; init; } = "";

    public string Quality => Hq ? "HQ" : "NQ";
}

public enum ScanState
{
    Idle,
    Running,
    Done,
    Cancelled,
    Failed,
}

public sealed class ScanResult
{
    public List<FlipRow> Rows { get; init; } = new();
    public DateTimeOffset GeneratedAt { get; init; }
    public int PoolSize { get; init; }
    public int CandidateCount { get; init; }
    public int RefinedCount { get; init; }
}