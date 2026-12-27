using Meridian.Contracts.Workstation;

namespace Meridian.Strategies.Services;

/// <summary>
/// Aggregates reconciliation cases by governed root-cause code (reconciliation-005): how many cases
/// each code explains, how many are still active, how many differences recurred under it, and which
/// counterparties and source systems keep producing it.
/// </summary>
public static class ReconciliationRootCauseReport
{
    public const string UnassignedRootCause = "Unassigned";

    /// <summary>Repeat offenders listed per code; a key needs at least two cases to be listed.</summary>
    public const int MaxRepeatOffenders = 5;

    public static IReadOnlyList<ReconciliationRootCauseSummaryDto> Build(IEnumerable<ReconciliationBreakQueueItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);

        return items
            .GroupBy(static item => string.IsNullOrWhiteSpace(item.RootCauseCode) ? UnassignedRootCause : item.RootCauseCode.Trim(),
                StringComparer.OrdinalIgnoreCase)
            .Select(static group =>
            {
                var cases = group.ToArray();
                return new ReconciliationRootCauseSummaryDto(
                    RootCauseCode: group.Key,
                    CaseCount: cases.Length,
                    ActiveCaseCount: cases.Count(static item => item.Status is ReconciliationBreakQueueStatus.Open or ReconciliationBreakQueueStatus.InReview),
                    RecurringLineageCount: cases
                        .Where(static item => !string.IsNullOrWhiteSpace(item.Lineage?.LineageId))
                        .GroupBy(static item => item.Lineage!.LineageId, StringComparer.Ordinal)
                        .Count(static lineage => lineage.Count() > 1),
                    RepeatCounterparties: RepeatOffenders(cases, static item => item.Counterparty),
                    RepeatSourceSystems: RepeatOffenders(cases, static item => item.SourceSystem));
            })
            .OrderBy(static summary => string.Equals(summary.RootCauseCode, UnassignedRootCause, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(static summary => summary.CaseCount)
            .ThenBy(static summary => summary.RootCauseCode, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static IReadOnlyList<ReconciliationRootCauseRepeatDto> RepeatOffenders(
        IEnumerable<ReconciliationBreakQueueItem> cases,
        Func<ReconciliationBreakQueueItem, string?> key)
        => cases
            .Select(key)
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .GroupBy(static value => value!.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(static group => group.Count() > 1)
            .Select(static group => new ReconciliationRootCauseRepeatDto(group.Key, group.Count()))
            .OrderByDescending(static repeat => repeat.CaseCount)
            .ThenBy(static repeat => repeat.Key, StringComparer.OrdinalIgnoreCase)
            .Take(MaxRepeatOffenders)
            .ToArray();
}
