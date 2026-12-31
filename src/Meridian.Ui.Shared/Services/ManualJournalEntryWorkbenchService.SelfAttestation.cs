using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.AccountingClassification;

namespace Meridian.Ui.Shared.Services;

public sealed partial class ManualJournalEntryWorkbenchService
{
    private const string PeriodCloseKeyPrefix = "period-close|";
    private const int MaxCorrectionDepth = 32;

    /// <summary>
    /// Holds a different person to every decision on a prepared journal. The one exception is a statement
    /// or closing journal in a book set to single-person operation; it returns true so the step is labeled.
    /// </summary>
    private async Task<bool> RequireIndependentActorOrSelfAttestAsync(
        ManualJournalEntryDraftDto draft, JournalEntryLifecycleActionRequestDto request, CancellationToken ct)
    {
        var decides = request.Action is not (JournalEntryLifecycleActionDto.Validate or JournalEntryLifecycleActionDto.Submit);
        if (decides && SelfAttestedStep.SamePerson(draft.PreparedBy, request.Actor)
            && await (_journalStore as ILedgerBookOperationReader).IsAllowedAsync(draft.LedgerBookId, ct).ConfigureAwait(false)
            && await IsStatementOrClosingJournalAsync(draft, ct).ConfigureAwait(false))
            return request.Action != JournalEntryLifecycleActionDto.Reject;
        EnsureLifecycleActorIndependentFromPreparer(draft, request);
        return false;
    }

    /// <summary>
    /// Statement drafts and closing entries are made by the server from retained records. A correction
    /// qualifies through the journal it corrects. Journals a person typed keep separate reviewers.
    /// </summary>
    private async Task<bool> IsStatementOrClosingJournalAsync(ManualJournalEntryDraftDto draft, CancellationToken ct)
    {
        var current = draft;
        for (var depth = 0; depth < MaxCorrectionDepth; depth++)
        {
            if ((current.ReversalOfJournalEntryId ?? current.RebookedFromJournalEntryId) is not { } original)
                return ClassificationEvidence.IsProtected(current)
                    || current.EntryType == ManualJournalEntryTypeDto.ClosingEntry
                        && current.TreasuryContext?.IdempotencyKey?.StartsWith(PeriodCloseKeyPrefix, StringComparison.Ordinal) == true;
            if (await _draftStore.GetAsync(draft.FundProfileId, original, ct, draft.TenantId, draft.CompanyId).ConfigureAwait(false)
                    is not { } source || source.LedgerBookId != draft.LedgerBookId)
                return false;
            current = source;
        }

        return false;
    }

    /// <summary>Carries the label from the journal's approval or posting into the posted journal.</summary>
    private static string? SelfAttestationTag(ManualJournalEntryDraftDto draft, AccountingPostingCommandDto posting)
        => draft.LifecycleTransitions.Any(static step => step.SelfAttested && step.Action == JournalEntryLifecycleActionDto.Approve)
            || SelfAttestedStep.SamePerson(draft.PreparedBy, posting.Actor)
                ? SelfAttestedStep.JournalTagValue : null;
}
