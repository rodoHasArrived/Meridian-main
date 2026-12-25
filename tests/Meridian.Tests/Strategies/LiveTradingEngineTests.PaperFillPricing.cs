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

    [Theory]
    [InlineData("suspended", false)]
    [InlineData("paused", false)]
    [InlineData("new", true)]
    public async Task RecoveredPaperRun_RecordsPricingOnlyIfItWasNeverActiveWithoutIt(string retainedAs, bool recorded)
    {
        var windowed = PaperFillPricing.InProcess(TimeSpan.FromSeconds(30));
        var store = new StrategyRunStore();
        var run = CreatePaperRun(BuyAndHoldLiveStrategy.CatalogId,
            new Dictionary<string, string> { ["symbols"] = "MSFT", ["quantity"] = "1" });
        run = retainedAs switch
        {
            "suspended" => run.Activated().Suspended(),
            "paused" => run.Activated().Paused() with { TerminalStatus = StrategyRunStatus.Paused },
            _ => run
        };
        await store.RecordRunAsync(run);

        // A host with the engine off defers the run, which replaces its lifecycle state.
        if (retainedAs != "paused")
        {
            await using var disabled = CreateEngine(store, new LiveMarketEventHub(), new LiveMarketDataCache(),
                new RecordingOrderManager(100m), options: new LiveTradingEngineOptions { Enabled = false },
                paperFillPricing: () => windowed);
            (await disabled.TryLaunchAsync(run)).Launched.Should().BeFalse();
            (await store.GetRunByIdAsync(run.RunId))!.LastLifecycleEvent.Should()
                .Be(StrategyRunLifecycleEventType.ActivationDeferred);
        }

        await using (var engine = CreateEngine(store, new LiveMarketEventHub(), new LiveMarketDataCache(),
            new RecordingOrderManager(100m), paperFillPricing: () => windowed))
        {
            await engine.ResumePendingRunsAsync();
            if (retainedAs == "paused")
                (await engine.ResumeRunAsync(run.RunId)).Should().BeTrue();
            await WaitForLifecycleAsync(store, run.RunId, retainedAs switch
            {
                "paused" => StrategyRunLifecycleEventType.Resumed,
                "suspended" => StrategyRunLifecycleEventType.Recovered,
                _ => StrategyRunLifecycleEventType.Activated
            });
        }

        (await store.GetRunByIdAsync(run.RunId))!.ReadPaperFillPricing().Should().Be(recorded ? windowed : null,
            "the current window says nothing about fills made before pricing was recorded");
    }

    [Fact]
    public async Task RecoveredPaperRun_WithoutADeferral_StaysUnrecorded()
    {
        var store = new StrategyRunStore();
        var run = CreatePaperRun(BuyAndHoldLiveStrategy.CatalogId,
            new Dictionary<string, string> { ["symbols"] = "MSFT", ["quantity"] = "1" }).Activated().Suspended();
        await store.RecordRunAsync(run);

        await using (var engine = CreateEngine(store, new LiveMarketEventHub(), new LiveMarketDataCache(),
            new RecordingOrderManager(100m), paperFillPricing: () => PaperFillPricing.InProcess(TimeSpan.FromSeconds(30))))
        {
            (await engine.ResumePendingRunsAsync()).Should().Be(1);
            await WaitForLifecycleAsync(store, run.RunId, StrategyRunLifecycleEventType.Recovered);
        }

        (await store.GetRunByIdAsync(run.RunId))!.ReadPaperFillPricing().Should().BeNull();
    }

    [Fact]
    public async Task PausedPaperRun_ResumedOnAHostWithWeakerPricing_RecordsTheWeakerPricing()
    {
        var store = new StrategyRunStore();
        var run = CreatePaperRun(BuyAndHoldLiveStrategy.CatalogId,
                new Dictionary<string, string> { ["symbols"] = "MSFT", ["quantity"] = "1" })
            .WithPaperFillPricing(PaperFillPricing.InProcess(TimeSpan.FromSeconds(30)))
            .Activated().Paused() with
        {
            TerminalStatus = StrategyRunStatus.Paused
        };
        await store.RecordRunAsync(run);

        await using (var engine = CreateEngine(store, new LiveMarketEventHub(), new LiveMarketDataCache(),
            new RecordingOrderManager(100m), paperFillPricing: () => PaperFillPricing.InProcess(null, allowedScaffoldFills: true)))
        {
            await engine.ResumePendingRunsAsync();
            (await engine.ResumeRunAsync(run.RunId)).Should().BeTrue();
            await WaitForLifecycleAsync(store, run.RunId, StrategyRunLifecycleEventType.Resumed);
        }

        (await store.GetRunByIdAsync(run.RunId))!.ReadPaperFillPricing()
            .Should().Be(PaperFillPricing.InProcess(null, true), "fills after the resume used this host's pricing");
    }
}
