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

    // Finds the loans with cash activity near the booking date, then everything ever posted to their cash.
    internal static async Task<IReadOnlyList<LedgerJournalEntryRecord>> ReadLoanCashJournalsAsync(ILedgerJournalStore journals, Guid bookId,
        DateOnly bookedOn, CancellationToken ct)
    {
        var recent = await journals.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: bookId,
            EffectiveFrom: bookedOn.AddDays(-LoanCashSettlements.OfferDays), EffectiveTo: bookedOn)
        { RuleIds = LoanCashSettlements.CashEvents }, ct).ConfigureAwait(false);
        return await ReadLoanAccountsAsync(journals, bookId, recent.Select(record => LoanCashSettlements.FindLoanAccount(record.Entry)).OfType<LedgerAccount>(), ct)
            .ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<LedgerJournalEntryRecord>> ReadLoanAccountsAsync(ILedgerJournalStore journals, Guid bookId,
        IEnumerable<LedgerAccount> loanAccounts, CancellationToken ct)
    {
        var posted = new List<LedgerJournalEntryRecord>();
        foreach (var named in loanAccounts.Distinct().GroupBy(account => account.Name))
            posted.AddRange(await journals.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: bookId, AccountName: named.Key)
            { FinancialAccountIds = named.Select(account => account.FinancialAccountId!).ToArray() }, ct).ConfigureAwait(false));
        return posted;
    }

    /// <summary>What is left to place of one loan journal's cash, leaving out a journal that is being checked itself.</summary>
    internal static async Task<OpenLoanCash?> ReadOpenLoanCashAsync(ILedgerJournalStore journals, Guid bookId, Guid loanJournalId, CancellationToken ct,
        Guid? except = null)
    {
        var source = (await journals.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: bookId, JournalEntryId: loanJournalId), ct).ConfigureAwait(false))
            .SingleOrDefault(record => record.Entry.JournalEntryId == loanJournalId);
        if (source is null || LoanCashSettlements.FindLoanAccount(source.Entry) is not { } account)
            return null;
        var posted = await ReadLoanAccountsAsync(journals, bookId, [account], ct).ConfigureAwait(false);
        return LoanCashSettlements.FindOpen(posted.Where(record => record.Entry.JournalEntryId != except))
            .SingleOrDefault(cash => cash.JournalEntryId == loanJournalId);
    }

    private async Task<BankSettlementTerms> PrepareLoanCashAsync(ReconciliationBreakQueueItem item, BankSettlementOption option,
        BankMovementJournalSource movement, CancellationToken ct)
    {
        const string changed = "The loan activity changed after the proposal was shown. Reload the case and review the current proposal.";
        var signed = decimal.Parse(movement.SignedAmount, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
        if (journals is null || accounts is null || !Guid.TryParse(option.Id.AsSpan(BankSettlementOption.LoanPrefix.Length), out var loanJournalId) ||
            await ReadOpenLoanCashAsync(journals, item.LedgerBookId!.Value, loanJournalId, ct).ConfigureAwait(false) is not { } cash ||
            Math.Sign(cash.OpenAmount) != Math.Sign(signed) || Math.Abs(cash.OpenAmount) < Math.Abs(signed))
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
