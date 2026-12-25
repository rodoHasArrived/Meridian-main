using FluentAssertions;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Strategies;

/// <summary>
/// Which research an approval's envelope is read on: the retained walk-forward test windows when
/// every one still resolves with its detail, the backtest itself otherwise, and nothing at all
/// when the research kept only summary figures.
/// </summary>
public sealed partial class PromotionServiceTests
{
    [Fact]
    public async Task ApproveAsync_WithRetainedWalkForwardTestWindows_RecordsAnOutOfSampleEnvelope()
    {
        var (service, _, tests) = await ArrangeWalkForwardApprovalAsync(mismatchWindow: null);

        var approval = await service.ApproveAsync(PaperApproval(tests.ResearchRunId));

        approval.Success.Should().BeTrue(approval.Reason);
        var envelope = (await service.GetPromotionHistoryAsync()).Single().ExpectedBehaviour!;
        envelope.Basis.Should().Be(ExpectedBehaviourEnvelopeBasis.WalkForwardOutOfSample);
        envelope.IsInSample.Should().BeFalse();
        envelope.WalkForwardReportId.Should().Be(tests.ReportId);
        envelope.SourceRunIds.Should().Equal(tests.TestRunIds);
        envelope.TradeCount.Should().Be(3 * 10, "each test window is read on its own and pooled");
        envelope.HitRate.Should().Be(0.5m);
    }

    [Fact]
    public async Task ApproveAsync_WhenAWalkForwardTestRunNoLongerMatchesItsHash_FallsBackToTheInSampleBacktest()
    {
        var (service, _, tests) = await ArrangeWalkForwardApprovalAsync(mismatchWindow: 1);

        var approval = await service.ApproveAsync(PaperApproval(tests.ResearchRunId));

        approval.Success.Should().BeTrue(approval.Reason);
        var envelope = (await service.GetPromotionHistoryAsync()).Single().ExpectedBehaviour!;
        envelope.Basis.Should().Be(ExpectedBehaviourEnvelopeBasis.InSampleBacktest,
            "one window that no longer resolves voids the out-of-sample reading rather than shrinking it");
        envelope.WalkForwardReportId.Should().BeNull();
        envelope.SourceRunIds.Should().Equal(tests.ResearchRunId);
        envelope.TradeCount.Should().Be(30);
    }

    [Fact]
    public async Task ApproveAsync_ResearchWithTrimmedDetail_RecordsThatNothingWasRetainedAndIsNeverCompared()
    {
        var root = CreateTempRoot();
        var promotions = new JsonlPromotionRecordStore(
            Path.Combine(root, "promotion-history"), NullLogger<JsonlPromotionRecordStore>.Instance);
        var store = new StrategyRunStore();
        var service = new PromotionService(store, new BacktestToLivePromoter(), promotions, NullLogger<PromotionService>.Instance);
        var reads = new StrategyRunReadService(store, new PortfolioReadService(), new LedgerReadService(), promotions);
        // As StrategyRunResearchRecorder retains a research run: fills emptied, true counts kept.
        var full = RoundTripResult(trades: 30, winningEvery: 3);
        var trimmed = full with { Fills = [], Snapshots = [full.Snapshots[^1]] };
        var run = await RecordPromotableBacktestAsync(store, trimmed, unshaped => WithCanonicalInputHash(unshaped) with
        {
            OutputMetadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["retainedDetail"] = "summary",
                ["snapshotCount"] = "30",
                [StrategyRunEntry.RetainedFillCountMetadataKey] = "60"
            }
        });

        var approval = await service.ApproveAsync(PaperApproval(run.RunId));

        approval.Success.Should().BeTrue(approval.Reason);
        var envelope = (await service.GetPromotionHistoryAsync()).Single().ExpectedBehaviour!;
        envelope.Basis.Should().Be(ExpectedBehaviourEnvelopeBasis.DetailNotRetained);
        envelope.TradeReturnBps.Should().BeNull();
        envelope.SourceRunIds.Should().Equal(run.RunId);

        var paper = (await store.GetRunByIdAsync(approval.NewRunId!))!;
        await store.RecordRunAsync(paper with { Metrics = RoundTripResult(trades: 25, winningEvery: 2) });
        var reading = await reads.GetExpectedBehaviourAsync(approval.NewRunId!, scope: null);
        reading!.Status.Should().Be(StrategyRunExpectedBehaviourStatus.EnvelopeDetailNotRetained);
        reading.Comparison.Should().BeNull("an envelope with nothing read must not report 'no closed trades'");
    }

    [Fact]
    public async Task GetExpectedBehaviourAsync_AccountBoundPaperSession_WithholdsWholeAccountFigures()
    {
        var root = CreateTempRoot();
        var promotions = new JsonlPromotionRecordStore(
            Path.Combine(root, "promotion-history"), NullLogger<JsonlPromotionRecordStore>.Instance);
        var store = new StrategyRunStore();
        var service = new PromotionService(store, new BacktestToLivePromoter(), promotions, NullLogger<PromotionService>.Instance);
        var reads = new StrategyRunReadService(store, new PortfolioReadService(), new LedgerReadService(), promotions);
        var run = await RecordPromotableBacktestAsync(store, RoundTripResult(trades: 30, winningEvery: 3));
        var approval = await service.ApproveAsync(PaperApproval(run.RunId));
        approval.Success.Should().BeTrue(approval.Reason);

        var paper = (await store.GetRunByIdAsync(approval.NewRunId!))!;
        var realized = RoundTripResult(trades: 25, winningEvery: 2);
        await store.RecordRunAsync(paper with
        {
            FundAccountId = Guid.NewGuid(),
            Metrics = realized with { Request = realized.Request with { DataRoot = "live-feed" } }
        });
        var reading = await reads.GetExpectedBehaviourAsync(approval.NewRunId!, scope: null);

        reading!.Status.Should().Be(StrategyRunExpectedBehaviourStatus.FiguresWithheld);
        reading.Comparison.Should().BeNull();
        reading.Envelope.Should().NotBeNull();
    }

    private sealed record WalkForwardFixture(string ResearchRunId, string ReportId, string[] TestRunIds);

    private static async Task<(PromotionService Service, StrategyRunStore Store, WalkForwardFixture Fixture)>
        ArrangeWalkForwardApprovalAsync(int? mismatchWindow)
    {
        var root = CreateTempRoot();
        var promotions = new JsonlPromotionRecordStore(
            Path.Combine(root, "promotion-history"), NullLogger<JsonlPromotionRecordStore>.Instance);
        var store = new StrategyRunStore();
        var reports = new TestWalkForwardReportStore();
        var service = new PromotionService(store, new BacktestToLivePromoter(), promotions, NullLogger<PromotionService>.Instance,
            walkForwardReports: reports);

        var testRuns = new List<StrategyRunEntry>();
        for (var index = 0; index < 3; index++)
        {
            var test = WithCanonicalInputHash((StrategyRunEntry.Start("s-envelope", "Envelope Strategy", RunType.Backtest) with
            {
                LastLifecycleEvent = StrategyRunLifecycleEventType.Completed,
                EndedAt = DateTimeOffset.UtcNow,
                Metrics = RoundTripResult(trades: 10, winningEvery: 2)
            }).AsTestedRevision());
            await store.RecordRunAsync(test);
            testRuns.Add(test);
        }

        string? reportId = null;
        var research = await RecordPromotableBacktestAsync(store, RoundTripResult(trades: 30, winningEvery: 3), unshaped =>
        {
            var hashed = WithCanonicalInputHash(unshaped);
            var day = new DateOnly(2025, 1, 1);
            var report = new RetainedWalkForwardReport(
                string.Empty, hashed.RunId, hashed.StrategyArtifactId!, hashed.InputHashSha256!, null, null,
                testRuns.Select((test, index) => new RetainedWalkForwardWindow(
                    $"train-{index}", new string('b', 64), day, day.AddDays(1), 1d,
                    test.RunId,
                    index == mismatchWindow ? new string('d', 64) : test.InputHashSha256!,
                    day.AddDays(2 + index), day.AddDays(2 + index), 1d)).ToArray(),
                1.1, 0.08m, 0.85, 3, ["Synthetic report."], "test", DateTimeOffset.UtcNow).Seal();
            reports.AppendAsync(report).GetAwaiter().GetResult();
            reportId = report.ReportId;
            return hashed with { WalkForwardEvidence = report.ToEvidence() };
        });

        return (service, store, new WalkForwardFixture(research.RunId, reportId!, testRuns.Select(static t => t.RunId).ToArray()));
    }
}
