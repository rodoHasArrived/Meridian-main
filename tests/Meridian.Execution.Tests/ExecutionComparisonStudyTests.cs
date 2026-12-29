using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Execution.PaperMatching;
using Meridian.Execution.Services;
using Meridian.FSharp.Trading;
using Xunit;

namespace Meridian.Execution.Tests;

public sealed class ExecutionComparisonStudyTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;
    private static readonly DateTimeOffset End = Start.AddSeconds(10);
    private static readonly ExecutionScenario Account = new("XYZ", 2000, 0, 10, End, 105, 0.01m, 100);
    private static readonly ExecutionAssumptions Policy = new(TimeSpan.Zero, TimeSpan.Zero, 0, 1, 2, 0.25m);
    private static readonly ExecutionStudyWindow Window = new(End, TimeSpan.Zero, [TimeSpan.FromSeconds(5)]);

    private static ExecutionFrame Book()
    {
        var time = Start.AddSeconds(1);
        return new(new LOBSnapshot(time, "XYZ", [new(OrderBookSide.Bid, 0, 99, 2)],
            [new(OrderBookSide.Ask, 0, 101, 2), new(OrderBookSide.Ask, 1, 102, 1)],
            MarketState: MarketState.Normal), time, null);
    }

    [Fact]
    public void PartialIocUsesExactBookValueAndNeverInventsADispatchBenchmark()
    {
        var simulation = ExecutionComparison.Run(Account, Policy, [new(Start, 10, 100)], [Book()]);
        var target = Start.AddSeconds(6);
        var study = simulation.Study(Window, [new("XYZ", 102m, 104m, target, target, "fixture")]);
        var order = Assert.Single(study.Orders);
        var fill = Assert.Single(order.Fills);
        Assert.Equal(304m, fill.Notional);
        Assert.Equal(304m / 3, fill.Price);
        Assert.Equal(5m, Assert.Single(fill.Markouts).FavorableValue);
        Assert.Equal(ExecutionExit.Filled, order.FirstFill.Cause);
        Assert.Equal(ExecutionExit.Cancelled, order.Completion.Cause);
        Assert.Null(order.Dispatch);
        Assert.Null(order.Cost.DecisionToDispatch);
        Assert.Null(order.Cost.DispatchToFill);
        Assert.Equal(4m, order.Cost.FilledPriceCost);
        Assert.Equal(35m, order.Cost.OpportunityCost);
        Assert.Equal(.75m, order.Cost.Charges);
        Assert.Equal(39.75m, study.TotalShortfall);
        Assert.Equal(simulation.Shortfall, study.TotalShortfall);
    }

    [Fact]
    public void SellWithMissedAppreciationRecordsABenefitAndReconciles()
    {
        var simulation = ExecutionComparison.Run(Account, Policy, [new(Start, -5, 100)], [Book()]);
        var study = simulation.Study(Window, []);
        var order = Assert.Single(study.Orders);
        Assert.Equal(-15m, order.Cost.OpportunityCost);
        Assert.Equal(2m, order.Cost.FilledPriceCost);
        Assert.Equal(-12.5m, study.TotalShortfall);
        var row = Assert.Single(simulation.Decisions);
        Assert.Throws<ArgumentException>(() => (simulation with
        {
            Decisions = [row with { Decision = row.Decision with { Limit = 100m } }]
        }).Study(Window, []));
        Assert.Equal(simulation.Shortfall, study.TotalShortfall);
        Assert.Null(Assert.Single(study.Markouts).FavorableValue);
    }

    [Fact]
    public void RejectionAndNoObservationAreDifferentOutcomes()
    {
        var simulation = ExecutionComparison.Run(Account with { Cash = 0 }, Policy,
            [new(Start, 1, 100), new(Start.AddSeconds(2), 1, 100)], [Book()]);
        var study = simulation.Study(Window, []);
        Assert.Equal(ExecutionExit.Rejected, study.Orders[0].FirstFill.Cause);
        Assert.Equal(ExecutionExit.Censored, study.Orders[1].FirstFill.Cause);
        Assert.Equal(.5m, study.FirstFill[^1].RejectionProbability);
        Assert.Equal(.5m, study.FirstFill[^1].Survival);
        Assert.Equal(10m, study.TotalShortfall);
    }

    [Fact]
    public void RejectedFrameCensorsFollowUpWithItsAdmissionEvidence()
    {
        var stale = Book() with { Observed = Start.AddSeconds(2) };
        var comparison = ExecutionComparison.Run(Account, Policy, [new(Start, 1, 100)], [stale]);
        var study = comparison.Study(Window, []);
        var order = Assert.Single(study.Orders);
        Assert.Equal(BookAdmission.Stale, order.ReplayDecision!.Admission);
        Assert.Equal(ExecutionOutcome.InadmissibleBook, order.ReplayDecision.Outcome);
        Assert.Equal(new ExecutionEndpoint(TimeSpan.FromSeconds(2), ExecutionExit.Censored), order.Completion);
        Assert.Equal(0m, study.FirstFill.Single().RejectionProbability);
        Assert.Equal(5m, study.TotalShortfall);
    }

    [Fact]
    public void MissingDepthAndOffTickCannotBeMistakenForAFill()
    {
        var comparison = ExecutionComparison.Run(Account, Policy,
            [new(Start, 10, 100, FillOrKill: true), new(Start, 1, 100, 100.001m)], [Book()]);
        var study = comparison.Study(Window, []);
        Assert.Equal(ExecutionExit.Cancelled, study.Orders[0].FirstFill.Cause);
        Assert.Equal(ExecutionExit.Rejected, study.Orders[1].FirstFill.Cause);
        Assert.Equal(55m, study.TotalShortfall);
        Assert.Equal(0m, study.ObservedCompletionRate);
    }

    [Fact]
    public void ContradictoryTimeAdmissionOrExecutionEvidenceCannotSupportAReplayedFill()
    {
        var source = ExecutionComparison.Run(Account, Policy, [new(Start, 10, 100)], [Book()]);
        var row = Assert.Single(source.Decisions);
        void Reject(DecisionResult bad) =>
            Assert.Throws<ArgumentException>(() => (source with { Decisions = [bad] }).Study(Window, []));
        Reject(row with { Observed = Start });
        Reject(row with { Observed = Start.AddSeconds(2) });
        Reject(row with { Admission = BookAdmission.Stale });
        Reject(row with { BookTime = Start });
        Reject(row with { Decision = row.Decision with { Limit = 100m } });
        Reject(row with { Sweep = SweepStatus.Complete });
        Reject(row with { Decision = row.Decision with { FillOrKill = true } });
        Assert.Throws<ArgumentException>(() => (source with
        {
            Assumptions = Policy with { Latency = TimeSpan.FromSeconds(2) }
        }).Study(Window, []));
    }

    [Fact]
    public void PermissiveLimitDoesNotHaveToBeRepresentableAsAWholeBlock()
    {
        var source = ExecutionComparison.Run(Account, Policy, [new(Start, 2, 100, decimal.MaxValue)], [Book()]);
        Assert.Equal(2.50m, source.Study(Window, []).TotalShortfall);
        Assert.Throws<ArgumentException>(() => (source with { EndingShares = 0 }).Study(Window, []));
        Assert.Throws<ArgumentException>(() => (source with { AvailableCash = 0 }).Study(Window, []));
    }

    [Fact]
    public void ReplayedTotalsAndWindowMustMatchTheSource()
    {
        var simulation = ExecutionComparison.Run(Account, Policy, [new(Start, 1, 100)], [Book()]);
        Assert.Throws<ArgumentException>(() => simulation.Study(Window with { AsOf = End.AddMinutes(1) }, []));
        Assert.Throws<ArgumentException>(() => (simulation with { SimulatedProfit = 0 }).Study(Window, []));
        var row = Assert.Single(simulation.Decisions);
        Assert.Throws<ArgumentException>(() => (simulation with { Decisions = [row with { SignedFill = -1 }] }).Study(Window, []));
    }
}
