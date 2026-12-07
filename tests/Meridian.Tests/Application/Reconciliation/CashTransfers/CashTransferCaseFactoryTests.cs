using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation.CashTransfers;

namespace Meridian.Tests.Application.Reconciliation.CashTransfers;

public sealed class CashTransferCaseFactoryTests
{
    private static readonly Guid Fund = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly DateOnly QuarterEnd = new(2026, 6, 30);
    private static readonly DateTimeOffset Observed = new(2026, 7, 10, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Create_CompletedTransfer_IsNotACase()
    {
        var transfer = Transfer(CashTransferTraceStatus.Completed, Leg("Operating bank", -5_000m, new DateOnly(2026, 6, 8)), Leg("Prime broker", 5_000m, new DateOnly(2026, 6, 9)));

        CashTransferCaseFactory.Create(transfer, QuarterEnd, "tenant", "company", Observed, "ops-user", 5).Should().BeNull();
    }

    [Theory]
    [InlineData(CashTransferTraceStatus.InTransit, ReconciliationBreakCategory.TimingMismatch, -5000)]
    [InlineData(CashTransferTraceStatus.ReceivedAhead, ReconciliationBreakCategory.TimingMismatch, 5000)]
    public void Create_TimingDifference_StatesWhichWayBalancesAreOff(CashTransferTraceStatus status, ReconciliationBreakCategory category, int variance)
    {
        var transfer = Transfer(status, Leg("Operating bank", -5_000m, new DateOnly(2026, 6, 29)), Leg("Prime broker", 5_000m, new DateOnly(2026, 7, 1)));

        var item = CashTransferCaseFactory.Create(transfer, QuarterEnd, "tenant", "company", Observed, "ops-user", 5)!;

        item.Category.Should().Be(category);
        item.Variance.Should().Be(variance, "in transit leaves the balances short; received ahead leaves them long");
        item.Status.Should().Be(ReconciliationBreakQueueStatus.Open);
        item.TenantId.Should().Be("tenant");
        item.CompanyId.Should().Be("company");
        item.FundProfileId.Should().Be(Fund.ToString("D"));
        var measure = item.Measures.Should().ContainSingle().Subject;
        measure.Unit.Should().Be("EUR");
        // At the as-of date: sent less arrived for in transit (5,000 and 0); the reverse for received ahead.
        ((measure.Actual ?? 0m) - (measure.Expected ?? 0m)).Should().Be(variance);
        item.ExplainabilitySummary.Should().Contain("Raised by ops-user").And.Contain("within 5 days");
        item.LedgerBookId.Should().BeNull("the trace does not know a ledger book");
        item.Reason.Should().Contain("5000 EUR").And.Contain("2026-06-30");
    }

    [Theory]
    [InlineData(CashTransferTraceStatus.Ambiguous, ReconciliationBreakCategory.PartialMatch)]
    [InlineData(CashTransferTraceStatus.AwaitingEvidence, ReconciliationBreakCategory.MissingExternalStatementCoverage)]
    [InlineData(CashTransferTraceStatus.NoCounterpartObserved, ReconciliationBreakCategory.MissingCashCoverage)]
    public void Create_OneSidedTransfer_SaysTheOtherSideWasNotObservedInsteadOfShowingZero(CashTransferTraceStatus status, ReconciliationBreakCategory category)
    {
        var transfer = Transfer(status, outflow: Leg("Prime broker", -40_000m, new DateOnly(2026, 6, 28)), inflow: null) with { CandidateCount = 2 };

        var item = CashTransferCaseFactory.Create(transfer, QuarterEnd, "tenant", "company", Observed, "ops-user", 5)!;

        item.Category.Should().Be(category);
        item.Variance.Should().Be(-40_000m);
        var measure = item.Measures.Should().ContainSingle().Subject;
        measure.Expected.Should().Be(40_000m);
        measure.Actual.Should().BeNull("the receiving side was not observed, which is not zero received");
        measure.UnavailableReason.Should().Be("The receiving side was not observed.");
    }

    [Fact]
    public void Create_IsTheSameCaseOnRepeat_AndATimingCaseBelongsToItsDate()
    {
        var inTransit = Transfer(CashTransferTraceStatus.InTransit, Leg("Operating bank", -5_000m, new DateOnly(2026, 6, 29)), Leg("Prime broker", 5_000m, new DateOnly(2026, 7, 1)));
        var oneSided = Transfer(CashTransferTraceStatus.NoCounterpartObserved, Leg("Prime broker", -40_000m, new DateOnly(2026, 6, 28)), null);

        string Id(CashTransferTraceItemDto transfer, DateOnly asOf, string tenant = "tenant")
            => CashTransferCaseFactory.Create(transfer, asOf, tenant, "company", Observed, "ops-user", 5)!.BreakId;

        Id(inTransit, QuarterEnd).Should().Be(Id(inTransit, QuarterEnd));
        Id(inTransit, QuarterEnd).Should().NotBe(Id(inTransit, new DateOnly(2026, 6, 29)), "in transit at 29 June is a different period-end difference");
        Id(oneSided, QuarterEnd).Should().Be(Id(oneSided, new DateOnly(2026, 7, 31)), "a missing other side is the same case whenever it is viewed");
        Id(inTransit, QuarterEnd).Should().NotBe(Id(inTransit, QuarterEnd, tenant: "other-tenant"));
    }

    private static CashTransferTraceItemDto Transfer(CashTransferTraceStatus status, CashTransferLegDto? outflow, CashTransferLegDto? inflow)
        => new($"key-{status}", status, Fund, "EUR", Math.Abs((outflow ?? inflow)!.Amount), outflow, inflow, Note: "Traced.");

    private static CashTransferLegDto Leg(string account, decimal amount, DateOnly date)
        => new(Guid.NewGuid(), account, "Bank", null, date, null, amount, "Bank statement lines", false, Evidence: $"evidence-{account}");
}
