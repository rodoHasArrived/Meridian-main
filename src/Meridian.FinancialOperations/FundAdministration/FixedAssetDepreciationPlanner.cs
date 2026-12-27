using Meridian.Ledger;

namespace Meridian.FinancialOperations.FundAdministration;

/// <summary>
/// What earlier recurring occurrences already settled for one ledger book's depreciation. It lets a
/// run charge each asset period once, notice periods no run charged, and leave alone the ones a
/// blocked occurrence still owns.
/// </summary>
/// <param name="ClaimedKeys">Obligation keys owned by other occurrences.</param>
/// <param name="OwnKeys">Keys this occurrence already pinned before an interruption; it must charge exactly these.</param>
/// <param name="UnsettledThrough">Latest effective date of an earlier occurrence that is neither drafted nor empty.</param>
/// <param name="DraftedWithoutKeysThrough">Latest occurrence drafted before obligation keys were retained.</param>
public sealed record FixedAssetDepreciationHistory(
    IReadOnlySet<string> ClaimedKeys,
    IReadOnlySet<string>? OwnKeys = null,
    DateOnly? UnsettledThrough = null,
    DateOnly? DraftedWithoutKeysThrough = null)
{
    public static readonly FixedAssetDepreciationHistory Empty = new(new HashSet<string>(StringComparer.Ordinal));

    /// <summary>Reads the history an occurrence on <paramref name="effectiveDate"/> must respect.</summary>
    public static FixedAssetDepreciationHistory From(IEnumerable<RecurringOccurrenceRecord> occurrences,
        RecurringJournalScope scope, DateOnly effectiveDate, string? occurrenceKey = null)
    {
        var related = occurrences.Where(item => IsDepreciation(item.TemplateDefinition.Template) && SameBook(item.ScheduleDefinition.Scope, scope)).ToArray();
        var others = related.Where(item => item.OccurrenceKey != occurrenceKey).ToArray();
        static bool Drafted(RecurringOccurrenceRecord item) => item.State == RecurringOccurrenceState.Drafted
            || item.History.Any(static step => step.State == RecurringOccurrenceState.Drafted);
        static DateOnly? Latest(IEnumerable<RecurringOccurrenceRecord> items) => items.Select(static item => (DateOnly?)item.EffectiveDate).Max();
        return new(
            others.SelectMany(static item => item.EconomicObligationKeys ?? []).ToHashSet(StringComparer.Ordinal),
            related.FirstOrDefault(item => item.OccurrenceKey == occurrenceKey)?.EconomicObligationKeys?.ToHashSet(StringComparer.Ordinal),
            Latest(others.Where(item => item.EffectiveDate < effectiveDate && item.EconomicObligationKeys is null
                && item.State != RecurringOccurrenceState.NoDraftRequired && !Drafted(item))),
            Latest(others.Where(static item => item.EconomicObligationKeys is null && Drafted(item))));
    }

    public static bool IsDepreciation(JournalTemplate template)
        => string.Equals(template.Calculation?.Kind, FixedAssetDepreciationPlanner.CalculationKind, StringComparison.OrdinalIgnoreCase);

    public static bool SameBook(RecurringJournalScope left, RecurringJournalScope right)
        => left.LedgerBookId == right.LedgerBookId && FundAdministrationRegisterJson.Same(left.TenantId, right.TenantId)
            && FundAdministrationRegisterJson.Same(left.CompanyId, right.CompanyId)
            && FundAdministrationRegisterJson.Same(left.FundProfileId, right.FundProfileId);
}

/// <summary>One asset's charge in one occurrence, with the periods it covers.</summary>
public sealed record FixedAssetDepreciationCharge(
    FixedAssetRegisterEntry Entry,
    decimal Amount,
    decimal EarlierAmount,
    IReadOnlyList<DateOnly> PeriodEnds,
    IReadOnlyList<string> ObligationKeys);

/// <summary>
/// Decides which registered depreciation periods one occurrence charges. The runner and the preview
/// both use it, so a reviewed amount is the amount that is drafted.
/// </summary>
public static class FixedAssetDepreciationPlanner
{
    public const string CalculationKind = "fixed-asset-depreciation";
    private static readonly DepreciationScheduleCalculator Schedules = new();

    /// <summary>
    /// The charges due in the inclusive window. With <paramref name="history"/>, earlier periods that
    /// no run charged are included for an asset whose recorded depreciation is stated, and block the
    /// occurrence when it is not. Without it only the window is read.
    /// </summary>
    public static IReadOnlyList<FixedAssetDepreciationCharge> Plan(RecurringJournalScope scope,
        IReadOnlyList<FixedAssetRegisterEntry> entries, DateOnly windowStart, DateOnly effectiveDate,
        FixedAssetDepreciationHistory? history = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(entries);
        var charges = new List<FixedAssetDepreciationCharge>();
        foreach (var entry in entries)
        {
            var asset = entry.Asset;
            var retiredBeforeWindow = entry.RetiredOn is { } gone && gone < windowStart;
            if (UnsupportedReason(asset, scope.Currency) is { } unsupported)
            {
                // A retired asset has nothing more to charge, so retiring it also clears this block.
                if (retiredBeforeWindow)
                    continue;
                throw new InvalidOperationException(unsupported);
            }

            // An asset stops depreciating the day it is retired.
            var through = entry.RetiredOn is { } retired && retired < effectiveDate ? retired : effectiveDate;
            var open = Schedules.BuildSchedule(asset, chargeDecimals: entry.EffectiveChargeDecimals)
                .Where(period => period.DepreciationAmount > 0m)
                .Select(period => (period.PeriodEnd, period.DepreciationAmount,
                    Key: RecurringJournalIdentity.FixedAssetDepreciationObligationKey(scope, asset.AssetId, period.PeriodEnd)));
            if (history?.OwnKeys is { } own)
            {
                open = open.Where(period => own.Contains(period.Key));
            }
            else
            {
                open = open.Where(period => period.PeriodEnd <= through
                    && (entry.DepreciatedThrough is not { } recorded || period.PeriodEnd > recorded)
                    && (history is null
                        ? period.PeriodEnd >= windowStart
                        : !history.ClaimedKeys.Contains(period.Key)
                          && !(period.PeriodEnd <= history.DraftedWithoutKeysThrough)
                          && (period.PeriodEnd >= windowStart || !(period.PeriodEnd <= history.UnsettledThrough))));
            }

            var due = open.ToArray();
            var earlier = due.Where(period => period.PeriodEnd < windowStart).ToArray();
            if (earlier.Length > 0 && entry.DepreciatedThrough is null && history?.OwnKeys is null)
                throw new InvalidOperationException(
                    $"Fixed asset '{asset.DisplayName}' has depreciation from {earlier[0].PeriodEnd:yyyy-MM-dd} to {earlier[^1].PeriodEnd:yyyy-MM-dd} that no run charged. State the date it is already depreciated through, so those months are neither missed nor charged twice.");
            if (due.Length > 0)
                charges.Add(new(entry, due.Sum(static period => period.DepreciationAmount), earlier.Sum(static period => period.DepreciationAmount),
                    due.Select(static period => period.PeriodEnd).ToArray(), due.Select(static period => period.Key).ToArray()));
        }

        return charges;
    }

    /// <summary>Why this asset cannot be depreciated in a book of <paramref name="bookCurrency"/>, or null.</summary>
    public static string? UnsupportedReason(FixedAssetRecord asset, string? bookCurrency)
    {
        ArgumentNullException.ThrowIfNull(asset);
        if (!string.Equals(asset.Currency?.Trim(), bookCurrency?.Trim(), StringComparison.OrdinalIgnoreCase))
            return $"Fixed asset '{asset.DisplayName}' is carried in {asset.Currency}, not the book currency {bookCurrency}.";
        return asset.Method == DepreciationMethod.UnitsOfProduction
            ? $"Fixed asset '{asset.DisplayName}' depreciates by units of production, which needs period output the register does not hold."
            : null;
    }

    /// <summary>The asset's full schedule with each period's obligation key.</summary>
    public static IReadOnlyList<(DateOnly PeriodEnd, decimal Amount, string Key)> Periods(RecurringJournalScope scope, FixedAssetRegisterEntry entry)
        => entry.Asset.Method == DepreciationMethod.UnitsOfProduction ? []
            : Schedules.BuildSchedule(entry.Asset, chargeDecimals: entry.EffectiveChargeDecimals).Select(period => (period.PeriodEnd, period.DepreciationAmount,
                RecurringJournalIdentity.FixedAssetDepreciationObligationKey(scope, entry.Asset.AssetId, period.PeriodEnd))).ToArray();
}
