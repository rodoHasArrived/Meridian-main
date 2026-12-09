using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meridian.Infrastructure.Adapters.Polygon;

internal interface IPolygonOptionsResponse
{
    string? Status { get; }
}

internal sealed class PolygonOptionsPage<T> : IPolygonOptionsResponse
{
    [JsonPropertyName("results")]
    public List<T>? Results { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("next_url")]
    public string? NextUrl { get; set; }

    [JsonPropertyName("request_id")]
    public string? RequestId { get; set; }
}

internal sealed class PolygonSingleContractResponse : IPolygonOptionsResponse
{
    [JsonPropertyName("results")]
    public PolygonContractReference? Results { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }
}

internal sealed class PolygonSingleSnapshotResponse : IPolygonOptionsResponse
{
    [JsonPropertyName("results")]
    public PolygonOptionSnapshotResult? Results { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("request_id")]
    public string? RequestId { get; set; }
}

internal class PolygonContractDetails
{
    [JsonPropertyName("ticker")]
    public string? Ticker { get; set; }

    [JsonPropertyName("expiration_date")]
    public string? ExpirationDate { get; set; }

    [JsonPropertyName("strike_price")]
    public decimal? StrikePrice { get; set; }

    [JsonPropertyName("contract_type")]
    public string? ContractType { get; set; }

    [JsonPropertyName("exercise_style")]
    public string? ExerciseStyle { get; set; }

    [JsonPropertyName("shares_per_contract")]
    public decimal? SharesPerContract { get; set; }
}

internal sealed class PolygonContractReference : PolygonContractDetails
{
    [JsonPropertyName("cfi")]
    public string? Cfi { get; set; }

    [JsonPropertyName("underlying_ticker")]
    public string? UnderlyingTicker { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("underlying_type")]
    public string? UnderlyingType { get; set; }

    [JsonPropertyName("primary_exchange")]
    public string? PrimaryExchange { get; set; }

    [JsonPropertyName("additional_underlyings")]
    public List<JsonElement>? AdditionalUnderlyings { get; set; }
}

internal sealed class PolygonOptionSnapshotResult
{
    // The authoritative native identity is Details.Ticker. If a legacy top-level ticker
    // is supplied, admission verifies that it agrees rather than preferring it.
    [JsonPropertyName("ticker")]
    public string? Ticker { get; set; }

    [JsonPropertyName("implied_volatility")]
    public decimal? ImpliedVolatility { get; set; }

    [JsonPropertyName("open_interest")]
    public long? OpenInterest { get; set; }

    [JsonPropertyName("greeks")]
    public PolygonGreeks? Greeks { get; set; }

    [JsonPropertyName("day")]
    public PolygonDayData? Day { get; set; }

    [JsonPropertyName("last_quote")]
    public PolygonLastQuote? LastQuote { get; set; }

    [JsonPropertyName("last_trade")]
    public PolygonLastTrade? LastTrade { get; set; }

    [JsonPropertyName("details")]
    public PolygonContractDetails? Details { get; set; }

    [JsonPropertyName("underlying_asset")]
    public PolygonUnderlyingAsset? UnderlyingAsset { get; set; }

    [JsonIgnore]
    public string? RequestId { get; set; }
}

internal sealed class PolygonGreeks
{
    [JsonPropertyName("delta")]
    public decimal? Delta { get; set; }

    [JsonPropertyName("gamma")]
    public decimal? Gamma { get; set; }

    [JsonPropertyName("theta")]
    public decimal? Theta { get; set; }

    [JsonPropertyName("vega")]
    public decimal? Vega { get; set; }
}

internal sealed class PolygonDayData
{
    [JsonPropertyName("close")]
    public decimal? Close { get; set; }

    [JsonPropertyName("previous_close")]
    public decimal? PreviousClose { get; set; }

    [JsonPropertyName("volume")]
    public decimal? Volume { get; set; }

    [JsonPropertyName("last_updated")]
    public long? LastUpdated { get; set; }
}

internal sealed class PolygonLastQuote
{
    [JsonPropertyName("bid")]
    public decimal? Bid { get; set; }

    [JsonPropertyName("bid_size")]
    public long? BidSize { get; set; }

    [JsonPropertyName("ask")]
    public decimal? Ask { get; set; }

    [JsonPropertyName("ask_size")]
    public long? AskSize { get; set; }

    [JsonPropertyName("last_updated")]
    public long? LastUpdated { get; set; }

    [JsonPropertyName("timeframe")]
    public string? Timeframe { get; set; }
}

internal sealed class PolygonLastTrade
{
    [JsonPropertyName("price")]
    public decimal? Price { get; set; }

    [JsonPropertyName("sip_timestamp")]
    public long? SipTimestamp { get; set; }

    [JsonPropertyName("timeframe")]
    public string? Timeframe { get; set; }
}

internal sealed class PolygonUnderlyingAsset
{
    [JsonPropertyName("price")]
    public decimal? Price { get; set; }

    [JsonPropertyName("ticker")]
    public string? Ticker { get; set; }

    [JsonPropertyName("last_updated")]
    public long? LastUpdated { get; set; }

    [JsonPropertyName("timeframe")]
    public string? Timeframe { get; set; }
}

[JsonSerializable(typeof(PolygonOptionsPage<PolygonContractReference>), TypeInfoPropertyName = "PolygonReferenceContractsResponse")]
[JsonSerializable(typeof(PolygonOptionsPage<PolygonOptionSnapshotResult>), TypeInfoPropertyName = "PolygonSnapshotResponse")]
[JsonSerializable(typeof(PolygonSingleSnapshotResponse))]
[JsonSerializable(typeof(PolygonSingleContractResponse))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
internal sealed partial class PolygonOptionsJsonContext : JsonSerializerContext
{
}
