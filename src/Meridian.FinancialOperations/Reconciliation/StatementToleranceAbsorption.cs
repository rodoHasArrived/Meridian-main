using System.Globalization;
using Meridian.Domain.Reconciliation;

namespace Meridian.FinancialOperations.Reconciliation;

/// <summary>
/// What a statement run accepted inside tolerance: how many matches differed, and by how much in total.
/// Each difference is small enough to match on its own, so without this total a run can absorb many of
/// them unseen (reconciliation-008).
/// </summary>
/// <param name="Count">Within-tolerance matches with a nonzero monetary difference.</param>
/// <param name="Total">Sum of their absolute monetary differences, in the run's comparison currency.</param>
/// <param name="Largest">The largest single absolute monetary difference.</param>
public sealed record StatementToleranceAbsorptionSummary(int Count, decimal Total, decimal Largest)
{
    public static StatementToleranceAbsorptionSummary None { get; } = new(0, 0m, 0m);
}

public static class StatementToleranceAbsorption
{
    /// <summary>Break code for a run whose total accepted inside tolerance exceeds the profile's limit.</summary>
    public const string AggregateExceededBreakCode = "TOLERANCE_AGGREGATE_EXCEEDED";

    /// <summary>Rule id recorded on that break.</summary>
    public const string AggregateRuleId = "statement-tolerance-aggregate-v1";

    /// <summary>Break category recorded on that break.</summary>
    public const string AggregateCategory = "tolerance-aggregate";

    /// <summary>
    /// Sums the monetary differences of within-tolerance match groups. A position contributes its market
    /// value difference, cash and transactions their amount difference; quantity differences are in units
    /// and are not added to money.
    /// </summary>
    public static StatementToleranceAbsorptionSummary Summarize(IEnumerable<StatementRunMatchGroupRecord>? groups)
    {
        if (groups is null)
            return StatementToleranceAbsorptionSummary.None;

        var count = 0;
        var total = 0m;
        var largest = 0m;
        foreach (var group in groups)
        {
            if (!string.Equals(group.MatchTier, nameof(StatementMatchTier.Tolerance), StringComparison.Ordinal))
                continue;
            var difference = Math.Abs(MonetaryVariance(group) ?? 0m);
            if (difference == 0m)
                continue;
            count++;
            total += difference;
            largest = Math.Max(largest, difference);
        }

        return count == 0 ? StatementToleranceAbsorptionSummary.None : new(count, total, largest);
    }

    /// <summary>The monetary difference a within-tolerance group absorbed, or null when it states none.</summary>
    public static decimal? MonetaryVariance(StatementRunMatchGroupRecord group) =>
        string.Equals(group.Kind, nameof(StatementMatchKind.Position), StringComparison.Ordinal)
            ? group.MarketValueVariance
            : group.AmountVariance;

    /// <summary>True when the profile sets a limit and the run's total exceeds it.</summary>
    public static bool Exceeds(StatementToleranceAbsorptionSummary summary, decimal? cap) =>
        cap is { } limit && summary.Total > limit;

    public static string Describe(StatementToleranceAbsorptionSummary summary, decimal cap, string currency) =>
        string.Create(CultureInfo.InvariantCulture,
            $"{summary.Count} matches were accepted inside tolerance with differences totalling {summary.Total:0.##########} {currency}, above this profile's limit of {cap:0.##########} {currency}. The largest single difference is {summary.Largest:0.##########} {currency}. Review the cited matches before relying on them.");
}
