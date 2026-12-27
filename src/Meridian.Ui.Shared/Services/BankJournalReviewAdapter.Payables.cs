using System.Globalization;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Services;

namespace Meridian.Ui.Shared.Services;

internal sealed partial class BankJournalReviewAdapter
{
    private async Task<BankJournalReview> ReviewPaymentAsync(ReconciliationBreakQueueItem item, StatementRunWorkflowResult run,
        AccountingConfigurationWorkspaceDto chart, CancellationToken ct) => journals is null || accounts is null
        ? BankJournalReview.Block("Posted journals or bank account records are unavailable, so this payment cannot be linked to an accrual.")
        : BankJournalProposalPolicy.EvaluatePayment(item, run, chart, await ReadPayableJournalsAsync(journals, item.LedgerBookId!.Value, ct).ConfigureAwait(false),
            (await accounts.GetAccountAsync(item.StatementEvidence!.Match.BankActivity!.AccountId, ct).ConfigureAwait(false))?.EntityId);

    internal static async Task<IReadOnlyList<OpenPayable>> ReadOpenPayablesAsync(ILedgerJournalStore journals, Guid bookId, CancellationToken ct) =>
        PayableSettlements.FindOpen(await ReadPayableJournalsAsync(journals, bookId, ct).ConfigureAwait(false));

    internal static async Task<IReadOnlyList<LedgerJournalEntryRecord>> ReadPayableJournalsAsync(ILedgerJournalStore journals, Guid bookId, CancellationToken ct,
        Guid? except = null)
    {
        var posted = new List<LedgerJournalEntryRecord>();
        foreach (var name in PayableSettlements.AccountNames)
            posted.AddRange(await journals.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: bookId, AccountName: name), ct).ConfigureAwait(false));
        return posted.Where(record => record.Entry.JournalEntryId != except).ToArray();
    }

    // The confirmed statement line is the evidence of payment and stays on the journal. Nothing else is retained.
    private async Task<BankSettlementTerms> PreparePaymentAsync(ReconciliationBreakQueueItem item, BankSettlementOption option,
        BankMovementJournalSource movement, CancellationToken ct)
    {
        var amount = -decimal.Parse(movement.SignedAmount, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
        var chosen = journals is null ? [] : (await ReadOpenPayablesAsync(journals, item.LedgerBookId!.Value, ct).ConfigureAwait(false))
            .Where(payable => BankJournalProposalPolicy.PayableSettlementId(payable) == option.Id && payable.OpenAmount >= amount).ToArray();
        if (chosen is not [var accrual])
            throw new ReconciliationBreakAdjustmentConflictException(
                "The accrual changed after the proposal was shown. Reload the case and review the current proposal.");
        // The accrual or its book names the entity that owes it. Otherwise it is the entity whose cash was paid.
        var book = await journals!.GetLedgerBookAsync(item.LedgerBookId!.Value, ct).ConfigureAwait(false);
        var bookEntity = BankJournalProposalPolicy.BookEntity(book?.FundStructureNodeKind, book?.FundStructureNodeId);
        var payer = (await accounts!.GetAccountAsync(movement.FinancialAccountId, ct).ConfigureAwait(false))?.EntityId;
        if (!BankJournalProposalPolicy.SharesEntity(accrual, bookEntity, payer))
            throw new ReconciliationBreakAdjustmentConflictException("The accrual and this bank account belong to different legal entities.");
        var entity = BankJournalProposalPolicy.PayableEntity(accrual, bookEntity) ?? payer?.ToString("D");
        return new(null, entity, ManualJournalEntryTypeDto.General, null, LedgerDimensionMapper.ToDto(accrual.Dimensions),
            accrual.Account.FinancialAccountId, FormattableString.Invariant($"Payment of {accrual.Description} (accrued {accrual.AccruedOn:yyyy-MM-dd})"))
        { Payable = new(accrual.JournalEntryId, option.OffsetAccountPath, accrual.Account.FinancialAccountId) };
    }
}
