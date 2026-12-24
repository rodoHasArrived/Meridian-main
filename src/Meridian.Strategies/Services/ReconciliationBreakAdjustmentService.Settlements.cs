using Meridian.Contracts.Ledger;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.Workstation;

namespace Meridian.Strategies.Services;

/// <summary>
/// The server's posting terms for the open item a deposit or payment settles. They replace the ordinary adjustment
/// terms, so the journal passes the same controls as any other settlement of that item.
/// A term the item does not decide is null and keeps the reviewed value.
/// </summary>
public sealed record BankSettlementTerms(
    string? PeriodId,
    string? EntityId,
    ManualJournalEntryTypeDto EntryType,
    TreasuryLedgerContextDto? TreasuryContext,
    LedgerDimensionSetDto? Dimensions,
    string? OffsetFinancialAccountId,
    string Description)
{
    public string? PrivateCapitalAuthorityJson { get; init; }
    public BankPayableSource? Payable { get; init; }
    public BankLoanCashSource? LoanCash { get; init; }
}

/// <summary>Resolves the chosen item again from its own records and retains the bank evidence for it.</summary>
public delegate Task<BankSettlementTerms> PrepareBankSettlement(ReconciliationBreakQueueItem item, BankSettlementOption option,
    BankMovementJournalSource movement, string actor, CancellationToken ct);

public sealed partial class ReconciliationBreakAdjustmentService
{
    // The reviewer must name the item even when only one fits. The amount alone never proves the source.
    private static BankSettlementOption? RequireSettlement(BankJournalProposal proposal, string? settlementId, string offset)
    {
        if (proposal.Settlements is not { } options)
            return string.IsNullOrWhiteSpace(settlementId) ? null
                : throw new ReconciliationBreakAdjustmentConflictException("This bank movement does not settle another item.");
        return options.SingleOrDefault(option => option.Id == settlementId?.Trim() && option.OffsetAccountPath == offset)
            ?? throw new ReconciliationBreakAdjustmentConflictException("Select one of the open items this bank movement can settle.");
    }

    /// <summary>The case as its proposal is reviewed when a rejected journal may be prepared again.</summary>
    public static ReconciliationBreakQueueItem WithoutJournalLink(ReconciliationBreakQueueItem item) =>
        item with { EvidenceLinks = (item.EvidenceLinks ?? []).Where(link => !IsJournalLink(link)).ToArray() };

    // A rejected journal keeps its identity, so the case never has two. Only its terms are prepared again.
    private static bool CanRelink(ManualJournalEntryDraftDto draft, PrepareReconciliationBreakAdjustmentRequest request) =>
        draft is { Status: ManualJournalEntryStatusDto.Rejected, BankMovement.SettlementId: not null } &&
        !string.IsNullOrWhiteSpace(request.SettlementId) && !string.IsNullOrWhiteSpace(request.ProposalFingerprint);

    private static void RequireSameSettlement(ManualJournalEntryDraftDto draft, PrepareReconciliationBreakAdjustmentRequest request)
    {
        if (draft.BankMovement?.SettlementId is { } chosen && chosen != request.SettlementId?.Trim())
            throw new ReconciliationBreakAdjustmentConflictException(
                $"Journal {draft.JournalEntryId:D} ({draft.Status}) already links this case to another open item. Submit and reject that journal, then choose again.");
    }

    // Recorded before the save, so the case never lacks a change its journal shows. It also moves the case
    // version on, so a late copy of this request cannot revive the journal if it is rejected again.
    private async Task<ReconciliationBreakQueueItem> RecordRelinkAsync(ReconciliationBreakQueueScope scope, ReconciliationBreakQueueItem item,
        ManualJournalEntryDraftDto rejected, PrepareReconciliationBreakAdjustmentRequest request, string actor,
        OperationsActionOriginDto actionOrigin, CancellationToken ct)
    {
        var command = new ReconciliationCaseworkCommand(item.BreakId, ReconciliationCaseworkAction.LinkEvidence, actor,
            CommandId: $"break-adjustment-relink:{rejected.JournalEntryId:N}:{rejected.Version}:{item.Version}",
            CorrelationId: "recon-break-adjustment|" + item.BreakId, Source: CommandSource, ExpectedVersion: item.Version,
            Reason: request.Reason.Trim(),
            Note: $"Preparing rejected journal {rejected.JournalEntryId:D} again for {request.SettlementId!.Trim()} (was {rejected.BankMovement!.SettlementId}).",
            EvidenceLinks: [BuildJournalLink(item.FundProfileId!, rejected.JournalEntryId)], ActionOrigin: actionOrigin);
        var transition = await _applyCasework(scope, command, ct).ConfigureAwait(false);
        return transition is { Status: ReconciliationBreakQueueTransitionStatus.Success, Item: { } updated } ? updated
            : throw new ReconciliationBreakAdjustmentConflictException(
                $"The case could not record the new choice: {transition.Error ?? transition.Status.ToString()}. Reload the case and try again.");
    }

    private async Task<ManualJournalEntryDraftDto> ApplySettlementAsync(ManualJournalEntryDraftDto draft, ReconciliationBreakQueueItem item,
        BankSettlementOption option, BankMovementJournalSource movement, string actor, CancellationToken ct)
    {
        if (_prepareSettlement is null)
            throw new ReconciliationBreakAdjustmentConflictException("Settlement records are unavailable. Refresh the case before preparing an adjustment.");
        var terms = await _prepareSettlement(item, option, movement, actor, ct).ConfigureAwait(false);
        var memo = $"{terms.Description}. {draft.Memo}";
        return draft with
        {
            EntryType = terms.EntryType,
            PeriodId = terms.PeriodId ?? draft.PeriodId,
            EntityId = terms.EntityId ?? draft.EntityId,
            Memo = memo,
            TreasuryContext = terms.TreasuryContext ?? draft.TreasuryContext,
            BankMovement = movement with { SettlementId = option.Id, Payable = terms.Payable, LoanCash = terms.LoanCash },
            PrivateCapitalAuthorityJson = terms.PrivateCapitalAuthorityJson,
            Lines = draft.Lines.Select(line => line with
            {
                EntityId = terms.EntityId ?? line.EntityId,
                Description = memo,
                Dimensions = terms.Dimensions,
                LedgerAccountFinancialAccountId = line.LedgerAccountFinancialAccountId ?? terms.OffsetFinancialAccountId
            }).ToArray()
        };
    }
}
