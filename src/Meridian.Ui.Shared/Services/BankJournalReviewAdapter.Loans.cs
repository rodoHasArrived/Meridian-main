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
    // A deposit may be a repayment and a payment may be a drawdown, whatever else could explain either.
    private async Task<BankJournalReview> WithLoanCashAsync(BankJournalReview review, ReconciliationBreakQueueItem item, StatementRunWorkflowResult run,
        AccountingConfigurationWorkspaceDto chart, CancellationToken ct)
    {
        if (review.PossibleDuplicate || journals is null || accounts is null)
            return review;
        var bank = item.StatementEvidence!.Match.BankActivity!;
        var posted = await ReadLoanCashJournalsAsync(journals, item.LedgerBookId!.Value, bank.Classifications![0].BookingDate, ct).ConfigureAwait(false);
        return BankJournalProposalPolicy.Combine(review, BankJournalProposalPolicy.EvaluateLoanCash(item, run, chart, posted,
            (await accounts.GetAccountAsync(bank.AccountId, ct).ConfigureAwait(false))?.EntityId));
    }

    internal static async Task<IReadOnlyList<LedgerJournalEntryRecord>> ReadLoanCashJournalsAsync(ILedgerJournalStore journals, Guid bookId,
        DateOnly bookedOn, CancellationToken ct, Guid? except = null) =>
        (await LoanCashSettlements.ReadAsync(query => journals.QueryAsync(query, ct), bookId, bookedOn).ConfigureAwait(false))
            .Where(record => record.Entry.JournalEntryId != except).ToArray();

    private async Task<BankSettlementTerms> PrepareLoanCashAsync(ReconciliationBreakQueueItem item, BankSettlementOption option,
        BankMovementJournalSource movement, CancellationToken ct)
    {
        const string changed = "The loan activity changed after the proposal was shown. Reload the case and review the current proposal.";
        var signed = decimal.Parse(movement.SignedAmount, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
        if (journals is null || accounts is null || !Guid.TryParse(option.Id.AsSpan(BankSettlementOption.LoanPrefix.Length), out var loanJournalId) ||
            await ReadLoanCashJournalsAsync(journals, item.LedgerBookId!.Value, movement.BookingDate, ct).ConfigureAwait(false) is not { } posted ||
            LoanCashSettlements.FindPossibleMove(posted, signed, movement.BookingDate) is not null ||
            LoanCashSettlements.FindOpen(posted).SingleOrDefault(open => open.JournalEntryId == loanJournalId) is not { } cash ||
            Math.Sign(cash.OpenAmount) != Math.Sign(signed) || Math.Abs(cash.OpenAmount) < Math.Abs(signed) ||
            LoanCashSettlements.FindUnnamedMove(posted, cash, movement.BookingDate) is not null)
            throw new ReconciliationBreakAdjustmentConflictException(changed);
        var book = await journals.GetLedgerBookAsync(item.LedgerBookId!.Value, ct).ConfigureAwait(false);
        var bookEntity = BankJournalProposalPolicy.BookEntity(book?.FundStructureNodeKind, book?.FundStructureNodeId);
        var holder = (await accounts.GetAccountAsync(movement.FinancialAccountId, ct).ConfigureAwait(false))?.EntityId;
        if (!BankJournalProposalPolicy.OwnsBook(bookEntity, holder))
            throw new ReconciliationBreakAdjustmentConflictException("The loan book and this bank account belong to different legal entities.");
        // The loan line's own entity is the borrower, so the entity comes from the book or the bank account.
        return new(null, bookEntity ?? holder?.ToString("D"), ManualJournalEntryTypeDto.General, null,
            LedgerDimensionMapper.ToDto(new LedgerLineDimensionSet(CounterpartyId: cash.CounterpartyId)), cash.Account.FinancialAccountId,
            FormattableString.Invariant($"Bank cash for {cash.Description} on {cash.Loan} (recorded {cash.RecordedOn:yyyy-MM-dd})"))
        { LoanCash = new(cash.JournalEntryId, option.OffsetAccountPath, cash.Account.FinancialAccountId!) };
    }
}
