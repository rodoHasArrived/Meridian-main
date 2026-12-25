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


    private static AccrualTrueUpContext Context(
        IReadOnlyDictionary<string, DateOnly>? reversals = null,
        IReadOnlyDictionary<string, decimal>? settled = null,
        AccrualAccountingPeriod[]? periods = null) =>
        new(periods ?? Periods, reversals ?? new Dictionary<string, DateOnly>(), settled ?? new Dictionary<string, decimal>());

    private static AccrualSettlementPayment Pay(decimal amount, DateOnly? date = null, string? obligation = null, string? counterparty = "Example Auditor", string currency = "USD", string line = "P-1") =>
        new(line, date ?? new DateOnly(2026, 4, 12), amount, currency, "1000", obligation, counterparty);

    [Fact]
    public void FinalPaymentAboveTheAccrual_TruesUpTheShortfallWithoutACashLine()
    {
        // Accrued 1,000; final payment 1,080 already cleared 1,080 of liability: move 80 from liability to expense.
        var proposal = AccrualTrueUpPlanner.Propose([Accrual(reverse: false)], [Pay(1080m)], Context()).Single();

        proposal.Outcome.Should().Be(AccrualTrueUpOutcome.Proposed);
        var draft = proposal.Draft!;
        draft.Variance.Should().Be(80m);
        draft.RequiresReview.Should().BeTrue("80 is above 5% of 1,000");
        draft.Lines.Should().BeEquivalentTo(new[]
        {
            new AccrualJournalLine("6100", 80m, 0m),
            new AccrualJournalLine("2100", 0m, 80m)
        }, options => options.WithStrictOrdering());
        draft.Lines.Should().NotContain(line => line.AccountCode == "1000", "the bank payment workflow books cash");
    }

    [Fact]
    public void FinalPaymentBelowTheAccrual_ReleasesTheRemainingLiability()
    {
        // Accrued 1,000; final payment 970 leaves 30 on the liability: Dr 2100 30, Cr 6100 30.
        var draft = AccrualTrueUpPlanner.Propose([Accrual(reverse: false)], [Pay(970m)], Context()).Single().Draft!;

        draft.Variance.Should().Be(-30m);
        draft.RequiresReview.Should().BeFalse("30 is within 5% of 1,000");
        draft.Lines.Should().BeEquivalentTo(new[]
        {
            new AccrualJournalLine("2100", 30m, 0m),
            new AccrualJournalLine("6100", 0m, 30m)
        }, options => options.WithStrictOrdering());
    }

    [Fact]
    public void ExactFinalPayment_IsSettledWithNoDraft()
    {
        var proposal = AccrualTrueUpPlanner.Propose([Accrual(reverse: false)], [Pay(1000m)], Context()).Single();

        proposal.Outcome.Should().Be(AccrualTrueUpOutcome.Settled);
        proposal.Draft.Should().BeNull();
    }

    [Fact]
    public void PartPayment_LeavesTheRestOpen_EvenWhenMatchedByObligation()
    {
        // Paying 100 of 1,000 by obligation key must not clear the accrual or credit 900 to expense.
        var proposal = AccrualTrueUpPlanner.Propose([Accrual(reverse: false, obligation: "INV-77", counterparty: null)],
            [Pay(100m, obligation: "INV-77", counterparty: null)], Context()).Single();

        proposal.Outcome.Should().Be(AccrualTrueUpOutcome.PartiallySettled);
        proposal.Draft.Should().BeNull();
        proposal.Reason.Should().Contain("900 stays open");
    }

    [Fact]
    public void PriorPostedPayments_ReduceTheOpenBalance()
    {
        // 600 already paid; a final 400 clears the remaining 400 exactly.
        var settled = new Dictionary<string, decimal> { ["A-1"] = 600m };

        AccrualTrueUpPlanner.Propose([Accrual(reverse: false)], [Pay(400m)], Context(settled: settled)).Single()
            .Outcome.Should().Be(AccrualTrueUpOutcome.Settled);
    }

    [Fact]
    public void AlreadySettledAccrual_IsBlocked()
    {
        var settled = new Dictionary<string, decimal> { ["A-1"] = 1000m };

        AccrualTrueUpPlanner.Propose([Accrual(reverse: false)], [Pay(1000m)], Context(settled: settled)).Single()
            .Outcome.Should().Be(AccrualTrueUpOutcome.Blocked);
    }

    [Fact]
    public void OverpaymentBeyondTolerance_IsBlocked()
    {
        var proposal = AccrualTrueUpPlanner.Propose([Accrual(reverse: false)], [Pay(1500m)], Context()).Single();

        proposal.Outcome.Should().Be(AccrualTrueUpOutcome.Blocked);
        proposal.RequiresReview.Should().BeTrue();
    }

    [Fact]
    public void PaymentInALockedPeriod_IsBlocked()
    {
        var proposal = AccrualTrueUpPlanner.Propose([Accrual(reverse: false)], [Pay(1000m, new DateOnly(2026, 3, 31))], Context()).Single();

        proposal.Outcome.Should().Be(AccrualTrueUpOutcome.Blocked);
        proposal.Reason.Should().Contain("locked");
    }

    [Fact]
    public void ReversingAccrualPaidBeforeItsReversalPosts_IsBlocked_NotCountedTwice()
    {
        // The accrual is marked to reverse, but no reversal has posted yet.
        var noReversal = AccrualTrueUpPlanner.Propose([Accrual(reverse: true)], [Pay(1000m)], Context()).Single();
        noReversal.Outcome.Should().Be(AccrualTrueUpOutcome.Blocked);
        noReversal.Reason.Should().Contain("no posted reversal");

        // Reversal posted 1 May, payment 12 April: booking the payment to expense would double March-April expense.
        var reversals = new Dictionary<string, DateOnly> { ["A-1"] = new DateOnly(2026, 5, 1) };
        var early = AccrualTrueUpPlanner.Propose([Accrual(reverse: true)], [Pay(1000m)], Context(reversals)).Single();
        early.Outcome.Should().Be(AccrualTrueUpOutcome.Blocked);
        early.Reason.Should().Contain("predates the reversal");
    }

    [Fact]
    public void ReversedAccrualPaidAfterItsReversal_ReportsTheVarianceOnly()
    {
        var reversals = new Dictionary<string, DateOnly> { ["A-1"] = new DateOnly(2026, 4, 1) };

        var proposal = AccrualTrueUpPlanner.Propose([Accrual(reverse: true)], [Pay(1080m)], Context(reversals)).Single();

        proposal.Outcome.Should().Be(AccrualTrueUpOutcome.VarianceReported);
        proposal.Draft.Should().BeNull();
        proposal.Variance.Should().Be(80m);
        proposal.RequiresReview.Should().BeTrue();
    }

    [Fact]
    public void PaymentBeforeTheAccrualOrInAnotherCurrencyOrFromAnotherCounterparty_DoesNotMatch()
    {
        var payments = new[]
        {
            Pay(1000m, new DateOnly(2026, 3, 20), line: "P-early"),
            Pay(1000m, currency: "EUR", line: "P-eur"),
            Pay(1000m, counterparty: "Someone Else", line: "P-other")
        };

        AccrualTrueUpPlanner.Propose([Accrual(reverse: false)], payments, Context()).Single().Outcome.Should().Be(AccrualTrueUpOutcome.Unmatched);
    }

    [Fact]
    public void PaymentThatCouldSettleTwoAccruals_IsAmbiguous()
    {
        var proposals = AccrualTrueUpPlanner.Propose([Accrual("A-1", reverse: false), Accrual("A-2", reverse: false)], [Pay(1000m)], Context());

        proposals.Should().OnlyContain(p => p.Outcome == AccrualTrueUpOutcome.Ambiguous && p.Draft == null);
    }
}
