using System.Globalization;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Reconciliation;

namespace Meridian.Ui.Shared.Services;

public sealed partial class ManualJournalEntryWorkbenchService
{
    // A linked bank draft stays editable, but it cannot be submitted or posted as a different movement.
    private static void ValidateBankMovement(
        ManualJournalEntryDraftDto draft, List<AccountingConfigurationValidationIssueDto> issues)
    {
        if (draft.BankMovement?.FindDifference(draft) is { } difference)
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
