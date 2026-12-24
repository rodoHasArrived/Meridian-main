using System.Text.Json.Serialization;

namespace Meridian.Contracts.FixedIncome;

[JsonConverter(typeof(JsonStringEnumConverter<AlmFundingResilienceStatus>))]
public enum AlmFundingResilienceStatus
{
    /// <summary>The complete contractual ladder keeps the reserve on every day, so its breaking points are reported.</summary>
    Funded,

    /// <summary>The complete ladder already breaches the reserve. Headroom is negative and no tolerance exists.</summary>
    AlreadyShort,

    /// <summary>The ladder is incomplete, so no headroom or tolerance can be established.</summary>
    Unavailable
}

/// <summary>
/// What one holding's receipts contribute to funding. <paramref name="ToleratedLossPercent"/> is the largest uniform
/// loss of its remaining positive receipts in the horizon that still keeps the reserve, rounded down; it is 100 when
/// funding does not need the holding. The shortfall fields describe the loss of all of those receipts, with no recovery.
/// </summary>
public sealed record AlmHoldingRelianceDto(Guid SecurityId, decimal ReceiptsInHorizon, decimal ToleratedLossPercent,
    DateOnly? FirstShortfallDate, decimal? LargestShortfall)
{
    /// <summary>Losing every receipt of this holding, with everything else unchanged, breaches the reserve.</summary>
    public bool IsCritical => FirstShortfallDate is not null;
}

/// <summary>
/// The breaking points of one currency's contractual funding ladder. <paramref name="Headroom"/> is the lowest
/// end-of-day liquidity above the reserve: the settled cash that could leave on the analysis start without a breach
/// within the horizon. When negative it is the cash that would have to be added. It is rounded down to the currency's
/// minor unit. Each tolerance changes one thing and holds everything else, so tolerances cannot be combined.
/// These are properties of the declared flows, not forecasts or probabilities.
/// </summary>
public sealed record AlmFundingResilienceDto(string MethodologyVersion, string Currency, AlmFundingResilienceStatus Status,
    decimal? Headroom, DateOnly? TightestDate, IReadOnlyList<AlmHoldingRelianceDto> Holdings, IReadOnlyList<string> Notes)
{
    /// <summary>True when the reserve holds even if no positive asset receipt arrives. Null unless <see cref="Status"/> is Funded.</summary>
    public bool? FundedWithoutReceipts { get; init; }

    /// <summary>The most whole days by which every positive receipt can be late together. Null when no receipt is needed.</summary>
    public int? ToleratedReceiptDelayDays { get; init; }

    /// <summary>The largest uniform increase of projected payments, rounded down. Null when the horizon has none.</summary>
    public decimal? ToleratedProjectedIncreasePercent { get; init; }
}
