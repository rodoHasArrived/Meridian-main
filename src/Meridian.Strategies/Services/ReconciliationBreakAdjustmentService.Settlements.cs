using Meridian.Contracts.Ledger;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.Workstation;

namespace Meridian.Strategies.Services;

/// <summary>
/// The server's posting terms for the open item a deposit settles. They replace the ordinary adjustment
/// terms, so the journal passes the same controls as any other settlement of that item.
/// </summary>
public sealed record BankSettlementTerms(
    string PeriodId,
    string EntityId,
    ManualJournalEntryTypeDto EntryType,
    TreasuryLedgerContextDto TreasuryContext,
    LedgerDimensionSetDto Dimensions,
    string OffsetFinancialAccountId,
    string Description)
{
    public string? PrivateCapitalAuthorityJson { get; init; }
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
            ?? throw new ReconciliationBreakAdjustmentConflictException("Select one of the open items this deposit can settle.");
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
            PeriodId = terms.PeriodId,
            EntityId = terms.EntityId,
            Memo = memo,
            TreasuryContext = terms.TreasuryContext,
            PrivateCapitalAuthorityJson = terms.PrivateCapitalAuthorityJson,
            Lines = draft.Lines.Select(line => line with
            {
                EntityId = terms.EntityId,
                Description = memo,
                Dimensions = terms.Dimensions,
                LedgerAccountFinancialAccountId = line.LedgerAccountFinancialAccountId ?? terms.OffsetFinancialAccountId
            }).ToArray()
        };
    }
}
