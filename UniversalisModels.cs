using System.Text.Json.Serialization;

namespace FlipScan;

// ---- Universalis API models (V1 endpoints, same shapes the python scanner uses) ----

public sealed class Listing
{
    [JsonPropertyName("pricePerUnit")] public int PricePerUnit { get; set; }
    [JsonPropertyName("quantity")] public int Quantity { get; set; }
    [JsonPropertyName("hq")] public bool Hq { get; set; }
    [JsonPropertyName("worldName")] public string? WorldName { get; set; }
}

public sealed class HistoryEntry
{
    [JsonPropertyName("pricePerUnit")] public int PricePerUnit { get; set; }
    [JsonPropertyName("quantity")] public int Quantity { get; set; }
    [JsonPropertyName("hq")] public bool Hq { get; set; }
    [JsonPropertyName("timestamp")] public long Timestamp { get; set; }
}

public sealed class ItemMarketData
{
    [JsonPropertyName("itemID")] public int ItemId { get; set; }
    [JsonPropertyName("hasData")] public bool HasData { get; set; } = true;
    [JsonPropertyName("minPrice")] public int? MinPrice { get; set; }
    [JsonPropertyName("lastUploadTime")] public long LastUploadTime { get; set; }
    [JsonPropertyName("listings")] public List<Listing>? Listings { get; set; }
    [JsonPropertyName("recentHistory")] public List<HistoryEntry>? RecentHistory { get; set; }
}

// Multi-item response wrapper: { "items": [ ... ] }
public sealed class ItemsResponse
{
    [JsonPropertyName("items")] public List<ItemMarketData>? Items { get; set; }
}