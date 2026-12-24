using Meridian.Contracts.Workstation;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;

namespace Meridian.FinancialOperations.FundAdministration;

/// <summary>
/// What a book's other performance fee schedules must have settled before a performance fee is measured, and which
/// earlier runs crystallized it. The runner and the fee preview share this, so both measure from the same mark.
/// </summary>
public static class PerformanceFeeScheduleHistory
{
    public static bool IsPerformanceFee(RecurringTemplateDefinition template)
        => string.Equals(template.Template.Calculation?.Kind, FundFeeScheduleService.PerformanceFee, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Earlier crystallizing runs of the book, under any schedule version, that completed without a journal. A run after
    /// its schedule's end was not kept, whether it had been calculated or not, so it sets no mark.
    /// </summary>
    public static IReadOnlyList<DateOnly> SettledCrystallizations(IRecurringJournalSession session, RecurringJournalScope scope, DateOnly before)
    {
        var limits = session.CurrentSchedules.ToDictionary(static item => item.ScheduleId, session.LastRunLimit, StringComparer.OrdinalIgnoreCase);
        return session.Occurrences.Where(item => item.EffectiveDate < before && RecurringJournalSettlement.NeededNoDraft(item)
                && FundFeeScheduleService.SameBook(item.ScheduleDefinition.Scope, scope)
                && IsPerformanceFee(item.TemplateDefinition) && IsCrystallizing(item.ScheduleDefinition)
                && !(item.EffectiveDate > limits.GetValueOrDefault(item.ScheduleDefinition.ScheduleId)))
            .Select(static item => item.EffectiveDate).Distinct().Order().ToArray();
    }

    /// <summary>
    /// The first run of another performance fee schedule that a fee measured on <paramref name="date"/> must wait for, or
    /// null. The fee is cumulative across the book's schedules, so an earlier run still to be drafted or posted would book
    /// the same fee again, and a crystallizing one decides the mark. Only runs the schedule will still make count. On the
    /// same date only an existing draft counts, so two schedules never wait for each other.
    /// </summary>
    public static async Task<(DateOnly Date, string Reason)?> FindUnsettledRunAsync(IRecurringJournalSession session,
        IManualJournalEntryDraftStore drafts, RecurringScheduleDefinition other, DateOnly date, CancellationToken ct)
    {
        var schedule = other.Schedule.ToSchedule();
        var limit = session.LastRunLimit(other);
        var runs = session.Occurrences.Where(item => string.Equals(item.ScheduleDefinition.ScheduleId, other.ScheduleId, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(static item => item.EffectiveDate);
        for (var index = 0; ; index++)
        {
            var due = schedule.EffectiveDateFor(index);
            if (due > date || due > limit)
                return null;
            var run = runs.GetValueOrDefault(due);
            if (run is not null && RecurringJournalSettlement.NeededNoDraft(run))
                continue;
            if (run is null || !RecurringJournalSettlement.WasDrafted(run))
            {
                // A run that stopped before it was drafted, because its terms changed, is covered by the cumulative fee.
                if (due == date || run?.State == RecurringOccurrenceState.DefinitionChanged)
                    continue;
                var state = run is null ? "not yet processed" : run.State.ToString();
                return (due, IsCrystallizing(other)
                    ? $"Performance fee schedule '{other.ScheduleId}' crystallizes on {due:yyyy-MM-dd} and that occurrence is {state}. It decides the high-water mark for this amount; clear that occurrence's own blocker first, or end that schedule before it."
                    : $"Performance fee schedule '{other.ScheduleId}' has a {due:yyyy-MM-dd} occurrence that is {state}. Both schedules accrue the same fee; clear that occurrence's own blocker first, or end that schedule before it.");
            }

            var draft = await drafts.GetAsync(other.Scope.FundProfileId, run.DraftId, ct, other.Scope.TenantId, other.Scope.CompanyId).ConfigureAwait(false);
            var all = draft is null || !RecurringJournalSettlement.IsCorrected(draft) ? []
                : await drafts.ListAsync(other.Scope.FundProfileId, other.Scope.LedgerBookId, ct, other.Scope.TenantId, other.Scope.CompanyId).ConfigureAwait(false);
            if (draft is not null && RecurringJournalSettlement.IsSettled(draft, all))
                continue;
            // The draft of a changed schedule cannot post now, but can once its version is restored.
            var restore = run.State == RecurringOccurrenceState.DefinitionChanged ? " Restore the schedule version it was drafted under to do so." : "";
            return (due, $"Performance fee schedule '{other.ScheduleId}' has a journal for {due:yyyy-MM-dd} that is {(draft is null ? "missing its retained draft" : $"in status {draft.Status}")}. Both schedules accrue the same fee; post or reject that journal, or post its correction, first.{restore}");
        }
    }

    private static bool IsCrystallizing(RecurringScheduleDefinition schedule) => schedule.Schedule.Parameters.GetValueOrDefault("crystallize") == 1m;
}
