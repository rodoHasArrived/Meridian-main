using System.Globalization;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Reconciliation;
using static Meridian.Contracts.Text.TextPrimitives;

namespace Meridian.Ui.Shared.Services;

public sealed partial class ManualJournalEntryWorkbenchService
{
    // A linked bank draft stays editable, but it cannot be submitted or posted as a different movement.
    private async Task ValidateBankMovementAsync(
        ManualJournalEntryDraftDto draft, List<AccountingConfigurationValidationIssueDto> issues, CancellationToken ct)
    {
        if (draft.BankMovement is not { } movement)
            return;
        // A rejected draft can be edited back to life after a later case recorded the same movement.
        var bookDrafts = await _draftStore.ListAsync(NormalizeFundProfileId(draft.FundProfileId), draft.LedgerBookId, ct,
            NormalizeOptional(draft.TenantId), NormalizeOptional(draft.CompanyId)).ConfigureAwait(false);
        if (movement.FindDuplicate(bookDrafts, draft.JournalEntryId) is { } recorded)
            issues.Add(Issue("manual-je.bank-movement-duplicate", AccountingConfigurationValidationSeverityDto.Critical,
                $"Journal {recorded.JournalEntryId:D} ({recorded.Status}) already records bank transaction {movement.ExternalTransactionId}.",
                "bankMovement", "Keep one journal for this bank transaction."));
        if (movement.FindDifference(draft) is { } difference)
            issues.Add(Issue("manual-je.bank-movement-changed", AccountingConfigurationValidationSeverityDto.Critical,
                difference, "bankMovement", "Restore the retained bank terms, or reject this draft and review the case."));
    }

    // The clone would otherwise reuse the posted adjustment's identity, and the ledger would refuse to post it.
    private static ManualJournalEntryDraftDto WithBreakCorrectionIdentity(ManualJournalEntryDraftDto correction) =>
        correction with
        {
            TreasuryContext = (correction.TreasuryContext ?? new TreasuryLedgerContextDto()) with
            { IdempotencyKey = "recon-break-adjustment-correction|" + correction.JournalEntryId.ToString("D") }
        };

    // The statement comparison reads these to clear the movement by its bank identity.
    private static void AddBankMovementTags(Dictionary<string, string> tags, ManualJournalEntryDraftDto draft)
    {
        if (draft.BankMovement is not { } movement)
            return;
        AddMetadataTag(tags, "reconciliationBreakId", draft.ReconciliationBreakId);
        AddMetadataTag(tags, "bankMovement.statementLineId", movement.StatementLineId.ToString("D"));
        AddMetadataTag(tags, "bankMovement.bankLineId", movement.BankLineId.ToString("D"));
        AddMetadataTag(tags, "bankMovement.proposalFingerprint", movement.ProposalFingerprint);
        AddMetadataTag(tags, "settlementDate", movement.ValueDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        AddMetadataTag(tags, BankMovementJournalSource.TransactionTypeTag, movement.TransactionType);
    }
}
