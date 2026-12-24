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
    public static IReadOnlyList<SettledCrystallization> SettledCrystallizations(IRecurringJournalSession session, RecurringJournalScope scope, DateOnly before)
    {
        var limits = session.CurrentSchedules.ToDictionary(static item => item.ScheduleId, session.LastRunLimit, StringComparer.OrdinalIgnoreCase);
        return session.Occurrences.Where(item => item.EffectiveDate < before && RecurringJournalSettlement.NeededNoDraft(item)
                && FundFeeScheduleService.SameBook(item.ScheduleDefinition.Scope, scope)
                && IsPerformanceFee(item.TemplateDefinition) && IsCrystallizing(item.ScheduleDefinition)
                && !(item.EffectiveDate > limits.GetValueOrDefault(item.ScheduleDefinition.ScheduleId)))
            .Select(static item => new SettledCrystallization(item.EffectiveDate, item.SettledPerformanceFee)).Distinct().OrderBy(static item => item.Date).ToArray();
    }

    /// <summary>
    /// The first run of another performance fee schedule that a fee measured on <paramref name="date"/> must wait for, or
    /// null. The fee is cumulative across the book's schedules, so an earlier run still to be drafted or posted would book
    /// the same fee again, and a crystallizing one decides the mark. Every retained run counts, whichever version claimed
    /// it: a new version with other dates must not hide an open journal or an undecided mark. On the same date only an
    /// existing draft counts, so two schedules never wait for each other.
    /// </summary>
    /// <param name="own">
    /// Whether <paramref name="other"/> is the schedule being measured. Its planned runs follow each other already, so
    /// only its retained ones are looked up.
    /// </param>
    public static async Task<(DateOnly Date, string Reason)?> FindUnsettledRunAsync(IRecurringJournalSession session,
        IManualJournalEntryDraftStore drafts, RecurringScheduleDefinition other, DateOnly date, CancellationToken ct, bool own = false)
    {
        var schedule = other.Schedule.ToSchedule();
        var limit = session.LastRunLimit(other);
        var runs = session.Occurrences.Where(item => Same(item.ScheduleDefinition.ScheduleId, other.ScheduleId) && (item.EffectiveDate < date || (!own && item.EffectiveDate == date)))
            .ToDictionary(static item => item.EffectiveDate);
        var planned = new HashSet<DateOnly>();
        for (var index = 0; schedule.EffectiveDateFor(index) is var next && next <= date && !(next > limit); index++)
            planned.Add(next);
        foreach (var due in (own ? runs.Keys : runs.Keys.Union(planned)).Order())
        {
            var run = runs.GetValueOrDefault(due);
            if (run is not null && RecurringJournalSettlement.NeededNoDraft(run))
                continue;
            if (run is null || !RecurringJournalSettlement.WasDrafted(run))
            {
                var changed = run?.State == RecurringOccurrenceState.DefinitionChanged;
                var crystallizes = (planned.Contains(due) && IsCrystallizing(other)) || (run is not null && IsCrystallizing(run.ScheduleDefinition));
                // An accrual that stopped before it was drafted, because its terms changed, is covered by the cumulative
                // fee. A crystallization is not: until it is completed or given up, the mark is undecided.
                if (due == date || (changed && !crystallizes))
                    continue;
                // The current version has no such date to end before, so ending the schedule at all gives the run up.
                var givenUpByAnyEnd = changed && !planned.Contains(due);
                if (givenUpByAnyEnd && session.GetStop(other.ScheduleId) is not null)
                    continue;
                // It can no longer be made, and what it would have charged is in the later crystallization.
                if (await FindLaterCrystallizationAsync(session, drafts, other.Scope, due, ct).ConfigureAwait(false) is not null)
                    continue;
                if (changed)
                    return (due, $"Performance fee schedule '{other.ScheduleId}' crystallizes on {due:yyyy-MM-dd}, but that occurrence stopped when its schedule changed. It decides the high-water mark for this amount; restore the schedule version that claimed it and complete it, or end that schedule{(givenUpByAnyEnd ? "" : " before it")}.");
                var state = run is null ? "not yet processed" : run.State.ToString();
                return (due, crystallizes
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
            return (due, $"Performance fee schedule '{other.ScheduleId}' has a journal for {due:yyyy-MM-dd} that is {(draft is null ? "missing its retained draft" : $"in status {draft.Status}")}. {(own ? "This run would accrue the same fee" : "Both schedules accrue the same fee")}; post or reject that journal, or post its correction, first.{restore}");
        }

        return null;
    }

    /// <summary>
    /// The first run of the book after <paramref name="date"/> that crystallized a fee, or whose journal will, or null.
    /// Such a run already charges the performance of every earlier day, but a run dated before it cannot see that in
    /// the ledger and would charge it again. A rejected journal, or one whose reversal is posted, charges nothing.
    /// </summary>
    public static async Task<LaterCrystallization?> FindLaterCrystallizationAsync(IRecurringJournalSession session, IManualJournalEntryDraftStore drafts,
        RecurringJournalScope scope, DateOnly date, CancellationToken ct)
    {
        foreach (var run in session.Occurrences.Where(item => item.EffectiveDate > date && FundFeeScheduleService.SameBook(item.ScheduleDefinition.Scope, scope)
                     && IsPerformanceFee(item.TemplateDefinition) && IsCrystallizing(item.ScheduleDefinition)).OrderBy(static item => item.EffectiveDate))
        {
            var id = run.ScheduleDefinition.ScheduleId;
            if (RecurringJournalSettlement.NeededNoDraft(run))
            {
                if (run.SettledPerformanceFee is not null && !(run.EffectiveDate > session.LastRunLimit(session.GetCurrentSchedule(id))))
                    return new(id, run.EffectiveDate, null);
                continue;
            }

            // A run interrupted after its draft was saved is still only claimed in the registry.
            var draft = await drafts.GetAsync(run.ScheduleDefinition.Scope.FundProfileId, run.DraftId, ct, scope.TenantId, scope.CompanyId).ConfigureAwait(false);
            if (draft is null ? !RecurringJournalSettlement.WasDrafted(run) : draft.Status == ManualJournalEntryStatusDto.Rejected)
                continue;
            if (draft?.Status == ManualJournalEntryStatusDto.Reversed && RecurringJournalSettlement.CorrectionIsPosted(draft,
                    await drafts.ListAsync(run.ScheduleDefinition.Scope.FundProfileId, scope.LedgerBookId, ct, scope.TenantId, scope.CompanyId).ConfigureAwait(false)))
                continue;
            return new(id, run.EffectiveDate, draft is null || RecurringJournalSettlement.IsSettled(draft, []) ? null : draft.Status);
        }

        return null;
    }

    /// <summary>A crystallizing run dated after the one being measured.</summary>
    /// <param name="OpenJournal">The status of its journal while that can still be posted or rejected, otherwise null.</param>
    public sealed record LaterCrystallization(string ScheduleId, DateOnly Date, ManualJournalEntryStatusDto? OpenJournal)
    {
        /// <summary>Why a run on <paramref name="date"/> of <paramref name="scheduleId"/> is not calculated, and what releases it.</summary>
        public string Reason(string scheduleId, DateOnly date)
        {
            var charged = OpenJournal is { } status
                ? $"Performance fee schedule '{ScheduleId}' has a journal for {Date:yyyy-MM-dd} in status {status} that crystallizes this book's fee"
                : $"Performance fee schedule '{ScheduleId}' already crystallized this book's fee on {Date:yyyy-MM-dd}";
            var release = Same(ScheduleId, scheduleId)
                ? $"Restore the schedule version that ran on {Date:yyyy-MM-dd}."
                : $"End this schedule before {date:yyyy-MM-dd} and register a new one for runs after {Date:yyyy-MM-dd}.";
            return $"{charged}, so a run on {date:yyyy-MM-dd} would charge it again. {(OpenJournal is null ? "" : "Reject that journal if it is wrong. Otherwise: ")}{release}";
        }
    }

    private static bool Same(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static bool IsCrystallizing(RecurringScheduleDefinition schedule) => schedule.Schedule.Parameters.GetValueOrDefault("crystallize") == 1m;
}
