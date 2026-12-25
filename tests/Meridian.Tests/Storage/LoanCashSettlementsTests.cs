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
            LoanCashSettlements.FindOpen([receipt]).Single())?.Entry.JournalEntryId;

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
        Unknown(Unnamed(-1m, day: 31)).Should().NotBeNull("it may have used the cash however late it was entered");

        // Corrected onto the loan's cash later, an entry counts from either date.
        var elsewhere = Unnamed(-100m, day: 1, from: "Suspense");
        var rebooked = Rebook(elsewhere, Unnamed(-100m, day: 28));
        Same(100m, 30, elsewhere).Should().BeNull("it is not on an account that the loan uses");
        Same(100m, 30, elsewhere, rebooked).Should().Be(elsewhere.Entry.JournalEntryId);
        Unknown(elsewhere, rebooked).Should().Be(elsewhere.Entry.JournalEntryId);
        // A named move that is rebooked without its loan looks unplaced, so its activity cannot be offered.
        var named = Move(-100m, day: 5, receipt);
        Unknown(named).Should().BeNull();
        Unknown(named, Rebook(named, Unnamed(-100m, day: 6))).Should().Be(named.Entry.JournalEntryId);
    }

    [Fact]
    public async Task Read_IncludesTheOriginalsOfCorrectionsOnOtherAccounts()
    {
        var receipt = Activity(100m, day: 2) with { RuleId = "loan.principal-payment-applied" };
        var elsewhere = Unnamed(-100m, day: 1, from: "Suspense", to: "Clearing");
        var rebooked = Rebook(elsewhere, Unnamed(-100m, day: 4));
        LedgerJournalEntryRecord[] ledger = [receipt, elsewhere, rebooked];

        var read = await LoanCashSettlements.ReadAsync(query => Task.FromResult<IReadOnlyList<LedgerJournalEntryRecord>>(ledger.Where(record =>
            (query.RuleIds is null || query.RuleIds.Contains(record.RuleId)) &&
            (query.JournalEntryId is null || query.JournalEntryId == record.Entry.JournalEntryId) &&
            (query.AccountName is null || record.Entry.Lines.Any(line => line.Account.Name == query.AccountName &&
                (query.FinancialAccountIds is null || query.FinancialAccountIds.Contains(line.Account.FinancialAccountId))))).ToArray()), Guid.NewGuid(), new(2026, 5, 6));

        read.Should().BeEquivalentTo(ledger);
        LoanCashSettlements.FindPossibleMove(read, 100m, new(2026, 5, 6))!.Entry.JournalEntryId.Should().Be(elsewhere.Entry.JournalEntryId);
    }

    // The workbench posts a rebook as one journal: the full inverse of the original, then the replacement.
    private static LedgerJournalEntryRecord Rebook(LedgerJournalEntryRecord original, LedgerJournalEntryRecord replacement)
    {
        var entry = replacement.Entry;
        var inverse = original.Entry.Lines.Select(line => new LedgerEntry(Guid.NewGuid(), entry.JournalEntryId, entry.Timestamp, line.Account,
            line.Credit, line.Debit, entry.Description));
        return replacement with
        {
            Entry = new JournalEntry(entry.JournalEntryId, entry.Timestamp, entry.Description, [.. inverse, .. entry.Lines], entry.Metadata),
            SourceJournalEntryId = original.Entry.JournalEntryId
        };
    }

    private static LedgerJournalEntryRecord Unnamed(decimal amount, int day, string from = "Cash", string to = "Cash")
    {
        var (id, at) = (Guid.NewGuid(), new DateTimeOffset(2026, 5, day, 0, 0, 0, TimeSpan.Zero));
        LedgerEntry Line(string name, string? account, decimal debit) => new(Guid.NewGuid(), id, at,
            new LedgerAccount(name, LedgerAccountType.Asset, FinancialAccountId: account), Math.Max(debit, 0m), Math.Max(-debit, 0m), "Sweep");
        return new(new JournalEntry(id, at, "Sweep", [Line(from, null, amount), Line(to, "bank", -amount)], new(EffectiveDate: new(2026, 5, day))),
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
