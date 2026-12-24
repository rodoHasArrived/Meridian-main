using FluentAssertions;
using Meridian.FinancialOperations.AccountingClose;
using Xunit;

namespace Meridian.Tests.FinancialOperations.AccountingClose;

/// <summary>Auto-reversing accruals and the accrual-to-actual true-up. Amounts are written by hand.</summary>
public sealed class AccrualLifecycleTests
{
    private static readonly AccrualAccountingPeriod[] Periods =
    [
        new("2026-03", new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 31), IsLocked: true),
        new("2026-04", new DateOnly(2026, 4, 1), new DateOnly(2026, 4, 30), IsLocked: false),
        new("2026-05", new DateOnly(2026, 5, 1), new DateOnly(2026, 5, 31), IsLocked: false)
    ];

    private static PostedAccrual Accrual(string id = "A-1", decimal amount = 1000m, bool reverse = true, string? obligation = null, string? counterparty = "Example Auditor") =>
        new(id, new DateOnly(2026, 3, 31), "USD",
            [new AccrualJournalLine("6100", amount, 0m), new AccrualJournalLine("2100", 0m, amount)],
            "6100", "2100", reverse, obligation, counterparty);

    [Fact]
    public void ReversingAccrual_IsReversedOnTheFirstDayOfTheNextOpenPeriod()
    {
        var plan = AccrualReversalPlanner.Plan([Accrual()], Periods, new HashSet<string>()).Single();

        plan.Outcome.Should().Be(AccrualReversalOutcome.Planned);
        var draft = plan.Draft!;
        draft.AccountingDate.Should().Be(new DateOnly(2026, 4, 1));
        draft.PeriodId.Should().Be("2026-04");
        draft.IdempotencyKey.Should().Be("accrual-reversal:A-1");
        draft.Lines.Should().BeEquivalentTo(new[]
        {
            new AccrualJournalLine("6100", 0m, 1000m),
            new AccrualJournalLine("2100", 1000m, 0m)
        }, options => options.WithStrictOrdering());
    }

    [Fact]
    public void LockedNextPeriod_IsSkipped()
    {
        var periods = Periods.Select(p => p.PeriodId == "2026-04" ? p with { IsLocked = true } : p).ToArray();

        var plan = AccrualReversalPlanner.Plan([Accrual()], periods, new HashSet<string>()).Single();

        plan.Draft!.AccountingDate.Should().Be(new DateOnly(2026, 5, 1));
        plan.Reason.Should().Contain("skipped");
    }

    [Fact]
    public void Rerun_DoesNotReverseTwice()
    {
        var plan = AccrualReversalPlanner.Plan([Accrual()], Periods, new HashSet<string> { "accrual-reversal:A-1" }).Single();

        plan.Outcome.Should().Be(AccrualReversalOutcome.AlreadyReversed);
        plan.Draft.Should().BeNull();
    }

    [Fact]
    public void NoOpenPeriodAfterTheAccrual_Blocks()
    {
        var plan = AccrualReversalPlanner.Plan([Accrual()], [Periods[0]], new HashSet<string>()).Single();

        plan.Outcome.Should().Be(AccrualReversalOutcome.Blocked);
    }

    [Fact]
    public void SettlingAccrual_IsNotReversed()
    {
        AccrualReversalPlanner.Plan([Accrual(reverse: false)], Periods, new HashSet<string>()).Single()
            .Outcome.Should().Be(AccrualReversalOutcome.NotReversing);
    }

    [Fact]
    public void SettlingAccrual_ClearsTheLiabilityAndTruesUpTheDifference()
    {
        // Accrued 1,000; paid 1,080: Dr 2100 1,000, Dr 6100 80, Cr 1000 1,080.
        var payment = new AccrualSettlementPayment("P-1", new DateOnly(2026, 4, 12), 1080m, "USD", "1000", Counterparty: "Example Auditor");

        var proposal = AccrualTrueUpPlanner.Propose([Accrual(reverse: false)], [payment]).Single();

        proposal.Outcome.Should().Be(AccrualTrueUpOutcome.Proposed);
        var draft = proposal.Draft!;
        draft.Variance.Should().Be(80m);
        draft.RequiresReview.Should().BeTrue("80 is above 5% of 1,000");
        draft.Lines.Should().BeEquivalentTo(new[]
        {
            new AccrualJournalLine("2100", 1000m, 0m),
            new AccrualJournalLine("6100", 80m, 0m),
            new AccrualJournalLine("1000", 0m, 1080m)
        }, options => options.WithStrictOrdering());
        draft.Lines.Sum(l => l.Debit).Should().Be(draft.Lines.Sum(l => l.Credit));
    }

    [Fact]
    public void OverAccrual_CreditsExpense()
    {
        var payment = new AccrualSettlementPayment("P-1", new DateOnly(2026, 4, 12), 970m, "USD", "1000", Counterparty: "Example Auditor");

        var draft = AccrualTrueUpPlanner.Propose([Accrual(reverse: false)], [payment]).Single().Draft!;

        draft.Variance.Should().Be(-30m);
        draft.RequiresReview.Should().BeFalse("30 is within 5% of 1,000");
        draft.Lines.Should().Contain(new AccrualJournalLine("6100", 0m, 30m));
    }

    [Fact]
    public void ReversedAccrual_BooksTheFullActualAndReportsTheVariance()
    {
        var payment = new AccrualSettlementPayment("P-1", new DateOnly(2026, 4, 12), 1080m, "USD", "1000", Counterparty: "Example Auditor");

        var draft = AccrualTrueUpPlanner.Propose([Accrual(reverse: true)], [payment]).Single().Draft!;

        draft.Lines.Should().BeEquivalentTo(new[]
        {
            new AccrualJournalLine("6100", 1080m, 0m),
            new AccrualJournalLine("1000", 0m, 1080m)
        }, options => options.WithStrictOrdering());
        draft.Variance.Should().Be(80m);
    }

    [Fact]
    public void ObligationKey_MatchesRegardlessOfAmountTolerance()
    {
        var payment = new AccrualSettlementPayment("P-1", new DateOnly(2026, 4, 12), 1500m, "USD", "1000", ObligationKey: "INV-77");

        var proposal = AccrualTrueUpPlanner.Propose([Accrual(obligation: "INV-77", counterparty: null, reverse: false)], [payment]).Single();

        proposal.Outcome.Should().Be(AccrualTrueUpOutcome.Proposed);
        proposal.Draft!.RequiresReview.Should().BeTrue();
    }

    [Fact]
    public void PaymentOutsideToleranceOrBeforeTheAccrualOrInAnotherCurrency_DoesNotMatch()
    {
        AccrualSettlementPayment Pay(decimal amount, DateOnly date, string currency) =>
            new("P", date, amount, currency, "1000", Counterparty: "Example Auditor");

        var payments = new[]
        {
            Pay(1200m, new DateOnly(2026, 4, 12), "USD"),
            Pay(1000m, new DateOnly(2026, 3, 20), "USD"),
            Pay(1000m, new DateOnly(2026, 4, 12), "EUR")
        };

        AccrualTrueUpPlanner.Propose([Accrual()], payments).Single().Outcome.Should().Be(AccrualTrueUpOutcome.Unmatched);
    }

    [Fact]
    public void PaymentThatCouldSettleTwoAccruals_IsAmbiguous()
    {
        var payment = new AccrualSettlementPayment("P-1", new DateOnly(2026, 4, 12), 1000m, "USD", "1000", Counterparty: "Example Auditor");

        var proposals = AccrualTrueUpPlanner.Propose([Accrual("A-1"), Accrual("A-2")], [payment]);

        proposals.Should().OnlyContain(p => p.Outcome == AccrualTrueUpOutcome.Ambiguous && p.Draft == null);
    }
}
