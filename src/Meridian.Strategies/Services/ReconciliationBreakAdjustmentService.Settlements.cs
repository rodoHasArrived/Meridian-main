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
            BankMovement = movement with { SettlementId = option.Id, Payable = terms.Payable },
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
