using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Adapters;
using Meridian.Execution.Live;
using Meridian.Strategies.Models;
using Meridian.Strategies.Live;
using Meridian.Strategies.Live.Strategies;
using Meridian.Strategies.Storage;
using Xunit;

namespace Meridian.Tests.Strategies;

public sealed partial class LiveTradingEngineTests
{
    [Fact]
    public async Task PaperActivation_RecordsHowTheHostPricesPaperFills()
    {
        var store = new StrategyRunStore();
        var run = CreatePaperRun(BuyAndHoldLiveStrategy.CatalogId,
            new Dictionary<string, string> { ["symbols"] = "MSFT", ["quantity"] = "1" });
        await store.RecordRunAsync(run);

        await using (var engine = CreateEngine(store, new LiveMarketEventHub(), new LiveMarketDataCache(),
            new RecordingOrderManager(100m), paperFillPricing: () => PaperFillPricing.InProcess(null)))
        {
            (await engine.TryLaunchAsync(run)).Launched.Should().BeTrue();
            await WaitForLifecycleAsync(store, run.RunId, StrategyRunLifecycleEventType.Activated);
        }

        var retained = (await store.GetRunByIdAsync(run.RunId))!;
        retained.ReadPaperFillPricing().Should().Be(PaperFillPricing.InProcess(null),
            "the activation is retained with the pricing its fills will use");
    }

    [Fact]
    public async Task PaperActivation_OnAHostThatCannotSay_LeavesPricingUnrecorded()
    {
        var store = new StrategyRunStore();
        var run = CreatePaperRun(BuyAndHoldLiveStrategy.CatalogId,
            new Dictionary<string, string> { ["symbols"] = "MSFT", ["quantity"] = "1" });
        await store.RecordRunAsync(run);

        await using (var engine = CreateEngine(store, new LiveMarketEventHub(), new LiveMarketDataCache(),
            new RecordingOrderManager(100m)))
        {
            (await engine.TryLaunchAsync(run)).Launched.Should().BeTrue();
            await WaitForLifecycleAsync(store, run.RunId, StrategyRunLifecycleEventType.Activated);
        }

        (await store.GetRunByIdAsync(run.RunId))!.ReadPaperFillPricing().Should().BeNull();
    }
}
