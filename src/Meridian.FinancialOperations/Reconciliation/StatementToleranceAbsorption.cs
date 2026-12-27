using System.Globalization;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.Workstation;
using Meridian.Domain.Reconciliation;

namespace Meridian.FinancialOperations.Reconciliation;

/// <summary>
/// What a statement run accepted inside tolerance: how many matches differed, and by how much in each
/// currency. Each difference is small enough to match on its own, so without this a run can absorb many
/// of them unseen (reconciliation-008).
/// </summary>
/// <param name="ByCurrency">One entry per comparison currency, ordered by code. Amounts in different
/// currencies are never added together: a match with no FX rate stays in its own currency.</param>
public sealed record StatementToleranceAbsorptionSummary(IReadOnlyList<StatementToleranceAbsorbedAmountDto> ByCurrency)
{
    public static StatementToleranceAbsorptionSummary None { get; } = new([]);

    /// <summary>Within-tolerance matches with a nonzero monetary difference, in any currency.</summary>
    public int Count => ByCurrency.Sum(static item => item.Count);

    /// <summary>The currency of <see cref="Total"/> and <see cref="Largest"/>; null when they state no single one.</summary>
    public string? Currency => ByCurrency is [{ } only] ? only.Currency : null;

    /// <summary>Sum of the absolute differences. Zero when nothing was absorbed; null when they are not known to share one currency.</summary>
    public decimal? Total => ByCurrency.Count == 0 ? 0m : Currency is null ? null : ByCurrency[0].Total;

    /// <summary>The largest single absolute difference, null on the same terms as <see cref="Total"/>.</summary>
    public decimal? Largest => ByCurrency.Count == 0 ? 0m : Currency is null ? null : ByCurrency[0].Largest;

    /// <summary>What was absorbed in <paramref name="currency"/>; a zero entry when nothing was.</summary>
    public StatementToleranceAbsorbedAmountDto In(string currency) =>
        ByCurrency.FirstOrDefault(item => string.Equals(item.Currency, currency, StringComparison.OrdinalIgnoreCase))
        ?? new StatementToleranceAbsorbedAmountDto(currency, 0, 0m, 0m);

    /// <summary>What was absorbed in every other, or an unstated, currency.</summary>
    public IReadOnlyList<StatementToleranceAbsorbedAmountDto> OutsideOf(string currency) =>
        ByCurrency.Where(item => !string.Equals(item.Currency, currency, StringComparison.OrdinalIgnoreCase)).ToArray();
}

public static class StatementToleranceAbsorption
{
    /// <summary>Break code for a run whose total accepted inside tolerance exceeds the profile's limit.</summary>
    public const string AggregateExceededBreakCode = "TOLERANCE_AGGREGATE_EXCEEDED";

    /// <summary>
    /// Break code for a run whose limit could not be checked, because some differences have no FX rate to
    /// the currency the limit is in.
    /// </summary>
    public const string AggregateNotComparableBreakCode = "TOLERANCE_AGGREGATE_NOT_COMPARABLE";

    /// <summary>Rule id recorded on either break.</summary>
    public const string AggregateRuleId = "statement-tolerance-aggregate-v1";

    /// <summary>Break category recorded on either break.</summary>
    public const string AggregateCategory = "tolerance-aggregate";

    /// <summary>Whether a break reviews a run's total accepted inside tolerance, not one statement or book record.</summary>
    public static bool IsAggregateBreak(string? breakCode) =>
        breakCode is AggregateExceededBreakCode or AggregateNotComparableBreakCode;

    /// <summary>
    /// Sums the monetary differences of within-tolerance match groups, separately for each comparison
    /// currency. A position contributes its market value difference, cash and transactions their amount
    /// difference; quantity differences are in units and are not added to money.
    /// </summary>
    /// <param name="groups">The run's match groups; exact matches are ignored.</param>
    /// <param name="evidence">The run's retained match evidence by group id, which states the currency each
    /// group was compared in. A group without it is reported under an unstated (null) currency.</param>
    public static StatementToleranceAbsorptionSummary Summarize(
        IEnumerable<StatementRunMatchGroupRecord>? groups,
        IReadOnlyDictionary<string, RetainedStatementMatchEvidence>? evidence)
    {
        if (groups is null)
            return StatementToleranceAbsorptionSummary.None;

        var absorbed = groups
            .Where(static group => string.Equals(group.MatchTier, nameof(StatementMatchTier.Tolerance), StringComparison.Ordinal))
            .Select(group => (Currency: ComparisonCurrency(evidence?.GetValueOrDefault(group.MatchGroupId)),
                Difference: Math.Abs(MonetaryVariance(group) ?? 0m)))
            .Where(static item => item.Difference != 0m)
            .GroupBy(static item => item.Currency, StringComparer.OrdinalIgnoreCase)
            .OrderBy(static group => group.Key, StringComparer.Ordinal)
            .Select(static group => new StatementToleranceAbsorbedAmountDto(group.Key, group.Count(),
                group.Sum(static item => item.Difference), group.Max(static item => item.Difference)))
            .ToArray();
        return absorbed.Length == 0 ? StatementToleranceAbsorptionSummary.None : new(absorbed);
    }

    /// <summary>The one currency both sides were compared in, or null when the evidence states none or several.</summary>
    private static string? ComparisonCurrency(RetainedStatementMatchEvidence? evidence)
    {
        if (evidence is null)
            return null;
        var currencies = evidence.SourceAllocations.Concat(evidence.LedgerAllocations)
            .Select(static allocation => allocation.Currency)
            .Where(static currency => !string.IsNullOrWhiteSpace(currency))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return currencies is [{ } only] ? only : null;
    }

    /// <summary>The monetary difference a within-tolerance group absorbed, or null when it states none.</summary>
    public static decimal? MonetaryVariance(StatementRunMatchGroupRecord group) =>
        string.Equals(group.Kind, nameof(StatementMatchKind.Position), StringComparison.Ordinal)
            ? group.MarketValueVariance
            : group.AmountVariance;

    /// <summary>
    /// Restates each total in <paramref name="currency"/> at the rate for <paramref name="asOf"/>. Only a rate
    /// that states its own date and method is used; without one an amount keeps its currency. The notes give
    /// the rates, so a reviewer can recompute the total.
    /// </summary>
    public static (StatementToleranceAbsorptionSummary Summary, IReadOnlyList<string> Notes) RestateIn(
        StatementToleranceAbsorptionSummary summary, string currency, DateOnly asOf, IReconciliationFxRateProvider rates)
    {
        var restated = new List<StatementToleranceAbsorbedAmountDto>(summary.ByCurrency.Count);
        var notes = new List<string>();
        foreach (var item in summary.ByCurrency)
        {
            if (item.Currency is null || string.Equals(item.Currency, currency, StringComparison.OrdinalIgnoreCase)
                || !rates.TryResolveRate(item.Currency, currency, asOf, out var fx))
            {
                restated.Add(item);
                continue;
            }

            restated.Add(new(currency, item.Count, Convert(item.Total), Convert(item.Largest)));
            notes.Add(string.Create(CultureInfo.InvariantCulture,
                $"{item.Total:0.##########} {item.Currency} was converted at {fx.Rate:0.############} {currency} per {item.Currency} ({fx.Method} rate of {fx.RateDate:yyyy-MM-dd})."));

            decimal Convert(decimal amount) => decimal.Round(amount * fx.Rate, 6, MidpointRounding.ToEven);
        }

        return notes.Count == 0 ? (summary, notes) : (new(restated
            .GroupBy(static item => item.Currency, StringComparer.OrdinalIgnoreCase)
            .OrderBy(static group => group.Key, StringComparer.Ordinal)
            .Select(static group => new StatementToleranceAbsorbedAmountDto(group.Key, group.Sum(static item => item.Count),
                group.Sum(static item => item.Total), group.Max(static item => item.Largest)))
            .ToArray()), notes);
    }

    /// <summary>
    /// The review break a run needs for its limit, or null when the limit is unset or shown to hold.
    /// Differences that cannot be converted to <paramref name="currency"/> leave the limit unproven, so
    /// they go to review instead of being ignored or added in as if they were in that currency. A null
    /// <paramref name="currency"/> means the limit's currency is not known, so no difference can be judged.
    /// </summary>
    public static string? BreakCodeFor(StatementToleranceAbsorptionSummary summary, decimal? cap, string? currency)
        => BreakCodeFor(cap, currency is null ? 0m : summary.In(currency).Total,
            currency is null ? summary.Count > 0 : summary.OutsideOf(currency).Count > 0);

    internal static string? BreakCodeFor(decimal? cap, decimal comparable, bool missingCurrency)
    {
        if (cap is not { } limit)
            return null;
        if (comparable > limit)
            return AggregateExceededBreakCode;
        return missingCurrency ? AggregateNotComparableBreakCode : null;
    }

    public static string Describe(StatementToleranceAbsorptionSummary summary, decimal cap, string? currency,
        IReadOnlyList<string>? conversions = null)
    {
        if (currency is null)
            return string.Create(CultureInfo.InvariantCulture,
                $"This profile's limit of {cap:0.##########} on differences accepted inside tolerance could not be checked, because the ledger book's base currency is not known. The matches differ by {Amounts(summary.ByCurrency)}. Review the cited matches before relying on them.");
        var comparable = summary.In(currency);
        var others = summary.OutsideOf(currency);
        var parts = new List<string>(4);
        if (comparable.Total > cap)
            parts.Add(string.Create(CultureInfo.InvariantCulture,
                $"{comparable.Count} matches were accepted inside tolerance with differences totalling {comparable.Total:0.##########} {currency}, above this profile's limit of {cap:0.##########} {currency}. The largest single difference is {comparable.Largest:0.##########} {currency}."));
        else
            parts.Add(string.Create(CultureInfo.InvariantCulture,
                $"This profile's limit of {cap:0.##########} {currency} on differences accepted inside tolerance could not be checked. Matches compared in {currency} differ by {comparable.Total:0.##########} {currency} in total."));
        if (others.Count > 0)
            parts.Add($"Not included, because they could not be converted to {currency}: {Amounts(others)}.");
        parts.AddRange(conversions ?? []);
        parts.Add("Review the cited matches before relying on them.");
        return string.Join(" ", parts);

        static string Amounts(IReadOnlyList<StatementToleranceAbsorbedAmountDto> amounts) => string.Join("; ", amounts.Select(static item =>
            string.Create(CultureInfo.InvariantCulture, $"{item.Total:0.##########} {item.Currency ?? "in an unstated currency"} across {item.Count} {(item.Count == 1 ? "match" : "matches")}")));
    }
}
