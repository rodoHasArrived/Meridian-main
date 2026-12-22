using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Execution.Sdk;
using Meridian.Storage.Operations;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Strategies;

/// <summary>
/// Covers the overfitting-protection promotion gate: paper -> live eligibility must not be
/// judged on a single full-period backtest — walk-forward/out-of-sample evidence is required
/// and its out-of-sample metrics are enforced.
/// </summary>
public sealed class PromotionWalkForwardGateTests
{
    [Fact]
    public async Task EvaluateAsync_PaperRunTargetingLive_WithoutWalkForwardEvidence_IsNotEligible()
    {
        var service = BuildService(out var store);
        var run = StrategyRunEntry.Start("s-wf", "Strategy WF", RunType.Paper) with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.Completed,
            EndedAt = DateTimeOffset.UtcNow,
            Metrics = BuildPassingResult()
        };
        await store.RecordRunAsync(run);

        var result = await service.EvaluateAsync(run.RunId);

        result.TargetMode.Should().Be(RunType.Live);
        result.IsEligible.Should().BeFalse();
        result.RequiresHumanApproval.Should().BeTrue();
        result.BlockingReasons.Should().NotBeNull();
        result.BlockingReasons!.Should().Contain(reason =>
            reason.Contains("walk-forward", StringComparison.OrdinalIgnoreCase));
        result.RequiresWalkForwardEvidence.Should().BeTrue();
        result.WalkForwardEvidence.Should().BeNull();
    }

    [Fact]
    public async Task EvaluateAsync_ExposesRecordedWalkForwardEvidenceThePolicyJudged()
    {
        var service = BuildService(out var store);
        var recorded = new StrategyRunWalkForwardEvidence(
            OutOfSampleSharpeRatio: 0.2,
            OutOfSampleMaxDrawdownPercent: 0.11m,
            DegradationRatio: 0.4,
            WindowCount: 5,
            RecordedAt: DateTimeOffset.UtcNow,
            SourceReference: "reports/wf-weak.json");
        var run = StrategyRunEntry.Start("s-wf", "Strategy WF", RunType.Paper) with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.Completed,
            EndedAt = DateTimeOffset.UtcNow,
            Metrics = BuildPassingResult(),
            WalkForwardEvidence = recorded
        };
        await store.RecordRunAsync(run);

        var result = await service.EvaluateAsync(run.RunId);

        result.RequiresWalkForwardEvidence.Should().BeTrue();
        result.WalkForwardEvidence.Should().Be(recorded);
        result.IsEligible.Should().BeFalse();
    }

    [Fact]
    public async Task EvaluateAsync_BacktestRunTargetingPaper_DoesNotRequireWalkForwardEvidence()
    {
        var service = BuildService(out var store);
        var run = StrategyRunEntry.Start("s-wf", "Strategy WF", RunType.Backtest) with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.Completed,
            EndedAt = DateTimeOffset.UtcNow,
            Metrics = BuildPassingResult()
        };
        await store.RecordRunAsync(run);

        var result = await service.EvaluateAsync(run.RunId);

        result.TargetMode.Should().Be(RunType.Paper);
        result.RequiresWalkForwardEvidence.Should().BeFalse();
    }

    [Fact]
    public async Task EvaluateAsync_PaperRunTargetingLive_WithWeakOutOfSampleSharpe_IsNotEligible()
    {
        var service = BuildService(out var store);
        var run = StrategyRunEntry.Start("s-wf", "Strategy WF", RunType.Paper) with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.Completed,
            EndedAt = DateTimeOffset.UtcNow,
            Metrics = BuildPassingResult(),
            WalkForwardEvidence = new StrategyRunWalkForwardEvidence(
                OutOfSampleSharpeRatio: -0.4,
                OutOfSampleMaxDrawdownPercent: 0.10m,
                DegradationRatio: 0.9,
                WindowCount: 6,
                RecordedAt: DateTimeOffset.UtcNow)
        };
        await store.RecordRunAsync(run);

        var result = await service.EvaluateAsync(run.RunId);

        result.IsEligible.Should().BeFalse();
        result.BlockingReasons.Should().NotBeNull();
        result.BlockingReasons!.Should().Contain(reason =>
            reason.Contains("Out-of-sample Sharpe", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task EvaluateAsync_PaperRunTargetingLive_WithExcessiveOutOfSampleDrawdown_IsNotEligible()
    {
        var service = BuildService(out var store);
        var run = StrategyRunEntry.Start("s-wf", "Strategy WF", RunType.Paper) with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.Completed,
            EndedAt = DateTimeOffset.UtcNow,
            Metrics = BuildPassingResult(),
            WalkForwardEvidence = new StrategyRunWalkForwardEvidence(
                OutOfSampleSharpeRatio: 0.9,
                OutOfSampleMaxDrawdownPercent: 0.45m,
                DegradationRatio: 0.8,
                WindowCount: 6,
                RecordedAt: DateTimeOffset.UtcNow)
        };
        await store.RecordRunAsync(run);

        var result = await service.EvaluateAsync(run.RunId);

        result.IsEligible.Should().BeFalse();
        result.BlockingReasons.Should().NotBeNull();
        result.BlockingReasons!.Should().Contain(reason =>
            reason.Contains("Out-of-sample max drawdown", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task EvaluateAsync_PaperRunTargetingLive_WithExcessiveDegradation_IsNotEligible()
    {
        var service = BuildService(out var store);
        var run = StrategyRunEntry.Start("s-wf", "Strategy WF", RunType.Paper) with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.Completed,
            EndedAt = DateTimeOffset.UtcNow,
            Metrics = BuildPassingResult(),
            WalkForwardEvidence = new StrategyRunWalkForwardEvidence(
                OutOfSampleSharpeRatio: 0.6,
                OutOfSampleMaxDrawdownPercent: 0.10m,
                DegradationRatio: 0.2,
                WindowCount: 6,
                RecordedAt: DateTimeOffset.UtcNow)
        };
        await store.RecordRunAsync(run);

        var result = await service.EvaluateAsync(run.RunId);

        result.IsEligible.Should().BeFalse();
        result.BlockingReasons.Should().NotBeNull();
        result.BlockingReasons!.Should().Contain(reason =>
            reason.Contains("degradation ratio", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task EvaluateAsync_BacktestRunTargetingPaper_WithoutWalkForwardEvidence_StaysEligible()
    {
        // The research -> paper step stays reachable on full-period metrics alone;
        // the walk-forward requirement applies to the paper -> live step.
        var service = BuildService(out var store);
        var run = StrategyRunEntry.Start("s-wf", "Strategy WF", RunType.Backtest) with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.Completed,
            EndedAt = DateTimeOffset.UtcNow,
            Metrics = BuildPassingResult()
        };
        await store.RecordRunAsync(run);

        var result = await service.EvaluateAsync(run.RunId);

        result.TargetMode.Should().Be(RunType.Paper);
        result.IsEligible.Should().BeTrue(result.Reason);
    }

    [Fact]
    public async Task EvaluateAsync_BacktestRunTargetingPaper_WithWeakRecordedEvidence_EnforcesOutOfSampleGates()
    {
        // Evidence is optional for paper targets, but once recorded its gates are enforced
        // so a run that demonstrably overfits cannot advance anywhere.
        var service = BuildService(out var store);
        var run = StrategyRunEntry.Start("s-wf", "Strategy WF", RunType.Backtest) with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.Completed,
            EndedAt = DateTimeOffset.UtcNow,
            Metrics = BuildPassingResult(),
            WalkForwardEvidence = new StrategyRunWalkForwardEvidence(
                OutOfSampleSharpeRatio: -1.0,
                OutOfSampleMaxDrawdownPercent: 0.40m,
                DegradationRatio: 0.1,
                WindowCount: 4,
                RecordedAt: DateTimeOffset.UtcNow)
        };
        await store.RecordRunAsync(run);

        var result = await service.EvaluateAsync(run.RunId);

        result.IsEligible.Should().BeFalse();
    }

    [Fact]
    public async Task RecordWalkForwardEvidenceAsync_AttachesEvidenceAndUnblocksEvaluation()
    {
        var service = BuildService(out var store);
        var run = StrategyRunEntry.Start("s-wf", "Strategy WF", RunType.Paper) with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.Completed,
            EndedAt = DateTimeOffset.UtcNow,
            Metrics = BuildPassingResult()
        };
        await store.RecordRunAsync(run);

        var before = await service.EvaluateAsync(run.RunId);
        before.BlockingReasons.Should().NotBeNull();
        before.BlockingReasons!.Should().Contain(reason =>
            reason.Contains("walk-forward", StringComparison.OrdinalIgnoreCase));

        var updated = await service.RecordWalkForwardEvidenceAsync(
            run.RunId,
            new StrategyRunWalkForwardEvidence(
                OutOfSampleSharpeRatio: 1.0,
                OutOfSampleMaxDrawdownPercent: 0.09m,
                DegradationRatio: 0.8,
                WindowCount: 8,
                RecordedAt: DateTimeOffset.UtcNow,
                SourceReference: "reports/wf-run.json"));

        updated.Should().NotBeNull();
        updated!.WalkForwardEvidence.Should().NotBeNull();

        var after = await service.EvaluateAsync(run.RunId);
        after.BlockingReasons?.Should().NotContain(reason =>
            reason.Contains("walk-forward", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RecordWalkForwardEvidenceAsync_CompletedPaperRunInDurableStore_PersistsAndRemovesWalkForwardBlocker()
    {
        var dataRoot = Path.Combine(Path.GetTempPath(), $"meridian-walk-forward-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataRoot);
        try
        {
            var store = new StrategyRunStore(new FileOperationalCaseHistoryStore(dataRoot));
            var service = BuildService(store, dataRoot);
            var run = StrategyRunEntry.Start("s-wf-durable", "Strategy WF Durable", RunType.Paper)
                .Complete(BuildPassingResult());
            await store.RecordRunAsync(run);

            var evidence = new StrategyRunWalkForwardEvidence(
                OutOfSampleSharpeRatio: 1.0,
                OutOfSampleMaxDrawdownPercent: 0.09m,
                DegradationRatio: 0.8,
                WindowCount: 8,
                RecordedAt: DateTimeOffset.UtcNow,
                SourceReference: "reports/wf-durable-run.json");

            var updated = await service.RecordWalkForwardEvidenceAsync(run.RunId, evidence);

            updated.Should().NotBeNull();
            var restarted = new StrategyRunStore(new FileOperationalCaseHistoryStore(dataRoot));
            var replayed = await restarted.GetRunByIdAsync(run.RunId);
            replayed!.WalkForwardEvidence.Should().Be(evidence);

            var after = await service.EvaluateAsync(run.RunId);
            after.BlockingReasons?.Should().NotContain(reason =>
                reason.Contains("walk-forward", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Directory.Delete(dataRoot, recursive: true);
        }
    }

    [Fact]
    public async Task EvaluateAsync_WithEvidenceRequirementDisabledInCriteria_SkipsWalkForwardGate()
    {
        var service = BuildService(out var store);
        var run = StrategyRunEntry.Start("s-wf", "Strategy WF", RunType.Paper) with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.Completed,
            EndedAt = DateTimeOffset.UtcNow,
            Metrics = BuildPassingResult()
        };
        await store.RecordRunAsync(run);

        var criteria = PromotionCriteria.Default with { RequireWalkForwardEvidenceForLive = false };
        var result = await service.EvaluateAsync(run.RunId, criteria);

        result.BlockingReasons?.Should().NotContain(reason =>
            reason.Contains("walk-forward", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(double.NaN, 0.10, 0.8, 6)]
    [InlineData(double.PositiveInfinity, 0.10, 0.8, 6)]
    [InlineData(1.0, -1.0, 0.8, 6)]
    [InlineData(1.0, 0.10, double.NaN, 6)]
    [InlineData(1.0, 0.10, 0.8, 0)]
    public async Task RecordWalkForwardEvidenceAsync_InvalidMetricDomain_Throws(
        double oosSharpe, double oosDrawdown, double degradation, int windowCount)
    {
        // A negative drawdown "magnitude" or a non-finite metric would sail through the
        // policy's threshold comparisons, letting fabricated evidence clear the live gate.
        var service = BuildService(out var store);
        var run = StrategyRunEntry.Start("s-wf", "Strategy WF", RunType.Paper) with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.Completed,
            EndedAt = DateTimeOffset.UtcNow,
            Metrics = BuildPassingResult()
        };
        await store.RecordRunAsync(run);

        var act = () => service.RecordWalkForwardEvidenceAsync(
            run.RunId,
            new StrategyRunWalkForwardEvidence(
                OutOfSampleSharpeRatio: oosSharpe,
                OutOfSampleMaxDrawdownPercent: (decimal)oosDrawdown,
                DegradationRatio: degradation,
                WindowCount: windowCount,
                RecordedAt: DateTimeOffset.UtcNow));

        await act.Should().ThrowAsync<ArgumentException>();

        var unchanged = await service.EvaluateAsync(run.RunId);
        unchanged.IsEligible.Should().BeFalse("rejected evidence must not unblock the walk-forward gate");
    }

    [Fact]
    public async Task RecordWalkForwardEvidenceAsync_UnknownRun_ReturnsNull()
    {
        var service = BuildService(out _);

        var updated = await service.RecordWalkForwardEvidenceAsync(
            "missing-run",
            new StrategyRunWalkForwardEvidence(1.0, 0.1m, 0.8, 6, DateTimeOffset.UtcNow));

        updated.Should().BeNull();
    }

    private static PromotionService BuildService(out StrategyRunStore store)
    {
        store = new StrategyRunStore();
        return BuildService(store, Path.Combine(Path.GetTempPath(), $"mdc-wf-gate-{Guid.NewGuid():N}"));
    }

    private static PromotionService BuildService(StrategyRunStore store, string dataRoot)
    {
        var promotionStore = new JsonlPromotionRecordStore(
            Path.Combine(dataRoot, "promotion-history"),
            NullLogger<JsonlPromotionRecordStore>.Instance);
        return new PromotionService(
            store,
            new BacktestToLivePromoter(),
            promotionStore,
            NullLogger<PromotionService>.Instance,
            trustEvidenceProvider: new PromotionTrustEvidenceStub());
    }

    private static BacktestResult BuildPassingResult()
    {
        var request = new BacktestRequest(
            From: new DateOnly(2026, 1, 1),
            To: new DateOnly(2026, 3, 1),
            Symbols: ["SPY"],
            InitialCash: 100_000m,
            DataRoot: "./data");

        var snapshot = new PortfolioSnapshot(
            Timestamp: DateTimeOffset.UtcNow,
            Date: new DateOnly(2026, 3, 1),
            Cash: 110_000m,
            MarginBalance: 0m,
            LongMarketValue: 0m,
            ShortMarketValue: 0m,
            TotalEquity: 110_000m,
            DailyReturn: 0m,
            Positions: new Dictionary<string, Position>(),
            Accounts: new Dictionary<string, FinancialAccountSnapshot>(),
            DayCashFlows: []);

        var metrics = new BacktestMetrics(
            InitialCapital: 100_000m,
            FinalEquity: 110_000m,
            GrossPnl: 10_000m,
            NetPnl: 9_500m,
            TotalReturn: 0.10m,
            AnnualizedReturn: 0.25m,
            SharpeRatio: 1.5d,
            SortinoRatio: 2.0d,
            CalmarRatio: 3.0d,
            MaxDrawdown: 2_000m,
            MaxDrawdownPercent: 0.02m,
            MaxDrawdownRecoveryDays: 5,
            ProfitFactor: 2.0d,
            WinRate: 0.65d,
            TotalTrades: 20,
            WinningTrades: 13,
            LosingTrades: 7,
            TotalCommissions: 500m,
            TotalMarginInterest: 0m,
            TotalShortRebates: 0m,
            Xirr: 0.22d,
            SymbolAttribution: new Dictionary<string, SymbolAttribution>());

        return new BacktestResult(
            Request: request,
            Universe: new HashSet<string>(["SPY"], StringComparer.OrdinalIgnoreCase),
            Snapshots: [snapshot],
            CashFlows: [],
            Fills: [],
            Metrics: metrics,
            Ledger: new Meridian.Ledger.Ledger(),
            ElapsedTime: TimeSpan.FromMinutes(5),
            TotalEventsProcessed: 500);
    }
}
