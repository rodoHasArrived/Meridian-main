using Meridian.Contracts.Workstation;
using Meridian.FSharp.Ledger;

namespace Meridian.Ledger;

/// <summary>
/// Single owner of valuation mark admission. Compatibility settings may tighten these controls;
/// disabled, allow, flag and incomplete-coverage settings cannot authorize unsupported numbers.
/// </summary>
public sealed record ValuationFreshnessPolicy
{
    public ValuationFreshnessPolicy(
        int maximumAgeDays = 3,
        DailyPortfolioPriceConfidence minimumConfidence = DailyPortfolioPriceConfidence.Medium,
        string version = "mark-freshness-v1")
    {
        if (maximumAgeDays < 0)
            throw new ArgumentOutOfRangeException(nameof(maximumAgeDays));
        if (!Enum.IsDefined(minimumConfidence))
            throw new ArgumentOutOfRangeException(nameof(minimumConfidence));
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        MaximumAgeDays = maximumAgeDays;
        MinimumConfidence = minimumConfidence < DailyPortfolioPriceConfidence.Medium
            ? DailyPortfolioPriceConfidence.Medium : minimumConfidence;
        Version = version;
    }

    public static ValuationFreshnessPolicy Default { get; } = new();
    public int MaximumAgeDays { get; }
    public DailyPortfolioPriceConfidence MinimumConfidence { get; }
    public string Version { get; }
    public bool RequireCompleteCoverage => true;
    public bool RequireObservedDate => true;

    public MarkFreshnessAssessmentDto Assess(
        string symbol,
        Guid? securityId,
        string? financialAccountId,
        DateOnly valuationDate,
        DateOnly? observedOn,
        DailyPortfolioPriceConfidence? confidence,
        decimal? price)
    {
        var meetsConfidence = confidence is { } grade && Enum.IsDefined(grade) && grade >= MinimumConfidence;
        var assessment = ClosingMarks.Assess(valuationDate, observedOn, price, MaximumAgeDays, meetsConfidence);
        var reason = assessment.Status switch
        {
            MarkStatus.Current => null,
            MarkStatus.MissingPrice => "No closing mark was available.",
            MarkStatus.NonPositivePrice => "Closing mark price must be positive.",
            MarkStatus.Undated => "Mark observation date is required.",
            MarkStatus.Future => $"Mark observation date {observedOn:yyyy-MM-dd} is after valuation date {valuationDate:yyyy-MM-dd}.",
            MarkStatus.Stale => $"Mark is {assessment.AgeDays} days old; maximum allowed age is {MaximumAgeDays} days.",
            MarkStatus.InsufficientConfidence => $"Mark confidence {confidence?.ToString() ?? "unknown"} is below required {MinimumConfidence}.",
            _ => "Unrecognized closing mark status."
        };
        return new MarkFreshnessAssessmentDto(symbol, securityId, financialAccountId, valuationDate,
            observedOn, assessment.AgeDays, Version, reason is null ? "Current" : "ReviewRequired", reason);
    }
}
