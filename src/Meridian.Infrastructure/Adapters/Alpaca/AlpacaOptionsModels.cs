using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Domain.Models;

namespace Meridian.Infrastructure.Adapters.Alpaca;

internal sealed class AlpacaContractsResponse
{
    [JsonPropertyName("option_contracts")] public List<AlpacaContractInfo>? OptionContracts { get; set; }
    [JsonPropertyName("next_page_token")] public string? NextPageToken { get; set; }
}

internal sealed class AlpacaContractInfo
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? AdditionalFields { get; set; }
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("symbol")] public string? Symbol { get; set; }
    [JsonPropertyName("root_symbol")] public string? RootSymbol { get; set; }
    [JsonPropertyName("status")] public string? Status { get; set; }
    [JsonPropertyName("underlying_symbol")] public string? UnderlyingSymbol { get; set; }
    [JsonPropertyName("underlying_asset_id")] public string? UnderlyingAssetId { get; set; }
    [JsonPropertyName("expiration_date")] public string? ExpirationDate { get; set; }
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("style")] public string? Style { get; set; }
    [JsonPropertyName("strike_price")] public decimal? StrikePrice { get; set; }
    [JsonPropertyName("multiplier")] public decimal? Multiplier { get; set; }
    [JsonPropertyName("size")] public decimal? Size { get; set; }
    [JsonPropertyName("deliverables")] public List<AlpacaOptionDeliverable>? Deliverables { get; set; }
    [JsonPropertyName("open_interest")] public long? OpenInterest { get; set; }
    [JsonPropertyName("open_interest_date")] public string? OpenInterestDate { get; set; }
}

internal sealed class AlpacaOptionDeliverable
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? AdditionalFields { get; set; }
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("symbol")] public string? Symbol { get; set; }
    [JsonPropertyName("asset_id")] public string? AssetId { get; set; }
    [JsonPropertyName("amount")] public decimal? Amount { get; set; }
    [JsonPropertyName("allocation_percentage")] public decimal? AllocationPercentage { get; set; }
    [JsonPropertyName("settlement_type")] public string? SettlementType { get; set; }
    [JsonPropertyName("settlement_method")] public string? SettlementMethod { get; set; }
    [JsonPropertyName("delayed_settlement")] public bool? DelayedSettlement { get; set; }
}

internal sealed class AlpacaOptionUnderlyingAsset
{
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("symbol")] public string? Symbol { get; set; }
    [JsonPropertyName("class")] public string? AssetClass { get; set; }
    [JsonPropertyName("status")] public string? Status { get; set; }
}

internal sealed class AlpacaSnapshotsResponse
{
    [JsonPropertyName("snapshots")] public Dictionary<string, AlpacaOptionSnapshot>? Snapshots { get; set; }
    [JsonRequired, JsonPropertyName("next_page_token")] public string? NextPageToken { get; set; }
    [JsonPropertyName("feed")] public string? Feed { get; set; }
}

internal sealed class AlpacaOptionSnapshot
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? AdditionalFields { get; set; }
    [JsonPropertyName("latestQuote")] public AlpacaOptionQuote? LatestQuote { get; set; }
    [JsonPropertyName("latestTrade")] public AlpacaOptionTrade? LatestTrade { get; set; }
    [JsonPropertyName("greeks")] public AlpacaGreeks? Greeks { get; set; }
    [JsonPropertyName("impliedVolatility")] public decimal? ImpliedVolatility { get; set; }
}

internal sealed class AlpacaOptionQuote
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? AdditionalFields { get; set; }
    [JsonPropertyName("ap")] public decimal? AskPrice { get; set; }
    [JsonPropertyName("as")] public long? AskSize { get; set; }
    [JsonPropertyName("bp")] public decimal? BidPrice { get; set; }
    [JsonPropertyName("bs")] public long? BidSize { get; set; }
    [JsonPropertyName("t")] public string? Timestamp { get; set; }
}

internal sealed class AlpacaOptionTrade
{
    // Option conditions are scalar. Keep native fields for conflict detection.
    [JsonExtensionData] public Dictionary<string, JsonElement>? AdditionalFields { get; set; }
    [JsonPropertyName("p")] public decimal? Price { get; set; }
    [JsonPropertyName("s")] public long? Size { get; set; }
    [JsonPropertyName("t")] public string? Timestamp { get; set; }
}

internal sealed class AlpacaGreeks
{
    [JsonPropertyName("delta")] public decimal? Delta { get; set; }
    [JsonPropertyName("gamma")] public decimal? Gamma { get; set; }
    [JsonPropertyName("theta")] public decimal? Theta { get; set; }
    [JsonPropertyName("vega")] public decimal? Vega { get; set; }
    [JsonPropertyName("rho")] public decimal? Rho { get; set; }
}

internal sealed class AlpacaLatestTradeResponse
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? AdditionalFields { get; set; }
    [JsonPropertyName("symbol")] public string? Symbol { get; set; }
    [JsonPropertyName("trade")] public AlpacaStockTrade? Trade { get; set; }
    [JsonPropertyName("feed")] public JsonElement Feed { get; set; }
}

// Only the option API documents numeric strings for contract economics.
// The underlying comes from the stock API, which requires JSON numbers.
[JsonNumberHandling(JsonNumberHandling.Strict)]
internal sealed class AlpacaStockTrade
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? AdditionalFields { get; set; }
    [JsonPropertyName("p")] public decimal? Price { get; set; }
    [JsonPropertyName("s")] public long? Size { get; set; }
    [JsonPropertyName("t")] public string? Timestamp { get; set; }
}

internal sealed record AlpacaObserved<T>(T Value, DateTimeOffset ReceivedAt);
internal sealed record AlpacaPageSet<T>(IReadOnlyList<AlpacaObserved<T>> Items, int PagesRead);
internal sealed record AlpacaSnapshotRow(string Symbol, AlpacaOptionSnapshot Snapshot);
internal sealed record AlpacaResolvedContract(OptionContractSpec Contract, AlpacaObserved<AlpacaContractInfo> Reference);

// Native decimal strings are documented for contract economics. Duplicate keys cannot silently
// replace identity, observations or pagination evidence (including duplicate snapshot map keys).
[JsonSerializable(typeof(AlpacaContractsResponse))]
[JsonSerializable(typeof(AlpacaContractInfo))]
[JsonSerializable(typeof(AlpacaSnapshotsResponse))]
[JsonSerializable(typeof(AlpacaOptionSnapshot))]
[JsonSerializable(typeof(AlpacaLatestTradeResponse))]
[JsonSerializable(typeof(AlpacaOptionUnderlyingAsset))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    NumberHandling = JsonNumberHandling.AllowReadingFromString, AllowDuplicateProperties = false)]
internal sealed partial class AlpacaOptionsJsonContext : JsonSerializerContext;
