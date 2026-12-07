using FluentAssertions;
using Meridian.Application.DirectLending;
using Meridian.Contracts.DirectLending;

namespace Meridian.Tests.Application.DirectLending;

/// <summary>
/// Obligation fulfillment over synthetic Direct Lending records. Expected values are set by hand
/// from the fixture amounts, not computed by the code under test.
/// </summary>
public sealed class LoanObligationFulfillmentTests
{
    private static readonly Guid LoanId = Guid.Parse("f2000000-0000-0000-0000-000000000001");
    private static readonly DateOnly DueDate = new(2026, 9, 30);
    private static readonly DateOnly AsOf = new(2026, 10, 15);
    private static readonly DateTimeOffset GeneratedAt = new(2026, 10, 15, 12, 0, 0, TimeSpan.Zero);
    private static readonly ProjectionRunDto RunV1 = Run(Guid.Parse("a1000000-0000-0000-0000-000000000001"), 1, "terms-v1", GeneratedAt.AddDays(-60));

    [Fact]
    public void FixtureA_PartialReceipt_LeavesRemainderOutstanding_ThenSecondReceiptFulfills()
    {
        var obligation = Flow(RunV1, "Interest", DueDate, 100m);
        var first = Cash("InterestPayment", 60m, DueDate, "wire-60");

        var partial = Build([RunV1], [obligation], [first]).Obligations.Should().ContainSingle().Subject;
        partial.ExpectedAmount.Should().Be(100m);
        partial.AttributedAmount.Should().Be(60m);
        partial.OutstandingAmount.Should().Be(40m);
        partial.FulfillmentStatus.Should().Be("Partial");
        partial.TimingStatus.Should().Be("PastDue");
        partial.DaysPastDue.Should().Be(15);
        partial.DaysLate.Should().BeNull();

        // The same retained receipt read twice, and a second intake of the same payment under a new
        // transaction id, must not settle another 60.
        var reimport = first with { CashTransactionId = Guid.NewGuid(), RecordedAt = first.RecordedAt.AddMinutes(5) };
        var repeated = Build([RunV1], [obligation], [first, first, reimport]);
        repeated.Obligations.Single().OutstandingAmount.Should().Be(40m);
        repeated.UnattributedReceipts.Should().ContainSingle(row => row.Reason == "PossibleDuplicate" && row.CashTransactionId == reimport.CashTransactionId);

        var second = Cash("InterestPayment", 40m, DueDate.AddDays(3), "wire-40");
        var fulfilled = Build([RunV1], [obligation], [first, reimport, second]);
        var row = fulfilled.Obligations.Single();
        row.OutstandingAmount.Should().Be(0m);
        row.AttributedAmount.Should().Be(100m);
        row.FulfillmentStatus.Should().Be("Fulfilled");
        row.DaysPastDue.Should().Be(0);
        row.DaysLate.Should().Be(3, "the obligation was fully covered only by the receipt that settled three days after the due date");
        row.Receipts.Select(slice => slice.CashTransactionId).Should().Equal(first.CashTransactionId, second.CashTransactionId);
        fulfilled.Reconciliation.Should().BeNull("fulfillment is coverage only, not a reconciliation run or posting");
    }

    [Fact]
    public void FixtureB_Overpayment_KeepsExcessExplicitAndDoesNotFundAnotherObligation()
    {
        var interest = Flow(RunV1, "Interest", DueDate, 100m);
        var principal = Flow(RunV1, "Principal", DueDate, 500m, sequence: 2);

        var view = Build([RunV1], [interest, principal], [Cash("InterestPayment", 110m, DueDate, "wire-110")]);

        view.Obligations.Single(row => row.Component == "Interest").AttributedAmount.Should().Be(100m);
        view.Obligations.Single(row => row.Component == "Principal").AttributedAmount.Should().Be(0m, "interest cash is never moved to principal");
        var excess = view.UnattributedReceipts.Should().ContainSingle().Subject;
        excess.Reason.Should().Be("ExceedsExpected");
        excess.Amount.Should().Be(10m);
        view.Totals.Single(total => total.Component == "Interest").ExcessAmount.Should().Be(10m);
    }

    [Fact]
    public void OnePaymentCoversSeveralObligations_OldestDueFirstWithinComponent()
    {
        var first = Flow(RunV1, "Interest", DueDate, 100m);
        var second = Flow(RunV1, "Interest", DueDate.AddMonths(3), 100m, sequence: 2);

        var view = Build([RunV1], [second, first], [Cash("InterestPayment", 150m, AsOf, "wire-150")], horizonDays: 120);

        view.Obligations.Select(row => (row.DueDate, row.AttributedAmount, row.FulfillmentStatus)).Should().Equal(
            (DueDate, 100m, "Fulfilled"), (DueDate.AddMonths(3), 50m, "Partial"));
        view.Obligations[1].TimingStatus.Should().Be("Upcoming");
        view.Obligations[1].DaysPastDue.Should().Be(0, "an upcoming obligation is not past due");
        view.Totals.Single().PastDueOutstandingAmount.Should().Be(0m);
    }

    [Fact]
    public void ReceiptInAnotherCurrency_IsNotCombinedWithTheObligation()
    {
        var view = Build([RunV1], [Flow(RunV1, "Interest", DueDate, 100m)],
            [Cash("InterestPayment", 100m, DueDate, "eur-100") with { Currency = CurrencyCode.EUR }]);

        view.Obligations.Single().OutstandingAmount.Should().Be(100m);
        view.UnattributedReceipts.Should().ContainSingle(row => row.Reason == "CurrencyMismatch" && row.Currency == "EUR" && row.Amount == 100m);
    }

    [Fact]
    public void ReversedReceipt_StaysVisibleButNoLongerCoversTheObligation()
    {
        var receipt = Cash("InterestPayment", 100m, DueDate, "wire-r");
        var before = Build([RunV1], [Flow(RunV1, "Interest", DueDate, 100m)], [receipt]);
        before.Obligations.Single().FulfillmentStatus.Should().Be("Fulfilled");

        var after = Build([RunV1], [Flow(RunV1, "Interest", DueDate, 100m)], [receipt with { IsVoided = true }]);
        after.Obligations.Single().FulfillmentStatus.Should().Be("Unfulfilled");
        after.Obligations.Single().OutstandingAmount.Should().Be(100m);
        after.UnattributedReceipts.Should().ContainSingle(row => row.Reason == "Reversed" && row.CashTransactionId == receipt.CashTransactionId);
    }

    [Fact]
    public void PassedDueDateAlone_NeverMarksAnObligationFulfilled()
    {
        var view = Build([RunV1], [Flow(RunV1, "Principal", DueDate, 250m)], []);

        var row = view.Obligations.Single();
        row.FulfillmentStatus.Should().Be("Unfulfilled");
        row.OutstandingAmount.Should().Be(250m);
        row.DaysPastDue.Should().Be(15);
        view.Totals.Single().PastDueOutstandingAmount.Should().Be(250m);
    }

    [Fact]
    public void HeldAndUnallocatedCash_IsListedButCoversNothing()
    {
        var mixed = Cash("MixedPayment", 100m, DueDate, "mixed-1");
        var allocations = new[] { Allocation(mixed, 100m, "UnappliedCash", 1) };
        var noComponent = Cash("MixedPayment", 30m, DueDate, "mixed-2");

        var view = Build([RunV1], [Flow(RunV1, "Interest", DueDate, 100m)], [mixed, noComponent], allocations: allocations);

        view.Obligations.Single().OutstandingAmount.Should().Be(100m);
        view.UnattributedReceipts.Select(row => (row.Reason, row.Amount)).Should().BeEquivalentTo([("HeldAsUnapplied", 100m), ("Unallocated", 30m)]);
    }

    [Fact]
    public void FixtureE_AmendedTerms_KeepOriginalExpectationInspectableBesideTheRevisedOne()
    {
        var runV2 = Run(Guid.Parse("a2000000-0000-0000-0000-000000000002"), 2, "terms-v2", GeneratedAt.AddDays(-5)) with { SupersedesProjectionRunId = RunV1.ProjectionRunId };
        var originalCoupon = Flow(RunV1, "Interest", DueDate, 100m);
        var originalLater = Flow(RunV1, "Interest", DueDate.AddDays(30), 100m, sequence: 2);
        var revisedCoupon = Flow(runV2, "Interest", DueDate, 120m);
        var receipt = Cash("InterestPayment", 100m, DueDate, "wire-100");

        var view = Build([RunV1 with { Status = ProjectionRunStatus.Superseded }, runV2], [originalCoupon, originalLater, revisedCoupon], [receipt]);

        view.Basis!.ProjectionRunId.Should().Be(runV2.ProjectionRunId);
        view.Basis.LoanTermsVersion.Should().Be(2);
        view.PriorBasis!.ProjectionRunId.Should().Be(RunV1.ProjectionRunId);
        var row = view.Obligations.Should().ContainSingle().Subject;
        row.ExpectedAmount.Should().Be(120m);
        row.PriorExpectedAmount.Should().Be(100m);
        row.AttributedAmount.Should().Be(100m, "the existing receipt is retained and still counted once");
        row.OutstandingAmount.Should().Be(20m);
        view.RetiredObligations.Should().ContainSingle(retired => retired.ProjectedCashFlowId == originalLater.ProjectedCashFlowId && retired.ExpectedAmount == 100m);
    }

    [Fact]
    public void FixtureF_NoCompletedProjection_IsUnavailableRatherThanZero()
    {
        var failed = RunV1 with { Status = ProjectionRunStatus.Failed };

        var view = Build([failed], [], [Cash("InterestPayment", 50m, DueDate, "wire-50")]);

        view.Status.Should().Be("Unavailable");
        view.Obligations.Should().BeEmpty();
        view.Totals.Should().BeEmpty("no expected amount is reported when the projection could not be established");
        view.StatusDetail.Should().Contain("unavailable rather than estimated");
    }

    [Fact]
    public void NewerIncompleteProjection_FallsBackToCompletedRunWithAWarning()
    {
        var failed = Run(Guid.NewGuid(), 2, "terms-v2", GeneratedAt.AddDays(-1)) with { Status = ProjectionRunStatus.Failed };

        var view = Build([RunV1, failed], [Flow(RunV1, "Interest", DueDate, 100m)], []);

        view.Status.Should().Be("Partial");
        view.Basis!.ProjectionRunId.Should().Be(RunV1.ProjectionRunId);
        view.Warnings.Should().ContainSingle(warning => warning.Contains("did not complete"));
    }

    [Fact]
    public void FixtureG_RebuildingFromTheSameRetainedRecords_IsDeterministicAndOrderIndependent()
    {
        var flows = new[] { Flow(RunV1, "Interest", DueDate, 100m), Flow(RunV1, "Interest", DueDate.AddDays(30), 100m, sequence: 2) };
        var cash = new[] { Cash("InterestPayment", 60m, DueDate, "a"), Cash("InterestPayment", 90m, DueDate.AddDays(1), "b") };

        var first = Build([RunV1], flows, cash, horizonDays: 60);
        var replay = Build([RunV1], flows.Reverse().ToArray(), cash.Reverse().ToArray(), horizonDays: 60);

        replay.Should().BeEquivalentTo(first, options => options.WithStrictOrdering());
        first.Obligations.Select(row => row.OutstandingAmount).Should().Equal(0m, 50m);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(3661)]
    public void HorizonOutsideSupportedRange_IsRejected(int horizonDays)
    {
        var act = () => Build([RunV1], [], [], horizonDays: horizonDays);
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    private static LoanObligationFulfillmentDto Build(IReadOnlyList<ProjectionRunDto> runs, IReadOnlyList<ProjectedCashFlowDto> flows,
        IReadOnlyList<CashTransactionDto> cash, IReadOnlyList<PaymentAllocationDto>? allocations = null, int horizonDays = 30) =>
        LoanCashReconciliation.BuildFulfillment(new LoanCashReconciliation.FulfillmentInputs(
            LoanId, "Synthetic facility", AsOf, horizonDays, GeneratedAt, CurrencyCode.USD, runs,
            flows.GroupBy(flow => flow.ProjectionRunId).ToDictionary(group => group.Key, group => (IReadOnlyList<ProjectedCashFlowDto>)group.ToArray()),
            cash, allocations ?? [], []));

    private static ProjectionRunDto Run(Guid id, int termsVersion, string termsHash, DateTimeOffset generatedAt) =>
        new(id, LoanId, termsVersion, termsVersion, AsOf, null, null, "synthetic", termsHash, "synthetic-engine", ProjectionRunStatus.Completed, null, generatedAt);

    private static ProjectedCashFlowDto Flow(ProjectionRunDto run, string type, DateOnly due, decimal amount, int sequence = 1) =>
        new(Guid.NewGuid(), run.ProjectionRunId, LoanId, sequence, type, due, null, null, amount, CurrencyCode.USD, null, null, null, run.GeneratedAt);

    private static CashTransactionDto Cash(string type, decimal amount, DateOnly settled, string externalRef) =>
        new(Guid.NewGuid(), LoanId, type, settled, settled, settled, amount, CurrencyCode.USD, externalRef, Guid.NewGuid(),
            new DateTimeOffset(settled.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), false);

    private static PaymentAllocationDto Allocation(CashTransactionDto cash, decimal amount, string target, int sequence) =>
        new(Guid.NewGuid(), LoanId, cash.CashTransactionId, sequence, target, target, amount, "synthetic-test", Guid.NewGuid(), GeneratedAt);
}
