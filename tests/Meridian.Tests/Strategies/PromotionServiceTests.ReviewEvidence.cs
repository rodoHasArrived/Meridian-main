using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Strategies;

public sealed partial class PromotionServiceTests
{
    [Fact]
    public async Task ApproveAsync_BacktestToPaper_IsNotHeldByCoolingOffAndRecordsAnInSampleEnvelope()
    {
        var root = CreateTempRoot();
        var promotions = new JsonlPromotionRecordStore(
            Path.Combine(root, "promotion-history"), NullLogger<JsonlPromotionRecordStore>.Instance);
        var store = new StrategyRunStore();
        var service = new PromotionService(store, new BacktestToLivePromoter(), promotions, NullLogger<PromotionService>.Instance,
            coolingOff: new PromotionCoolingOffOptions { LivePeriod = TimeSpan.FromDays(7) });
        // Started a moment ago: a live promotion would wait a week, a paper promotion does not.
        var run = await RecordPromotableBacktestAsync(store, RoundTripResult(trades: 30, winningEvery: 3));

        var evaluation = await service.EvaluateAsync(run.RunId);
        var result = await service.ApproveAsync(PaperApproval(run.RunId));

        evaluation.CoolingOff.Should().BeNull("the wait applies to live promotions only");
        result.Success.Should().BeTrue(result.Reason);
        var envelope = (await service.GetPromotionHistoryAsync()).Single().ExpectedBehaviour;
        envelope.Should().NotBeNull();
        envelope!.Basis.Should().Be(ExpectedBehaviourEnvelopeBasis.InSampleBacktest,
            "the run's walk-forward report windows are not retained runs, so the backtest itself is read");
        envelope.IsInSample.Should().BeTrue();
        envelope.SourceRunIds.Should().Equal(run.RunId);
        envelope.TradeCount.Should().Be(30);
        envelope.FillCount.Should().Be(60);
        // Every third trade gains 2%, the rest lose 1%, before commissions of $1 a leg on $1,000.
        envelope.HitRate.Should().Be(10m / 30m);
        envelope.TradeReturnBps!.P50.Should().Be(-120m);
        envelope.MeanHoldingPeriodHours.Should().Be(24m);
        envelope.SlippageAssumptionBps.Should().Be(5m);
    }

    [Fact]
    public async Task GetExpectedBehaviourAsync_ReadsThePromotedRunAgainstItsEnvelope()
    {
        var root = CreateTempRoot();
        var promotions = new JsonlPromotionRecordStore(
            Path.Combine(root, "promotion-history"), NullLogger<JsonlPromotionRecordStore>.Instance);
        var store = new StrategyRunStore();
        var service = new PromotionService(store, new BacktestToLivePromoter(), promotions, NullLogger<PromotionService>.Instance);
        var reads = new StrategyRunReadService(store, new PortfolioReadService(), new LedgerReadService(), promotions);
        var run = await RecordPromotableBacktestAsync(store, RoundTripResult(trades: 30, winningEvery: 3));
        var approved = await service.ApproveAsync(PaperApproval(run.RunId));
        approved.Success.Should().BeTrue(approved.Reason);

        var beforeTrading = await reads.GetExpectedBehaviourAsync(approved.NewRunId!, scope: null);
        beforeTrading!.Status.Should().Be(StrategyRunExpectedBehaviourStatus.NoRealizedResult);
        beforeTrading.Envelope.Should().NotBeNull();

        // Five realized trades: too few to place against the envelope.
        var paper = (await store.GetRunByIdAsync(approved.NewRunId!))!;
        await store.RecordRunAsync(paper with { Metrics = RoundTripResult(trades: 5, winningEvery: 1) });
        var afterTrading = await reads.GetExpectedBehaviourAsync(approved.NewRunId!, scope: null);

        afterTrading!.Status.Should().Be(StrategyRunExpectedBehaviourStatus.Compared);
        afterTrading.PromotionId.Should().Be(approved.PromotionId);
        var tradeReturns = afterTrading.Comparison!.Measures.Single(m => m.Measure == ExpectedBehaviourTokens.MeasureTradeReturnBps);
        tradeReturns.Status.Should().Be(ExpectedBehaviourTokens.StatusInsufficientSample);
        tradeReturns.RealizedSampleSize.Should().Be(5);
        tradeReturns.EnvelopeSampleSize.Should().Be(30);
        tradeReturns.Band.Should().BeNull();

        (await reads.GetExpectedBehaviourAsync(run.RunId, scope: null))!.Status
            .Should().Be(StrategyRunExpectedBehaviourStatus.NotPromoted);
    }

    [Fact]
    public async Task EvaluateAsync_ShowsTheLinkedThesisAndHowMuchWasTriedUnderIt()
    {
        var scope = new StrategyRunReadScope("tenant-a", "company-a");
        var root = CreateTempRoot();
        var store = new StrategyRunStore();
        var theses = new InvestmentThesisService(store, new JsonlInvestmentThesisStore(root));
        var promotions = new JsonlPromotionRecordStore(
            Path.Combine(root, "promotion-history"), NullLogger<JsonlPromotionRecordStore>.Instance);
        var service = new PromotionService(store, new BacktestToLivePromoter(), promotions,
            NullLogger<PromotionService>.Instance, thesisService: theses);
        var plain = new PromotionService(store, new BacktestToLivePromoter(), promotions, NullLogger<PromotionService>.Instance);
        var run = await RecordPromotableBacktestAsync(store, BuildPassingResult(),
            static unscoped => WithScope(unscoped, "tenant-a", "company-a"));
        var stated = await theses.StateAsync(new StateInvestmentThesisRequest(
            Title: "Short-horizon reversal in liquid ETFs",
            Rationale: "Liquidity providers are paid to absorb order-flow imbalances that revert within days.",
            InvalidatedBy: "Net returns at or below zero after costs.",
            CandidateRunId: run.RunId,
            ExpectedSign: InvestmentThesisTokens.ExpectedSignPositive), scope, "analyst-1");
        stated.Outcome.Should().Be(InvestmentThesisOutcome.Ok, string.Join("; ", stated.Errors));

        var evaluation = await service.EvaluateAsync(run.RunId, scope);
        var withoutTheses = await plain.EvaluateAsync(run.RunId, scope);

        var link = evaluation.Theses.Should().ContainSingle().Subject;
        link.ThesisId.Should().Be(stated.Thesis!.ThesisId);
        link.Relation.Should().Be(InvestmentThesisTokens.RelationCandidateVersion);
        link.ExpectedSign.Should().Be(InvestmentThesisTokens.ExpectedSignPositive);
        link.InvalidatedBy.Should().StartWith("Net returns");
        link.CandidateCount.Should().Be(1);
        link.BacktestsOfCandidateVersions.Should().Be(1);
        link.TrialStatement.Should().NotBeNullOrWhiteSpace();
        evaluation.Found.Should().BeTrue();
        evaluation.IsEligible.Should().Be(withoutTheses.IsEligible, "a thesis is never a gate");
        evaluation.BlockingReasons.Should().BeEquivalentTo(withoutTheses.BlockingReasons);
        withoutTheses.Theses.Should().BeEmpty();
    }

    private static PromotionApprovalRequest PaperApproval(string runId) => new(
        runId,
        ApprovedBy: "ops",
        ApprovalReason: "Metrics cleared for paper.",
        ApprovalChecklist: PromotionApprovalChecklist.CreateRequiredFor(RunType.Paper),
        EvidenceReferences: CreateEvidenceReferences(RunType.Paper));

    private static async Task<StrategyRunEntry> RecordPromotableBacktestAsync(
        StrategyRunStore store, BacktestResult result, Func<StrategyRunEntry, StrategyRunEntry>? shape = null)
    {
        var run = (StrategyRunEntry.Start("s-envelope", "Envelope Strategy", RunType.Backtest) with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.Completed,
            EndedAt = DateTimeOffset.UtcNow,
            Metrics = result,
            RetainedEvidenceReferences = CreateRetainedEvidenceReferences(RunType.Paper)
        }).AsTestedRevision();
        run = shape is null ? WithCanonicalInputHash(run) : shape(run);
        await store.RecordRunAsync(run);
        return run;
    }

    /// <summary>
    /// <paramref name="trades"/> one-day round trips of 10 shares at $100, with $1 commission a leg.
    /// Every <paramref name="winningEvery"/>-th trade exits at $102; the others at $99.
    /// </summary>
    internal static BacktestResult RoundTripResult(int trades, int winningEvery)
    {
        var passing = BuildPassingResult();
        var start = new DateTimeOffset(2026, 1, 5, 15, 0, 0, TimeSpan.Zero);
        var fills = new List<FillEvent>();
        var snapshots = new List<PortfolioSnapshot>();
        var equity = 100_000m;
        for (var index = 0; index < trades; index++)
        {
            var opened = start.AddDays(2 * index);
            var exit = (index + 1) % winningEvery == 0 ? 102m : 99m;
            fills.Add(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "SPY", 10, 100m, 1m, opened));
            fills.Add(new FillEvent(Guid.NewGuid(), Guid.NewGuid(), "SPY", -10, exit, 1m, opened.AddDays(1)));
            equity += (exit - 100m) * 10m - 2m;
            snapshots.Add(passing.Snapshots[0] with
            {
                Date = DateOnly.FromDateTime(opened.AddDays(1).UtcDateTime),
                TotalEquity = equity,
                Cash = equity
            });
        }

        return passing with { Fills = fills, Snapshots = snapshots };
    }
}
