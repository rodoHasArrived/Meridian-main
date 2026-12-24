using FluentAssertions;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.Tests.Storage;

public sealed class PayableSettlementsTests
{
    private static readonly LedgerAccount Expenses = LedgerAccounts.AccruedExpensesPayableFor("fund");
    private static readonly LedgerAccount Fees = LedgerAccounts.ManagementFeePayableFor("fund");
    private long _sequence;

    [Fact]
    public void Open_FollowsPaymentsAndEveryCorrection()
    {
        var accrual = Post(Expenses, 100m, day: 1);
        var payment = Post(Expenses, -40m, day: 5, accrual: accrual);
        Open(accrual, payment).Should().Equal((accrual.Entry.JournalEntryId, 60m));

        var reversed = Post(Expenses, 40m, day: 6, source: payment);
        Open(accrual, payment, reversed).Should().Equal((accrual.Entry.JournalEntryId, 100m));
        var rebooked = Post(Expenses, -70m, day: 6, source: payment);
        Open(accrual, payment, reversed, rebooked).Should().Equal((accrual.Entry.JournalEntryId, 30m));

        var cancelled = Post(Expenses, -100m, day: 7, source: accrual);
        Open(accrual, cancelled).Should().BeEmpty();
        // A cancelled accrual that was already paid leaves an overpayment. It must not be offered again.
        Open(accrual, payment, cancelled).Should().BeEmpty();
    }

    [Fact]
    public void Open_WithPaymentsThatNameNoAccrual_ReducesTheOldestAndNeverExceedsTheBalance()
    {
        var older = Post(Expenses, 100m, day: 1);
        var newer = Post(Expenses, 50m, day: 2);
        var unlinked = Post(Expenses, -120m, day: 3);

        Open(newer, unlinked, older).Should().Equal((newer.Entry.JournalEntryId, 30m));
        Open(older, newer, Post(Expenses, -150m, day: 3)).Should().BeEmpty();
    }

    [Fact]
    public void Open_KeepsAccountsApartAndIgnoresOtherLiabilities()
    {
        var expense = Post(Expenses, 100m, day: 1);
        var fee = Post(Fees, 20m, day: 1);
        Open(expense, fee, Post(LedgerAccounts.ManagementFeePayableFor("other"), -500m, day: 2),
                Post(LedgerAccounts.RedemptionPayableFor("investor"), 900m, day: 1))
            .Should().BeEquivalentTo([(expense.Entry.JournalEntryId, 100m), (fee.Entry.JournalEntryId, 20m)]);
        // A payment linked to the wrong account does not reduce this one, and is not a payable itself.
        Open(expense, fee, Post(Fees, -20m, day: 2, accrual: expense)).Should().Equal((expense.Entry.JournalEntryId, 100m));
    }

    private static (Guid, decimal)[] Open(params LedgerJournalEntryRecord[] posted) =>
        PayableSettlements.FindOpen(posted).Select(payable => (payable.JournalEntryId, payable.OpenAmount)).ToArray();

    private LedgerJournalEntryRecord Post(LedgerAccount account, decimal credit, int day, LedgerJournalEntryRecord? accrual = null,
        LedgerJournalEntryRecord? source = null)
    {
        var (id, at) = (Guid.NewGuid(), new DateTimeOffset(2026, 5, day, 0, 0, 0, TimeSpan.Zero));
        var other = new LedgerAccount("Other", LedgerAccountType.Expense);
        var entry = new JournalEntry(id, at, "Entry",
        [
            new(Guid.NewGuid(), id, at, other, Math.Max(credit, 0m), Math.Max(-credit, 0m), "Entry"),
            new(Guid.NewGuid(), id, at, account, Math.Max(-credit, 0m), Math.Max(credit, 0m), "Entry")
        ], new JournalEntryMetadata(Tags: accrual is null ? null
            : new Dictionary<string, string> { [PayableSettlements.AccrualTag] = accrual.Entry.JournalEntryId.ToString("D") }));
        return new(entry, Guid.NewGuid(), Guid.NewGuid(), null, null, ++_sequence, at, SourceJournalEntryId: source?.Entry.JournalEntryId);
    }
}
