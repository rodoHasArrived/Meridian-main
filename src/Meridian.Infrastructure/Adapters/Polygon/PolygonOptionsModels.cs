using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meridian.Infrastructure.Adapters.Polygon;

internal sealed class PolygonReferenceContractsResponse
{
    [JsonPropertyName("results")] public List<PolygonContractReference>? Results { get; set; }
    [JsonPropertyName("status")] public string? Status { get; set; }
    [JsonPropertyName("next_url")] public string? NextUrl { get; set; }
}

internal sealed class PolygonContractReference
{
    [JsonPropertyName("ticker")] public string? Ticker { get; set; }
    [JsonPropertyName("underlying_ticker")] public string? UnderlyingTicker { get; set; }
    [JsonPropertyName("expiration_date")] public string? ExpirationDate { get; set; }
    [JsonPropertyName("strike_price")] public decimal? StrikePrice { get; set; }
    [JsonPropertyName("contract_type")] public string? ContractType { get; set; }
    [JsonPropertyName("exercise_style")] public string? ExerciseStyle { get; set; }
    [JsonPropertyName("shares_per_contract")] public decimal? SharesPerContract { get; set; }
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("underlying_type")] public string? UnderlyingType { get; set; }
    [JsonPropertyName("cfi")] public string? Cfi { get; set; }
    [JsonPropertyName("additional_underlyings")] public JsonElement? AdditionalUnderlyings { get; set; }
    [JsonPropertyName("company_ticker")] public string? CompanyTicker { get; set; }
    [JsonPropertyName("metric")] public string? Metric { get; set; }
    [JsonPropertyName("reporting_period")] public string? ReportingPeriod { get; set; }
    [JsonPropertyName("report_time")] public string? ReportTime { get; set; }
    // Massive specifies a signed integer. Parsing as decimal first can round a
    // fractional wire value into an apparently valid integer.
    [JsonPropertyName("scale")] public long? Scale { get; set; }
    [JsonPropertyName("primary_exchange")] public string? PrimaryExchange { get; set; }
    [JsonPropertyName("correction")] public int? Correction { get; set; }
}

internal sealed class PolygonSingleContractResponse
{
    [JsonPropertyName("results")] public PolygonContractReference? Results { get; set; }
    [JsonPropertyName("status")] public string? Status { get; set; }
    [JsonPropertyName("next_url")] public string? NextUrl { get; set; }
}

internal sealed class PolygonSnapshotResponse
{
    [JsonPropertyName("request_id")] public string? RequestId { get; set; }
    [JsonPropertyName("results")] public List<PolygonOptionSnapshotResult>? Results { get; set; }
    [JsonPropertyName("status")] public string? Status { get; set; }
    [JsonPropertyName("next_url")] public string? NextUrl { get; set; }
}

internal sealed class PolygonSingleSnapshotResponse
{
    [JsonPropertyName("request_id")] public string? RequestId { get; set; }
    [JsonPropertyName("results")] public PolygonOptionSnapshotResult? Results { get; set; }
    [JsonPropertyName("status")] public string? Status { get; set; }
    [JsonPropertyName("next_url")] public string? NextUrl { get; set; }
}

internal sealed class PolygonOptionSnapshotResult
{
    // Retain a top-level ticker only to detect contradictions. Native identity is details.ticker.
    [JsonPropertyName("ticker")] public string? Ticker { get; set; }
    [JsonPropertyName("implied_volatility")] public decimal? ImpliedVolatility { get; set; }
    [JsonPropertyName("open_interest")] public long? OpenInterest { get; set; }
    [JsonPropertyName("greeks")] public PolygonGreeks? Greeks { get; set; }
    [JsonPropertyName("day")] public PolygonDayData? Day { get; set; }
    [JsonPropertyName("last_quote")] public PolygonLastQuote? LastQuote { get; set; }
    [JsonPropertyName("last_trade")] public PolygonLastTrade? LastTrade { get; set; }
    [JsonPropertyName("details")] public PolygonContractDetails? Details { get; set; }
    [JsonPropertyName("underlying_asset")] public PolygonUnderlyingAsset? UnderlyingAsset { get; set; }
}

internal sealed class PolygonGreeks
{
    [JsonPropertyName("delta")] public decimal? Delta { get; set; }
    [JsonPropertyName("gamma")] public decimal? Gamma { get; set; }
    [JsonPropertyName("theta")] public decimal? Theta { get; set; }
    [JsonPropertyName("vega")] public decimal? Vega { get; set; }
}

internal sealed class PolygonDayData
{
    [JsonPropertyName("previous_close")] public decimal? PreviousClose { get; set; }
    [JsonPropertyName("close")] public decimal? Close { get; set; }
    [JsonPropertyName("volume")] public decimal? Volume { get; set; }
    [JsonPropertyName("last_updated")] public long? LastUpdated { get; set; }
}

internal sealed class PolygonLastQuote
{
    [JsonPropertyName("bid")] public decimal? Bid { get; set; }
    [JsonPropertyName("bid_size")] public long? BidSize { get; set; }
    [JsonPropertyName("ask")] public decimal? Ask { get; set; }
    [JsonPropertyName("ask_size")] public long? AskSize { get; set; }
    [JsonPropertyName("last_updated")] public long? LastUpdated { get; set; }
    [JsonPropertyName("timeframe")] public string? Timeframe { get; set; }
}

internal sealed class PolygonLastTrade
{
    [JsonPropertyName("price")] public decimal? Price { get; set; }
    [JsonPropertyName("sip_timestamp")] public long? SipTimestamp { get; set; }
    [JsonPropertyName("timeframe")] public string? Timeframe { get; set; }
}

internal sealed class PolygonContractDetails
{
    [JsonPropertyName("ticker")] public string? Ticker { get; set; }
    [JsonPropertyName("underlying_ticker")] public string? UnderlyingTicker { get; set; }
    [JsonPropertyName("contract_type")] public string? ContractType { get; set; }
    [JsonPropertyName("expiration_date")] public string? ExpirationDate { get; set; }
    [JsonPropertyName("exercise_style")] public string? ExerciseStyle { get; set; }
    [JsonPropertyName("strike_price")] public decimal? StrikePrice { get; set; }
    [JsonPropertyName("shares_per_contract")] public decimal? SharesPerContract { get; set; }
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("underlying_type")] public string? UnderlyingType { get; set; }
    [JsonPropertyName("cfi")] public string? Cfi { get; set; }
    [JsonPropertyName("additional_underlyings")] public JsonElement? AdditionalUnderlyings { get; set; }
}

internal sealed class PolygonUnderlyingAsset
{
    [JsonPropertyName("price")] public decimal? Price { get; set; }
    [JsonPropertyName("ticker")] public string? Ticker { get; set; }
    [JsonPropertyName("last_updated")] public long? LastUpdated { get; set; }
    [JsonPropertyName("timeframe")] public string? Timeframe { get; set; }
}

internal sealed record PolygonObserved<T>(T Value, DateTimeOffset ReceivedAt, string Status, string? RequestId = null);
internal sealed record PolygonPageSet<T>(IReadOnlyList<PolygonObserved<T>> Items, int PagesRead);

[JsonSerializable(typeof(PolygonReferenceContractsResponse))]
[JsonSerializable(typeof(PolygonContractReference))]
[JsonSerializable(typeof(PolygonSingleContractResponse))]
[JsonSerializable(typeof(PolygonSnapshotResponse))]
[JsonSerializable(typeof(PolygonSingleSnapshotResponse))]
[JsonSerializable(typeof(PolygonOptionSnapshotResult))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, AllowDuplicateProperties = false)]
internal sealed partial class PolygonOptionsJsonContext : JsonSerializerContext;
