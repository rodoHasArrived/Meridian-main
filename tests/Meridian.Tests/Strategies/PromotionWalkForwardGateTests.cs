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
        var run = (StrategyRunEntry.Start("s-wf", "Strategy WF", RunType.Paper) with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.Completed,
            EndedAt = DateTimeOffset.UtcNow,
            Metrics = BuildPassingResult()
        }).AsTestedRevision();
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
        var run = (StrategyRunEntry.Start("s-wf", "Strategy WF", RunType.Paper) with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.Completed,
            EndedAt = DateTimeOffset.UtcNow,
            Metrics = BuildPassingResult(),
            WalkForwardEvidence = recorded
        }).AsTestedRevision();
        await store.RecordRunAsync(run);

        var result = await service.EvaluateAsync(run.RunId);

        result.RequiresWalkForwardEvidence.Should().BeTrue();
        result.WalkForwardEvidence.Should().BeEquivalentTo(recorded, options => options
            .Excluding(evidence => evidence.SourceReference).Excluding(evidence => evidence.ReportId));
        result.IsEligible.Should().BeFalse();
    }

    [Fact]
    public async Task EvaluateAsync_BacktestRunTargetingPaper_DoesNotRequireWalkForwardEvidence()
    {
        var service = BuildService(out var store);
        var run = (StrategyRunEntry.Start("s-wf", "Strategy WF", RunType.Backtest) with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.Completed,
            EndedAt = DateTimeOffset.UtcNow,
            Metrics = BuildPassingResult()
        }).AsTestedRevision();
        await store.RecordRunAsync(run);

        var result = await service.EvaluateAsync(run.RunId);

        result.TargetMode.Should().Be(RunType.Paper);
        result.RequiresWalkForwardEvidence.Should().BeFalse();
    }

    [Fact]
    public async Task EvaluateAsync_PaperRunTargetingLive_WithWeakOutOfSampleSharpe_IsNotEligible()
    {
        var service = BuildService(out var store);
        var run = (StrategyRunEntry.Start("s-wf", "Strategy WF", RunType.Paper) with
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
        }).AsTestedRevision();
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
        var run = (StrategyRunEntry.Start("s-wf", "Strategy WF", RunType.Paper) with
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
        }).AsTestedRevision();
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
        var run = (StrategyRunEntry.Start("s-wf", "Strategy WF", RunType.Paper) with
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
        }).AsTestedRevision();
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
        var run = (StrategyRunEntry.Start("s-wf", "Strategy WF", RunType.Backtest) with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.Completed,
            EndedAt = DateTimeOffset.UtcNow,
            Metrics = BuildPassingResult()
        }).AsTestedRevision();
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
        var run = (StrategyRunEntry.Start("s-wf", "Strategy WF", RunType.Backtest) with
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
        }).AsTestedRevision();
        await store.RecordRunAsync(run);

        var result = await service.EvaluateAsync(run.RunId);

        result.IsEligible.Should().BeFalse();
    }

    [Fact]
    public async Task RecordWalkForwardEvidenceAsync_RetainedReportInDurableStores_SurvivesRestartAndRemovesWalkForwardBlocker()
    {
        var dataRoot = Path.Combine(Path.GetTempPath(), $"meridian-walk-forward-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataRoot);
        try
        {
            var store = new StrategyRunStore(new FileOperationalCaseHistoryStore(dataRoot));
            var paper = await RecordAsync(store, RunType.Paper);
            var (training, test) = await RecordWindowAsync(store);
            var created = await new WalkForwardReportService(store, new JsonlWalkForwardReportStore(dataRoot))
                .CreateAsync(paper.RunId, [new(training.RunId, test.RunId)], "analyst", scope: null);
            created.Refusal.Should().BeNull();

            var service = BuildService(store, dataRoot, new JsonlWalkForwardReportStore(dataRoot));
            var before = await service.EvaluateAsync(paper.RunId);
            before.BlockingReasons.Should().Contain(reason => reason.Contains("walk-forward", StringComparison.OrdinalIgnoreCase));

            var recorded = await service.RecordWalkForwardEvidenceAsync(paper.RunId, created.Report!.ReportId, scope: null);

            recorded.Evidence.Should().Be(created.Report.ToEvidence());
            var restarted = new StrategyRunStore(new FileOperationalCaseHistoryStore(dataRoot));
            (await restarted.GetRunByIdAsync(paper.RunId))!.WalkForwardEvidence.Should().Be(recorded.Evidence);
            var after = await BuildService(restarted, dataRoot, new JsonlWalkForwardReportStore(dataRoot)).EvaluateAsync(paper.RunId);
            after.WalkForwardEvidence.Should().Be(recorded.Evidence);
            (after.BlockingReasons ?? []).Should().NotContain(reason => reason.Contains("walk-forward", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Directory.Delete(dataRoot, recursive: true);
        }
    }

    [Fact]
    public async Task EvaluateAsync_TypedEvidenceWithoutARetainedReport_IsNotEvidence()
    {
        var service = BuildService(out var store);
        var run = await RecordAsync(store, RunType.Paper) with
        {
            WalkForwardEvidence = new StrategyRunWalkForwardEvidence(3.0, 0.01m, 0.99, 12, DateTimeOffset.UtcNow, "reports/typed-by-hand.json")
        };
        await store.RecordRunAsync(run);

        var result = await service.EvaluateAsync(run.RunId);

        result.WalkForwardEvidence.Should().BeNull();
        result.IsEligible.Should().BeFalse();
        result.BlockingReasons.Should().Contain(reason => reason.Contains("not tied to a retained report", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("run")]
    [InlineData("artifact")]
    [InlineData("inputs")]
    public async Task RetainedReportForAnotherSubject_IsRefusedWhenRecordedAndWhenEvaluated(string mismatch)
    {
        var service = BuildService(out var store);
        var run = await RecordAsync(store, RunType.Paper);
        var figures = new StrategyRunWalkForwardEvidence(1.2, 0.05m, 0.9, 6, DateTimeOffset.UtcNow);
        var other = TestWalkForwardReportStore.Shared.Retain(mismatch switch
        {
            "run" => run with { RunId = "another-run" },
            "artifact" => run with { StrategyArtifactId = "sa1-" + new string('d', 64) },
            _ => run with { InputHashSha256 = new string('e', 64) }
        }, figures);

        var recorded = await service.RecordWalkForwardEvidenceAsync(run.RunId, other.ReportId, scope: null);
        await store.RecordRunAsync(run with { WalkForwardEvidence = other.ToEvidence() });
        var evaluated = await service.EvaluateAsync(run.RunId);

        recorded.Evidence.Should().BeNull();
        recorded.Refusal.Should().Contain("does not match this run");
        evaluated.WalkForwardEvidence.Should().BeNull();
        evaluated.BlockingReasons.Should().Contain(reason => reason.Contains("does not match this run", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReportEditedInStorage_NoLongerResolves()
    {
        var dataRoot = Path.Combine(Path.GetTempPath(), $"meridian-walk-forward-{Guid.NewGuid():N}");
        try
        {
            var runs = new StrategyRunStore();
            var paper = await RecordAsync(runs, RunType.Paper);
            var (training, test) = await RecordWindowAsync(runs);
            var reports = new JsonlWalkForwardReportStore(dataRoot);
            var report = (await new WalkForwardReportService(runs, reports)
                .CreateAsync(paper.RunId, [new(training.RunId, test.RunId)], "analyst", scope: null)).Report!;
            (await reports.FindAsync(report.ReportId)).Should().NotBeNull();

            var path = Path.Combine(dataRoot, "strategies", "walk-forward-reports", "reports.jsonl");
            await File.WriteAllTextAsync(path, (await File.ReadAllTextAsync(path)).Replace("\"analyst\"", "\"someone-else\"", StringComparison.Ordinal));

            (await reports.FindAsync(report.ReportId)).Should().BeNull();
        }
        finally
        {
            Directory.Delete(dataRoot, recursive: true);
        }
    }

    [Fact]
    public async Task CreateReport_DerivesFiguresFromTheRetainedRunsAndDisclosesWhatWasLeftOut()
    {
        var store = new StrategyRunStore();
        var paper = await RecordAsync(store, RunType.Paper);
        var (training, test) = await RecordWindowAsync(store, trainingSharpe: 2.0, testSharpe: 1.0, testReturns: [0.10m, -0.20m, 0.05m]);
        await RecordAsync(store, RunType.Backtest, BuildWindow(new(2024, 1, 1), new(2024, 1, 3), -1.0, [-0.1m, -0.1m, -0.1m]));

        var report = (await new WalkForwardReportService(store, new TestWalkForwardReportStore())
            .CreateAsync(paper.RunId, [new(training.RunId, test.RunId)], "analyst", scope: null)).Report!;

        report.DegradationRatio.Should().Be(0.5);
        report.OutOfSampleDays.Should().Be(3);
        // Growth 1.10 -> 0.88 is the deepest fall from the peak: 20%.
        report.OutOfSampleMaxDrawdownPercent.Should().BeApproximately(0.20m, 0.0000001m);
        report.OutOfSampleSharpeRatio.Should().BeNegative("the stitched test returns lose money, whatever the runs report");
        report.StrategyArtifactId.Should().Be(paper.StrategyArtifactId);
        report.InputHashSha256.Should().Be(paper.InputHashSha256);
        report.Disclosures.Should().Contain(text => text.Contains("Parameters were not selected again", StringComparison.Ordinal))
            .And.Contain(text => text.StartsWith("1 other completed backtest(s)", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("other-artifact", "not the same strategy artifact")]
    [InlineData("simulated", "not a completed backtest on real data")]
    [InlineData("paper", "not a completed backtest on real data")]
    [InlineData("one-day", "at least two retained daily returns")]
    [InlineData("overlap", "cannot be stitched")]
    [InlineData("missing", "was not found")]
    [InlineData("no-edge", "no positive mean Sharpe ratio")]
    public async Task CreateReport_WithUnusableWindow_IsRefusedAndRetainsNothing(string defect, string expected)
    {
        var store = new StrategyRunStore();
        var paper = await RecordAsync(store, RunType.Paper);
        var training = await RecordAsync(store, RunType.Backtest,
            BuildWindow(new(2025, 1, 1), new(2025, 1, 31), defect == "no-edge" ? 0.0 : 1.5, [0.01m, 0.02m]));
        var result = BuildWindow(defect == "overlap" ? new(2025, 1, 31) : new(2025, 2, 1), new(2025, 2, 3), 1.0,
            defect == "one-day" ? [0.01m] : [0.01m, 0.02m]);
        var test = (StrategyRunEntry.Start("s-wf", "Strategy WF", defect == "paper" ? RunType.Paper : RunType.Backtest).Complete(result) with
        {
            DataProvenanceToken = defect == "simulated" ? "simulated" : null
        }).WithStrategyArtifact(defect == "other-artifact" ? "sa1-" + new string('d', 64) : PromotionTestEvidence.ArtifactId);
        if (defect != "missing")
            await store.RecordRunAsync(test);
        var reports = new TestWalkForwardReportStore();

        var created = await new WalkForwardReportService(store, reports)
            .CreateAsync(paper.RunId, [new(training.RunId, test.RunId)], "analyst", scope: null);

        created.Report.Should().BeNull();
        created.Refusal.Should().Contain(expected);
        (await reports.ListForRunAsync(paper.RunId)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(RunType.Backtest)]
    [InlineData(RunType.Paper)]
    public async Task RunWithoutARetainedArtifact_CannotBeEvaluatedOrApproved(RunType source)
    {
        var service = BuildService(out var store);
        var run = StrategyRunEntry.Start("code-strategy", "Code strategy", source).Complete(BuildPassingResult());
        await store.RecordRunAsync(run);

        var evaluated = await service.EvaluateAsync(run.RunId);
        var approved = await service.ApproveAsync(new PromotionApprovalRequest(run.RunId, ApprovedBy: "ops", ApprovalReason: "Reviewed."));

        evaluated.Ready.Should().BeFalse();
        evaluated.Reason.Should().Contain("no retained strategy artifact");
        approved.Success.Should().BeFalse();
        approved.Reason.Should().Contain("no retained strategy artifact");
    }

    [Fact]
    public async Task EvaluateAsync_WithEvidenceRequirementDisabledInCriteria_SkipsWalkForwardGate()
    {
        var service = BuildService(out var store);
        var run = (StrategyRunEntry.Start("s-wf", "Strategy WF", RunType.Paper) with
        {
            LastLifecycleEvent = StrategyRunLifecycleEventType.Completed,
            EndedAt = DateTimeOffset.UtcNow,
            Metrics = BuildPassingResult()
        }).AsTestedRevision();
        await store.RecordRunAsync(run);

        var criteria = PromotionCriteria.Default with { RequireWalkForwardEvidenceForLive = false };
        var result = await service.EvaluateAsync(run.RunId, criteria);

        result.BlockingReasons?.Should().NotContain(reason =>
            reason.Contains("walk-forward", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RecordWalkForwardEvidenceAsync_UnknownRun_ReturnsNeitherEvidenceNorRefusal()
    {
        var service = BuildService(out _);

        var result = await service.RecordWalkForwardEvidenceAsync("missing-run", "wf1-missing", scope: null);

        result.Should().Be(new WalkForwardEvidenceResult(null, null));
    }

    private static async Task<StrategyRunEntry> RecordAsync(StrategyRunStore store, RunType type, BacktestResult? result = null)
    {
        var run = StrategyRunEntry.Start("s-wf", "Strategy WF", type).AsTestedRevision().Complete(result ?? BuildPassingResult());
        await store.RecordRunAsync(run);
        return run;
    }

    private static async Task<(StrategyRunEntry Training, StrategyRunEntry Test)> RecordWindowAsync(
        StrategyRunStore store, double trainingSharpe = 1.5, double testSharpe = 1.2, decimal[]? testReturns = null) =>
        (await RecordAsync(store, RunType.Backtest, BuildWindow(new(2025, 1, 1), new(2025, 1, 31), trainingSharpe, [0.01m, 0.02m])),
         await RecordAsync(store, RunType.Backtest, BuildWindow(new(2025, 2, 1), new(2025, 2, 28), testSharpe, testReturns ?? [0.01m, 0.002m, 0.015m])));

    private static BacktestResult BuildWindow(DateOnly from, DateOnly to, double sharpe, decimal[] dailyReturns)
    {
        var passing = BuildPassingResult();
        return passing with
        {
            Request = passing.Request with { From = from, To = to },
            Metrics = passing.Metrics with { SharpeRatio = sharpe },
            Snapshots = dailyReturns.Select((dailyReturn, index) => new PortfolioSnapshot(
                new DateTimeOffset(from.AddDays(index), new TimeOnly(21, 0), TimeSpan.Zero), from.AddDays(index),
                0m, 0m, 0m, 0m, 0m, dailyReturn,
                new Dictionary<string, Position>(), new Dictionary<string, FinancialAccountSnapshot>(), [])).ToArray()
        };
    }

    private static PromotionService BuildService(out StrategyRunStore store)
    {
        store = new StrategyRunStore();
        return BuildService(store, Path.Combine(Path.GetTempPath(), $"mdc-wf-gate-{Guid.NewGuid():N}"));
    }

    private static PromotionService BuildService(
        StrategyRunStore store, string dataRoot, Meridian.Strategies.Interfaces.IWalkForwardReportStore? reports = null)
    {
        var promotionStore = new JsonlPromotionRecordStore(
            Path.Combine(dataRoot, "promotion-history"),
            NullLogger<JsonlPromotionRecordStore>.Instance);
        return new PromotionService(
            store,
            new BacktestToLivePromoter(),
            promotionStore,
            NullLogger<PromotionService>.Instance,
            trustEvidenceProvider: new PromotionTrustEvidenceStub(),
            walkForwardReports: reports ?? TestWalkForwardReportStore.Shared);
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
