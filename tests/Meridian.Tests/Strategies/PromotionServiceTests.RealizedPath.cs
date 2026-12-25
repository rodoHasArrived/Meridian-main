using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Serialization;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Strategies;

public sealed partial class PromotionServiceTests
{
    [Fact]
    public async Task GetExpectedBehaviourAsync_Compared_ReturnsTheRealizedDayEndPathFromTheSameSnapshots()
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
        var paper = (await store.GetRunByIdAsync(approved.NewRunId!))!;
        await store.RecordRunAsync(paper with { Metrics = RoundTripResult(trades: 5, winningEvery: 1) });
        var afterTrading = await reads.GetExpectedBehaviourAsync(approved.NewRunId!, scope: null);

        beforeTrading!.RealizedPath.Should().BeNull("nothing realized is read before the run retains a result");
        afterTrading!.Status.Should().Be(StrategyRunExpectedBehaviourStatus.Compared);
        var path = afterTrading.RealizedPath!;
        path.DayCount.Should().Be(5);
        path.Thinned.Should().BeFalse();
        path.Days.Select(day => day.DayIndex).Should().Equal(0, 1, 2, 3, 4);
        path.Days[0].CumulativePnl.Should().Be(0m);
        // Every trade wins $20 less $2 commission: equity rises $18 a day from $100,018.
        path.Days[^1].CumulativePnl.Should().Be(72m);
        path.Days[^1].CumulativeReturnBps.Should().Be(72m / 100_018m * 10_000m);
    }

    [Fact]
    public void ReadRealizedPath_ThinsALongRunEvenlyKeepingTheEndsAndSkipsLeadingDaysWithoutEquity()
    {
        var template = BuildPassingResult().Snapshots[0];
        var first = new DateOnly(2026, 1, 1);
        var snapshots = Enumerable.Range(0, 1_202)
            .Select(index => template with
            {
                Date = first.AddDays(index),
                // Two empty days before the account is funded, then a dollar a day.
                TotalEquity = index < 2 ? 0m : 1_000m + index - 2
            })
            .Reverse()
            .ToArray();

        var path = StrategyRunReadService.ReadRealizedPath(snapshots, maxPoints: 500)!;

        path.DayCount.Should().Be(1_200);
        path.Thinned.Should().BeTrue();
        path.Days.Should().HaveCount(500);
        path.Days[0].Should().Be(new ExpectedBehaviourRealizedDay(first.AddDays(2), 0, 1_000m, 0m, 0m));
        path.Days[^1].DayIndex.Should().Be(1_199);
        path.Days[^1].CumulativePnl.Should().Be(1_199m);
        path.Days.Select(day => day.DayIndex).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();

        StrategyRunReadService.ReadRealizedPath([template with { TotalEquity = 0m }]).Should().BeNull();
        StrategyRunReadService.ReadRealizedPath([]).Should().BeNull();
    }

    [Fact]
    public void PostMortemJson_OmitsAnAbsentRealizedPathAndReadsRecordsWrittenBeforeIt()
    {
        var reading = new StrategyRunExpectedBehaviourDto("paper-1", "Paper", StrategyRunExpectedBehaviourStatus.NoEnvelope,
            "promo-1", null, null, "No envelope.");

        var json = JsonSerializer.Serialize(reading, StrategyRetirementJsonContext.Default.Options);
        var earlier = JsonSerializer.Deserialize<StrategyRunExpectedBehaviourDto>(
            """{"runId":"paper-1","runMode":"Paper","status":"no-envelope","promotionId":"promo-1","detail":"No envelope."}""",
            StrategyRetirementJsonContext.Default.Options);

        json.Should().NotContain("realizedPath");
        earlier!.RealizedPath.Should().BeNull();
        earlier.Status.Should().Be(StrategyRunExpectedBehaviourStatus.NoEnvelope);
    }
}
