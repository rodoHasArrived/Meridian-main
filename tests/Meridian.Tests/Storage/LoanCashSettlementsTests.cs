using FluentAssertions;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.Tests.Storage;

public sealed class LoanCashSettlementsTests
{
    private static readonly string Loan = Guid.NewGuid().ToString("D");

    [Fact]
    public void Open_NetsLinkedMovesAndTheirReversalsAgainstOneActivityOnly()
    {
        var (drawdown, receipt) = (Activity(-1000m, day: 1), Activity(100m, day: 2));
        var move = Move(-60m, day: 3, receipt);
        Open(drawdown, receipt).Should().Equal((drawdown.Entry.JournalEntryId, -1000m), (receipt.Entry.JournalEntryId, 100m));
        Open(drawdown, receipt, move).Should().Equal((drawdown.Entry.JournalEntryId, -1000m), (receipt.Entry.JournalEntryId, 40m));
        Open(drawdown, receipt, move, Move(60m, day: 4, corrects: move)).Should().Contain((receipt.Entry.JournalEntryId, 100m));
        Open(receipt, Move(-100m, day: 5, corrects: receipt)).Should().BeEmpty("the loan activity itself was reversed");
    }

    [Fact]
    public void Open_CountsAMoveThatNamesNoActivityAgainstTheOldestOfThatDirection()
    {
        var (drawdown, first, second) = (Activity(-1000m, day: 1), Activity(100m, day: 2), Activity(100m, day: 5));
        Open(drawdown, first, second, Move(-130m, day: 6)).Should().Equal((drawdown.Entry.JournalEntryId, -1000m), (second.Entry.JournalEntryId, 70m));
        Open(drawdown, first, Move(400m, day: 6)).Should().Equal((drawdown.Entry.JournalEntryId, -600m), (first.Entry.JournalEntryId, 100m));
        // A receipt reversed after its cash was moved leaves too much moved. That takes cash from the next one.
        Open(first, second, Move(-100m, day: 6, first), Move(-100m, day: 7, corrects: first)).Should().BeEmpty();
    }

    [Fact]
    public void Open_IgnoresOtherLoansAndJournalsTheLoanBookDidNotPost()
    {
        var receipt = Activity(100m, day: 2);
        var other = Activity(50m, day: 1, loan: Guid.NewGuid().ToString("D"));
        Open(receipt, other, Move(-30m, day: 3, loan: "bank")).Should().Equal((other.Entry.JournalEntryId, 50m), (receipt.Entry.JournalEntryId, 100m));
        Open(Move(100m, day: 1)).Should().BeEmpty();
        Open(Activity(100m, day: 1, activity: "loan.daily-accrual-posted")).Should().BeEmpty();
    }

    private static (Guid, decimal)[] Open(params LedgerJournalEntryRecord[] posted) =>
        LoanCashSettlements.FindOpen(posted).Select(cash => (cash.JournalEntryId, cash.OpenAmount)).ToArray();

    private static LedgerJournalEntryRecord Activity(decimal amount, int day, string? loan = null, string? activity = null) =>
        Post(amount, day, loan ?? Loan, new(ActivityType: activity ?? (amount > 0m ? "loan.principal-payment-applied" : "loan.drawdown-booked"),
            EffectiveDate: new(2026, 5, day), Tags: new Dictionary<string, string> { ["loanId"] = loan ?? Loan }));

    private static LedgerJournalEntryRecord Move(decimal amount, int day, LedgerJournalEntryRecord? of = null, LedgerJournalEntryRecord? corrects = null,
        string? loan = null) => Post(amount, day, loan ?? Loan, new(EffectiveDate: new(2026, 5, day), Tags: of is null ? null
            : new Dictionary<string, string> { [LoanCashSettlements.LoanJournalTag] = of.Entry.JournalEntryId.ToString("D") }))
        with { SourceJournalEntryId = corrects?.Entry.JournalEntryId };

    private static LedgerJournalEntryRecord Post(decimal amount, int day, string loan, JournalEntryMetadata metadata)
    {
        var id = Guid.NewGuid();
        var at = new DateTimeOffset(2026, 5, day, 0, 0, 0, TimeSpan.Zero);
        return new(new JournalEntry(id, at, "Loan",
        [
            new LedgerEntry(Guid.NewGuid(), id, at, new LedgerAccount("Cash", LedgerAccountType.Asset, FinancialAccountId: loan), Math.Max(amount, 0m), Math.Max(-amount, 0m), "Loan"),
            new LedgerEntry(Guid.NewGuid(), id, at, new LedgerAccount("Other", LedgerAccountType.Asset), Math.Max(-amount, 0m), Math.Max(amount, 0m), "Loan")
        ], metadata), Guid.NewGuid(), Guid.NewGuid(), null, null, day, at);
    }
}
