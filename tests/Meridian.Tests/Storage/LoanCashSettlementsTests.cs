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

    [Fact]
    public void HandEntries_AreRecognisedByAmountDirectionAndDateUntilReversed()
    {
        var receipt = Activity(100m, day: 2);
        var move = Unnamed(-100m, day: 5);
        Guid? Same(decimal signed, int day, params LedgerJournalEntryRecord[] posted) =>
            LoanCashSettlements.FindPossibleMove([receipt, .. posted], signed, new(2026, 5, day))?.Entry.JournalEntryId;
        Guid? Unknown(params LedgerJournalEntryRecord[] posted) => LoanCashSettlements.FindUnnamedMove([receipt, .. posted],
            LoanCashSettlements.FindOpen([receipt]).Single(), new(2026, 5, 6))?.Entry.JournalEntryId;

        Same(100m, 30, move).Should().Be(move.Entry.JournalEntryId);
        Same(100m, 31, move).Should().BeNull();
        Same(99m, 6, move).Should().BeNull();
        Same(-100m, 6, move).Should().BeNull("it moved the other way");
        Same(100m, 6, move, Unnamed(100m, day: 6) with { SourceJournalEntryId = move.Entry.JournalEntryId }).Should().BeNull("it was reversed");
        Same(100m, 6, Move(-100m, day: 5, receipt)).Should().BeNull("it names its activity");
        Same(100m, 6).Should().BeNull("the activity is not a second movement");

        Unknown(Unnamed(-1m, day: 2)).Should().NotBeNull("any amount leaves the rest unknown");
        Unknown(Unnamed(-1m, day: 1)).Should().BeNull("it is older than the activity");
        Unknown(Unnamed(1m, day: 5)).Should().BeNull();
        Unknown(Move(-1m, day: 5)).Should().BeNull("it names the loan, so its cash is counted");
    }

    private static LedgerJournalEntryRecord Unnamed(decimal amount, int day)
    {
        var (id, at) = (Guid.NewGuid(), new DateTimeOffset(2026, 5, day, 0, 0, 0, TimeSpan.Zero));
        LedgerEntry Line(string? account, decimal debit) => new(Guid.NewGuid(), id, at,
            new LedgerAccount("Cash", LedgerAccountType.Asset, FinancialAccountId: account), Math.Max(debit, 0m), Math.Max(-debit, 0m), "Sweep");
        return new(new JournalEntry(id, at, "Sweep", [Line(null, amount), Line("bank", -amount)], new(EffectiveDate: new(2026, 5, day))),
            Guid.NewGuid(), Guid.NewGuid(), null, null, day, at);
    }

    private static (Guid, decimal)[] Open(params LedgerJournalEntryRecord[] posted) =>
        LoanCashSettlements.FindOpen(posted).Select(cash => (cash.JournalEntryId, cash.OpenAmount)).ToArray();

    private static LedgerJournalEntryRecord Activity(decimal amount, int day, string? loan = null, string? activity = null) =>
        Post(amount, day, loan ?? Loan, new(ActivityType: activity ?? (amount > 0m ? "loan.principal-payment-applied" : "loan.drawdown-booked"),
            EffectiveDate: new(2026, 5, day), Tags: new Dictionary<string, string> { ["loanId"] = loan ?? Loan }));

    private static LedgerJournalEntryRecord Move(decimal amount, int day, LedgerJournalEntryRecord? of = null, LedgerJournalEntryRecord? corrects = null,
        string? loan = null) => Post(amount, day, loan ?? Loan, new(EffectiveDate: new(2026, 5, day), Tags: of is null ? null
            : new Dictionary<string, string> { [LoanCashSettlements.LoanJournalTag] = of.Entry.JournalEntryId.ToString("D") }))
        with
        { SourceJournalEntryId = corrects?.Entry.JournalEntryId };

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
