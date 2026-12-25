using FluentAssertions;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.Tests.Storage;

public sealed class PayableSettlementsTests
{
    private static readonly LedgerAccount Expenses = LedgerAccounts.AccruedExpensesPayableFor("fund");
    private static readonly LedgerAccount Fees = LedgerAccounts.ManagementFeePayableFor("fund");
    private static readonly string EntityA = Guid.NewGuid().ToString("D");
    private static readonly string EntityB = Guid.NewGuid().ToString("D");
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

    [Fact]
    public void Open_WithEntriesThatLeaveTheFundOffTheAccount_CountsThemAgainstTheSamePayable()
    {
        var shared = new LedgerAccount(Expenses.Name, LedgerAccountType.Liability);
        var automated = Post(Expenses, 100m, day: 1);
        // The payable that a person debits by hand has no ID, whichever way round the two were entered.
        Open(automated, Post(shared, -100m, day: 3)).Should().BeEmpty();
        var manual = Post(shared, 50m, day: 2);
        Open(manual, Post(Expenses, -20m, day: 3)).Should().Equal((manual.Entry.JournalEntryId, 30m));
        // An account's own accruals come first, then the oldest of the others.
        Open(automated, manual, Post(shared, -60m, day: 3)).Should().Equal((automated.Entry.JournalEntryId, 90m));
        var other = Post(LedgerAccounts.AccruedExpensesPayableFor("other"), 30m, day: 1);
        Open(other, Post(Expenses, -30m, day: 3)).Should().Equal((other.Entry.JournalEntryId, 30m));
    }

    [Fact]
    public void Open_AfterAnAccrualIsRebooked_KeepsItsIdentityAndUsesTheCorrectedDescription()
    {
        var accrual = Post(Expenses, 100m, day: 1);
        var reversed = Post(Expenses, -100m, day: 2, source: accrual);
        var rebooked = Post(Expenses, 90m, day: 2, source: accrual, description: "Corrected");

        var open = PayableSettlements.FindOpen([accrual, reversed, rebooked]).Should().ContainSingle().Subject;

        (open.JournalEntryId, open.OpenAmount, open.Description, open.AccruedOn)
            .Should().Be((accrual.Entry.JournalEntryId, 90m, "Corrected", new DateOnly(2026, 5, 1)));
    }

    [Fact]
    public void PossiblePayment_IsAStandingCashPaymentOfTheSameAmountNearTheBookingDate()
    {
        var paid = Post(Expenses, -40m, day: 2, other: LedgerAccountType.Asset);
        Guid? Find(decimal amount, int day, params LedgerJournalEntryRecord[] posted) =>
            PayableSettlements.FindPossiblePayment(posted, amount, new DateOnly(2026, 5, day), EntityA)?.Entry.JournalEntryId;

        Find(40m, 13, paid).Should().Be(paid.Entry.JournalEntryId);
        Find(40m, 28, paid).Should().BeNull("last month's equal fee is another payment");
        Find(41m, 13, paid).Should().BeNull();
        Find(40m, 13, paid, Post(Expenses, 40m, day: 3, source: paid)).Should().BeNull("it was reversed");
        Find(40m, 13, Post(Expenses, -40m, day: 2)).Should().BeNull("a write-off moves no cash");
        var accrual = Post(Expenses, 40m, day: 1);
        Find(40m, 13, accrual, Post(Expenses, -40m, day: 2, accrual: accrual, other: LedgerAccountType.Asset)).Should().BeNull("it names its accrual");
        Find(40m, 13, Post(Expenses, -40m, day: 2, other: LedgerAccountType.Asset, entity: EntityB)).Should().BeNull("another entity paid it");
        Find(40m, 13, Post(Expenses, -40m, day: 2, other: LedgerAccountType.Asset, entity: EntityA.ToUpperInvariant())).Should().NotBeNull();
        Find(40m, 13, Post(Expenses, -40m, day: 2, other: LedgerAccountType.Asset, entity: "Alpha Fund LP")).Should().NotBeNull("a name does not prove another entity");
        // Rebooked to its real date, the first or the corrected date may be when the cash moved.
        var misdated = Post(Expenses, -40m, day: 1, other: LedgerAccountType.Asset);
        Find(40m, 28, misdated).Should().BeNull();
        Find(40m, 28, misdated, Rebook(misdated, Expenses, -40m, day: 20)).Should().Be(misdated.Entry.JournalEntryId);
        // Rebooked onto another payable, it is still the same cash. A payment prepared from a bank line is other cash.
        Find(40m, 13, paid, Rebook(paid, Fees, -40m, day: 3)).Should().Be(paid.Entry.JournalEntryId);
        var linked = Post(Expenses, -40m, day: 2, accrual: accrual, other: LedgerAccountType.Asset);
        Find(40m, 13, accrual, linked, Rebook(linked, Fees, -40m, day: 3)).Should().BeNull();
    }

    [Fact]
    public void Open_AfterAnAccrualIsRebookedInOneJournal_UsesTheCorrectedEntityAndDescription()
    {
        var accrual = Post(Expenses, 100m, day: 1, entity: EntityA);
        var entityOnly = Rebook(accrual, Expenses, 100m, day: 2, entity: EntityB, description: "Right entity");
        var again = Rebook(entityOnly, Expenses, 90m, day: 3, entity: EntityA, description: "Right amount", replaced: accrual);

        Current(accrual, entityOnly).Should().Be((accrual.Entry.JournalEntryId, 100m, "Right entity", EntityB));
        Current(accrual, entityOnly, again).Should().Be((accrual.Entry.JournalEntryId, 90m, "Right amount", EntityA));
        // A hand payment counts against the entity it was corrected to.
        var other = Post(Expenses, 100m, day: 4, entity: EntityA);
        Open(accrual, entityOnly, other, Post(Expenses, -30m, day: 5, entity: EntityA)).Should()
            .Equal((accrual.Entry.JournalEntryId, 100m), (other.Entry.JournalEntryId, 70m));

        static (Guid, decimal, string, string?) Current(params LedgerJournalEntryRecord[] posted)
        {
            var open = PayableSettlements.FindOpen(posted).Should().ContainSingle().Subject;
            return (open.JournalEntryId, open.OpenAmount, open.Description, open.Dimensions?.EntityId);
        }
    }

    [Fact]
    public void PossiblePayment_IncludesOneWhoseCashAlsoCoversAFeeOrASecondPayable()
    {
        var (id, at) = (Guid.NewGuid(), new DateTimeOffset(2026, 5, 2, 0, 0, 0, TimeSpan.Zero));
        LedgerEntry Line(LedgerAccount account, decimal debit, decimal credit) => new(Guid.NewGuid(), id, at, account, debit, credit, "Check");
        var posted = new LedgerJournalEntryRecord(new JournalEntry(id, at, "Check", [Line(Expenses, 40m, 0m), Line(Fees, 25m, 0m),
            Line(new("Bank fees", LedgerAccountType.Expense), 5m, 0m), Line(new("Cash", LedgerAccountType.Asset), 0m, 70m)], new()),
            Guid.NewGuid(), Guid.NewGuid(), null, null, 1, at);

        foreach (var amount in new[] { 70m, 40m, 25m })
            PayableSettlements.FindPossiblePayment([posted], amount, new(2026, 5, 13), null).Should().NotBeNull();
        PayableSettlements.FindPossiblePayment([posted], 65m, new(2026, 5, 13), null).Should().BeNull();
    }

    [Fact]
    public void Open_WithEntriesThatNameALegalEntity_SettlesThatEntityFirstAndNeverAnother()
    {
        var shared = new LedgerAccount(Expenses.Name, LedgerAccountType.Liability);
        var (first, second) = (Post(Expenses, 100m, day: 1, entity: EntityA), Post(Expenses, 100m, day: 2, entity: EntityB));

        Open(first, second, Post(shared, -30m, day: 3, entity: EntityB)).Should()
            .Equal((first.Entry.JournalEntryId, 100m), (second.Entry.JournalEntryId, 70m));
        Open(first, second, Post(Expenses, -130m, day: 3, entity: EntityB)).Should().Equal((first.Entry.JournalEntryId, 100m));
        Open(first, second, Post(shared, -130m, day: 3)).Should().Equal((second.Entry.JournalEntryId, 70m));
        var unnamed = Post(Expenses, 50m, day: 1);
        Open(unnamed, second, Post(shared, -120m, day: 3, entity: EntityB)).Should().Equal((unnamed.Entry.JournalEntryId, 30m));
    }

    private static (Guid, decimal)[] Open(params LedgerJournalEntryRecord[] posted) =>
        PayableSettlements.FindOpen(posted).Select(payable => (payable.JournalEntryId, payable.OpenAmount)).ToArray();

    // The workbench posts a rebook as one journal: the full inverse of the original, then the replacement.
    // Rebooking a rebook also keeps the inverse of the journal that the first one replaced.
    private LedgerJournalEntryRecord Rebook(LedgerJournalEntryRecord original, LedgerAccount account, decimal credit, int day,
        string? entity = null, string description = "Entry", LedgerJournalEntryRecord? replaced = null)
    {
        var replacement = Post(account, credit, day, source: original, description: description, entity: entity,
            other: original.Entry.Lines[0].Account.AccountType);
        var entry = replacement.Entry;
        var inverse = original.Entry.Lines.Concat(replaced?.Entry.Lines ?? []).Select(line => new LedgerEntry(Guid.NewGuid(), entry.JournalEntryId, entry.Timestamp, line.Account,
            line.Credit, line.Debit, entry.Description, line.Dimensions));
        return replacement with
        { Entry = new JournalEntry(entry.JournalEntryId, entry.Timestamp, entry.Description, [.. inverse, .. entry.Lines], entry.Metadata) };
    }

    private LedgerJournalEntryRecord Post(LedgerAccount account, decimal credit, int day, LedgerJournalEntryRecord? accrual = null,
        LedgerJournalEntryRecord? source = null, string description = "Entry", LedgerAccountType other = LedgerAccountType.Expense,
        string? entity = null)
    {
        var (id, at) = (Guid.NewGuid(), new DateTimeOffset(2026, 5, day, 0, 0, 0, TimeSpan.Zero));
        var offset = new LedgerAccount("Other", other);
        var entry = new JournalEntry(id, at, description,
        [
            new(Guid.NewGuid(), id, at, offset, Math.Max(credit, 0m), Math.Max(-credit, 0m), description),
            new(Guid.NewGuid(), id, at, account, Math.Max(-credit, 0m), Math.Max(credit, 0m), description,
                entity is null ? null : new LedgerLineDimensionSet(EntityId: entity))
        ], new JournalEntryMetadata(Tags: accrual is null ? null
            : new Dictionary<string, string> { [PayableSettlements.AccrualTag] = accrual.Entry.JournalEntryId.ToString("D") }));
        return new(entry, Guid.NewGuid(), Guid.NewGuid(), null, null, ++_sequence, at, SourceJournalEntryId: source?.Entry.JournalEntryId);
    }
}
