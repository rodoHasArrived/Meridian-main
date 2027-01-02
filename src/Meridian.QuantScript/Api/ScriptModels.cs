namespace Meridian.QuantScript.Api;

/// <summary>Lightweight trade tick for script consumption.</summary>
public sealed record ScriptTrade(DateTimeOffset Timestamp, decimal Price, decimal Size, string Side)
{
    // Preserve the distinction between an integer observation and a measured decimal.
    public decimal? ExactSize { get; init; }

    /// <summary>Source digits beyond Timestamp's 100 ns tick, when supplied.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public byte? NanosecondRemainder { get; init; }
}

/// <summary>Lightweight order book snapshot for script consumption.</summary>
public sealed record ScriptOrderBook(
    DateTimeOffset Timestamp,
    IReadOnlyList<(decimal Price, decimal Size)> Bids,
    IReadOnlyList<(decimal Price, decimal Size)> Asks);
