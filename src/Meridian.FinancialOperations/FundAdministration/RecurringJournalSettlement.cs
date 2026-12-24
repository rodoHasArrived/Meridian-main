using Meridian.Contracts.Ledger;

namespace Meridian.FinancialOperations.FundAdministration;

/// <summary>
/// When a recurring occurrence's journal is final. The runner and the fee preview share this, so a preview
/// cannot keep waiting for a run that the runner already counts as settled.
/// </summary>
public static class RecurringJournalSettlement
{
    /// <summary>Whether the occurrence ever became a draft; a posted one is marked Blocked once its period closes.</summary>
    public static bool WasDrafted(RecurringOccurrenceRecord occurrence)
        => occurrence.State == RecurringOccurrenceState.Drafted
            || occurrence.History.Any(static item => item.State == RecurringOccurrenceState.Drafted);

    /// <summary>
    /// Whether the occurrence completed with nothing to post. A later schedule version relabels every retained
    /// occurrence as changed, so its history decides, not only its current state.
    /// </summary>
    public static bool NeededNoDraft(RecurringOccurrenceRecord occurrence)
        => occurrence.State == RecurringOccurrenceState.NoDraftRequired
            || (occurrence.State == RecurringOccurrenceState.DefinitionChanged && !WasDrafted(occurrence)
                && occurrence.History.LastOrDefault(static item => item.State != RecurringOccurrenceState.DefinitionChanged)?.State == RecurringOccurrenceState.NoDraftRequired);

    /// <summary>
    /// Whether the ledger already holds everything the journal will post. Marking a journal reversed or rebooked only
    /// opens its correction; the ledger still holds the original amount until that correction posts.
    /// </summary>
    public static bool IsSettled(ManualJournalEntryDraftDto draft, IReadOnlyList<ManualJournalEntryDraftDto> all)
        => draft.Status is ManualJournalEntryStatusDto.Posted or ManualJournalEntryStatusDto.CloseLocked or ManualJournalEntryStatusDto.Rejected
            || (IsCorrected(draft) && CorrectionIsPosted(draft, all));

    /// <summary>Whether the journal was reversed or rebooked, so its correction decides.</summary>
    public static bool IsCorrected(ManualJournalEntryDraftDto draft)
        => draft.Status is ManualJournalEntryStatusDto.Reversed or ManualJournalEntryStatusDto.Rebooked;

    public static bool CorrectionIsPosted(ManualJournalEntryDraftDto corrected, IReadOnlyList<ManualJournalEntryDraftDto> all)
    {
        var current = corrected;
        for (var depth = 0; depth < 16; depth++)
        {
            var id = current.JournalEntryId;
            var next = current.Status == ManualJournalEntryStatusDto.Reversed
                ? all.FirstOrDefault(item => item.ReversalOfJournalEntryId == id && item.Status != ManualJournalEntryStatusDto.Rejected)
                : all.FirstOrDefault(item => item.RebookedFromJournalEntryId == id && item.Status != ManualJournalEntryStatusDto.Rejected);
            if (next is null)
                return false;
            if (next.Status is ManualJournalEntryStatusDto.Posted or ManualJournalEntryStatusDto.CloseLocked)
                return true;
            if (!IsCorrected(next))
                return false;
            current = next;
        }

        return false;
    }
}
