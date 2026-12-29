using FluentAssertions;
using Meridian.Execution.Adapters;
using Meridian.Execution.Live;
using Meridian.Execution.Services;
using Meridian.Storage.Ledger;
using Meridian.Storage.Operations;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Live;
using Meridian.Strategies.Models;
using Meridian.Strategies.Storage;
using BrokerageConfiguration = Meridian.Execution.Sdk.BrokerageConfiguration;
using ExecutionSdk = Meridian.Execution.Sdk;

namespace Meridian.Tests.Strategies;

public sealed partial class LiveTradingEngineTests
{
    [Theory]
    [InlineData(RunType.Paper)]
    [InlineData(RunType.Live)] // the synthetic host only; no order leaves the test
    public async Task DeferredRestart_OfARunThatWasActive_ShowsItsHoldingAndDoesNotBuyItAgain(RunType runType)
    {
        using var host = new DeferredRecoveryHost();
        var run = await host.RecordRunAsync(runType);
        (await host.ActivateAsync(run.RunId)).Orders.Should().Be(1, "the first activation starts flat and enters");

        await host.DeferAsync(run.RunId);
        var next = await host.ActivateAsync(run.RunId);

        next.HeldAtFirstTrade.Should().Be(10, "the run bought 10 before the restart that was deferred");
        next.Orders.Should().Be(0, "the run must not buy again what it already holds");
        next.LastEvent.Should().Be(StrategyRunLifecycleEventType.Suspended);
        (await host.EventTypesAsync(run.RunId)).Should().EndWith(["ActivationDeferred", "StartRequested", "Recovered", "Suspended"]);
    }

    [Fact]
    public async Task EndingAnIdleRun_KeepsItFromStartingAgain_AndLeavesAnExecutingRunAlone()
    {
        using var host = new DeferredRecoveryHost();
        var idle = await host.RecordRunAsync();
        await host.DeferAsync(idle.RunId);
        var store = host.OpenStore();
        var deferred = (await store.GetRunByIdAsync(idle.RunId))!;
        await using (var engine = CreateEngine(store, new LiveMarketEventHub(), new LiveMarketDataCache(), new RecordingOrderManager(100m),
            new LiveStrategyCatalog().Register("enter-when-flat", _ => new EnterWhenFlatStrategy()), portfolio: host.Portfolio))
        {
            var ended = await engine.EndIdleRunAsync(idle.RunId, "Its version was retired.", "analyst");
            ended.Should().Match<StrategyRunEntry>(run => run.EndedAt != null && run.ActorId == "analyst");

            // A caller that read the run before it was ended can neither start nor reopen it.
            (await engine.TryLaunchAsync(deferred)).Reason.Should().Be("Run has already ended.");
            (await engine.EndIdleRunAsync("no-such-run", "Unknown.", "analyst")).Should().BeNull();

            var running = await host.RecordRunAsync();
            (await engine.TryLaunchAsync((await store.GetRunByIdAsync(running.RunId))!)).Launched.Should().BeTrue();
            engine.IsExecuting(running.RunId).Should().BeTrue();
            (await engine.EndIdleRunAsync(running.RunId, "Retired.", "analyst")).Should().BeNull();
            (await store.GetRunByIdAsync(running.RunId))!.EndedAt.Should().BeNull();
        }

        var retained = (await host.OpenStore().GetRunByIdAsync(idle.RunId))!;
        retained.EndedAt.Should().NotBeNull();
        retained.LastLifecycleEvent.Should().Be(StrategyRunLifecycleEventType.Cancelled);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Restart_WhenThePaperPortfolioLostTheHolding_RefusesUntilItIsBack(bool deferred)
    {
        using var host = new DeferredRecoveryHost();
        var run = await host.RecordRunAsync();
        (await host.ActivateAsync(run.RunId)).Orders.Should().Be(1);
        var holding = host.Portfolio;

        // The default paper host starts every time with an empty portfolio.
        host.Portfolio = new PaperTradingPortfolio(100_000m);
        if (deferred)
            await host.DeferAsync(run.RunId);
        var refused = await host.LaunchAsync(run.RunId);

        refused.Launched.Should().BeFalse();
        refused.Reason.Should().Contain("journal still holds AAPL 10").And.Contain("could buy those holdings again");
        var retained = (await host.OpenStore().GetRunByIdAsync(run.RunId))!;
        retained.LastLifecycleEvent.Should().Be(StrategyRunLifecycleEventType.ActivationDeferred);
        retained.EndedAt.Should().BeNull("a refusal keeps the run open");
        retained.Reason.Should().Be(refused.Reason, "the operator reads the reason on the run");

        host.Portfolio = holding;
        var next = await host.ActivateAsync(run.RunId);
        next.HeldAtFirstTrade.Should().Be(10);
        next.Orders.Should().Be(0);
    }

    [Fact]
    public async Task DeferredRestart_BeforeTheBrokerPortfolioIsObserved_IsNotRefused()
    {
        using var host = new DeferredRecoveryHost();
        var run = await host.RecordRunAsync(RunType.Live);
        await host.ActivateAsync(run.RunId);
        await host.DeferAsync(run.RunId);
        host.BrokerView = new UnobservedBrokerPortfolio();

        var launch = await host.LaunchAsync(run.RunId);

        launch.Launched.Should().BeTrue("the broker's holdings arrive after the host starts, and order routing waits for them");
    }

    private sealed class UnobservedBrokerPortfolio : Meridian.Execution.Models.IPortfolioState
    {
        public decimal Cash => 0m;
        public decimal PortfolioValue => 0m;
        public decimal UnrealisedPnl => 0m;
        public decimal RealisedPnl => 0m;
        public IReadOnlyDictionary<string, ExecutionSdk.IPosition> Positions { get; } = new Dictionary<string, ExecutionSdk.IPosition>();
    }

    [Fact]
    public async Task DeferredRestart_WithAnUnreadableJournal_IsRefused()
    {
        using var host = new DeferredRecoveryHost();
        var run = await host.RecordRunAsync();
        await host.ActivateAsync(run.RunId);
        await host.DeferAsync(run.RunId);
        host.CorruptJournals();

        var refused = await host.LaunchAsync(run.RunId);

        refused.Launched.Should().BeFalse();
        refused.Reason.Should().Contain("could not be verified from its journal");
    }

    [Theory]
    [InlineData(RunType.Paper, false)]
    [InlineData(RunType.Live, false)]
    [InlineData(RunType.Paper, true)]
    public async Task DeferredRun_ThatWasNeverActive_StartsWithItsOwnEmptyBook(RunType runType, bool stoppedDuringWarmup)
    {
        using var host = new DeferredRecoveryHost();
        host.HoldAapl(); // another run's holding, which this run must not take for its own
        var run = await host.RecordRunAsync(runType);
        if (stoppedDuringWarmup)
            await host.AppendAsync(run.RequestStart(), run.RequestStart().Suspended());
        await host.DeferAsync(run.RunId);
        await host.DeferAsync(run.RunId);

        var first = await host.ActivateAsync(run.RunId);

        first.HeldAtFirstTrade.Should().Be(0);
        first.Orders.Should().Be(1);
        (await host.EventTypesAsync(run.RunId)).Should().EndWith(["ActivationDeferred", "ActivationDeferred", "StartRequested", "Activated", "Suspended"]);
    }

    [Fact]
    public async Task RecoveryInterruptedDuringWarmup_StillCountsAsActiveBefore()
    {
        using var host = new DeferredRecoveryHost();
        var run = await host.RecordRunAsync();
        await host.ActivateAsync(run.RunId);
        // The host died after it asked the recovered strategy to start: StartRequested is what remains.
        await host.AppendAsync((await host.OpenStore().GetRunByIdAsync(run.RunId))!.RequestStart());

        var next = await host.ActivateAsync(run.RunId);

        next.HeldAtFirstTrade.Should().Be(10);
        next.Orders.Should().Be(0);
    }

    [Theory]
    [InlineData(true)]  // the retained history still shows the activation
    [InlineData(false)] // the history starts at the deferral, so it is ambiguous
    public async Task RunDeferredBeforeDeferralsKeptEvidence_IsNotTreatedAsNew(bool historyShowsActivation)
    {
        using var host = new DeferredRecoveryHost();
        host.HoldAapl();
        var run = CreatePaperRun("enter-when-flat", new Dictionary<string, string> { ["symbols"] = "AAPL" });
        if (historyShowsActivation)
            await host.AppendAsync(run, run.Activated(), run.Suspended(), run.ActivationDeferred("Disabled."));
        else
            await host.AppendAsync(run.ActivationDeferred("Disabled."));

        (await host.OpenStore().GetActivationHistoryAsync(run)).Should().Be(historyShowsActivation
            ? StrategyRunActivationHistory.WasActive
            : StrategyRunActivationHistory.Unknown);
        var refused = await host.LaunchAsync(run.RunId);
        refused.Launched.Should().BeFalse();
        refused.Reason.Should().Contain("no journal retains everything it bought");

        host.KeepsJournals = false;
        var next = await host.ActivateAsync(run.RunId);

        next.HeldAtFirstTrade.Should().Be(10, "the shared portfolio is shown, because the run may hold it");
        next.Orders.Should().Be(0);
    }

    [Fact]
    public async Task LiveRun_WhoseHistoryCannotTell_IsRecordedAsRecovered_AndItsJournalSaysWhatItLacks()
    {
        using var host = new DeferredRecoveryHost();
        var run = StrategyRunEntry.StartForFundAccount("enter-when-flat", "Enter when flat", RunType.Live, Guid.NewGuid(),
            Guid.NewGuid().ToString("N"), parameterSet: new Dictionary<string, string> { ["symbols"] = "AAPL" });
        await host.AppendAsync(run.ActivationDeferred("Disabled.")); // nothing earlier is retained
        (await host.OpenStore().GetActivationHistoryAsync(run)).Should().Be(StrategyRunActivationHistory.Unknown);
        host.BrokerView = new UnobservedBrokerPortfolio();

        await host.ActivateAsync(run.RunId, stop: true);

        (await host.EventTypesAsync(run.RunId)).Should().Contain("Recovered").And.NotContain("Activated");
        (await host.OpenStore().GetRunByIdAsync(run.RunId))!.Metrics!.EngineMetadata!.CoverageWarnings
            .Should().Contain(warning => warning.Contains("starts at a recovery"));
    }

    [Fact]
    public async Task LegacyExternalStartWithoutFacts_IsNotKnownToBeNeverActive()
    {
        using var host = new DeferredRecoveryHost();
        var run = await host.RecordRunAsync();
        (await host.OpenStore().GetActivationHistoryAsync(run)).Should().Be(StrategyRunActivationHistory.NeverActive);

        await host.AppendAsync(run.RequestStart(), run.Started(), run.ActivationDeferred("Disabled."));

        (await host.OpenStore().GetActivationHistoryAsync(run)).Should().Be(StrategyRunActivationHistory.Unknown);
    }

    private static void ApplyFills(PaperTradingPortfolio portfolio, RecordingOrderManager orders, decimal price)
    {
        foreach (var order in orders.Requests)
            portfolio.ApplyFill(new ExecutionSdk.ExecutionReport
            {
                OrderId = order.ClientOrderId!,
                ClientOrderId = order.ClientOrderId,
                Symbol = order.Symbol,
                Side = order.Side,
                OrderQuantity = order.Quantity,
                FilledQuantity = order.Quantity,
                FillPrice = price,
                OrderStatus = ExecutionSdk.OrderStatus.Filled,
                ReportType = ExecutionSdk.ExecutionReportType.Fill,
                Timestamp = DateTimeOffset.UtcNow
            });
    }

    /// <summary>
    /// One synthetic host across restarts: durable run history and journals, and a shared
    /// portfolio that either survives a restart or, like the default paper host's, does not.
    /// </summary>
    private sealed class DeferredRecoveryHost : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-deferred-recovery", Guid.NewGuid().ToString("N"));

        public PaperTradingPortfolio Portfolio { get; set; } = new(100_000m);

        /// <summary>When set, the host reads this portfolio instead of the in-process paper one.</summary>
        public Meridian.Execution.Models.IPortfolioState? BrokerView { get; set; }

        public bool KeepsJournals { get; set; } = true;

        public FileLedgerJournalLogFactory Journals => new(Path.Combine(_root, "journals"));

        public StrategyRunStore OpenStore() => new(new FileOperationalCaseHistoryStore(Path.Combine(_root, "runs")));

        public async Task<StrategyRunEntry> RecordRunAsync(RunType runType = RunType.Paper)
        {
            var parameters = new Dictionary<string, string> { ["symbols"] = "AAPL" };
            var run = runType == RunType.Paper
                ? CreatePaperRun("enter-when-flat", parameters)
                : StrategyRunEntry.StartForFundAccount("enter-when-flat", "Enter when flat", RunType.Live, Guid.NewGuid(),
                    Guid.NewGuid().ToString("N"), parameterSet: parameters);
            await OpenStore().RecordRunAsync(run);
            return run;
        }

        /// <summary>Retains lifecycle snapshots directly, as an earlier host would have left them.</summary>
        public async Task AppendAsync(params StrategyRunEntry[] snapshots)
        {
            var store = OpenStore();
            foreach (var snapshot in snapshots)
                await store.RecordRunAsync(snapshot with { LifecycleEventAtUtc = DateTimeOffset.UtcNow });
        }

        public void HoldAapl() => Portfolio.ApplyFill(new ExecutionSdk.ExecutionReport
        {
            OrderId = "synthetic-holding",
            ClientOrderId = "synthetic-holding",
            Symbol = "AAPL",
            Side = ExecutionSdk.OrderSide.Buy,
            OrderQuantity = 10m,
            FilledQuantity = 10m,
            FillPrice = 100m,
            OrderStatus = ExecutionSdk.OrderStatus.Filled,
            ReportType = ExecutionSdk.ExecutionReportType.Fill,
            Timestamp = DateTimeOffset.UtcNow
        });

        public void CorruptJournals()
        {
            foreach (var file in Directory.EnumerateFiles(Path.Combine(_root, "journals"), "*", SearchOption.AllDirectories))
            {
                var bytes = File.ReadAllBytes(file);
                if (bytes.Length == 0)
                    continue;
                for (var index = bytes.Length / 3; index < bytes.Length / 2; index++)
                    bytes[index] ^= 0x01;
                File.WriteAllBytes(file, bytes);
            }
        }

        /// <summary>Tries to start the run on a host with the engine on, then shuts that host down.</summary>
        public async Task<RunLaunchResult> LaunchAsync(string runId)
        {
            var store = OpenStore();
            await using var engine = CreateHostEngine(store, new LiveMarketEventHub(), new LiveMarketDataCache(),
                new RecordingOrderManager(100m), new EnterWhenFlatStrategy());
            return await engine.TryLaunchAsync((await store.GetRunByIdAsync(runId))!);
        }

        private LiveTradingEngine CreateHostEngine(StrategyRunStore store, LiveMarketEventHub hub, LiveMarketDataCache cache,
            RecordingOrderManager orders, EnterWhenFlatStrategy strategy) =>
            CreateEngine(store, hub, cache, orders, new LiveStrategyCatalog().Register(strategy.StrategyId, _ => strategy),
                options: new LiveTradingEngineOptions { AllowLiveRuns = true },
                brokerageConfiguration: new BrokerageConfiguration { LiveExecutionEnabled = true },
                portfolio: BrokerView ?? Portfolio, ledgerJournals: KeepsJournals ? Journals : null);

        /// <summary>Starts a host with the engine off, which defers the run.</summary>
        public async Task DeferAsync(string runId)
        {
            var store = OpenStore();
            await using var engine = CreateEngine(store, new LiveMarketEventHub(), new LiveMarketDataCache(),
                new RecordingOrderManager(100m), options: new LiveTradingEngineOptions { Enabled = false }, portfolio: Portfolio);
            (await engine.TryLaunchAsync((await store.GetRunByIdAsync(runId))!)).Launched.Should().BeFalse();
        }

        /// <summary>Starts a host, lets the run see three trades, optionally stops the run, and shuts the host down.</summary>
        public async Task<(int Orders, long HeldAtFirstTrade, StrategyRunLifecycleEventType LastEvent)> ActivateAsync(string runId, bool stop = false)
        {
            var store = OpenStore();
            var strategy = new EnterWhenFlatStrategy();
            var hub = new LiveMarketEventHub();
            var cache = new LiveMarketDataCache();
            var orders = new RecordingOrderManager(100m);
            await using (var engine = CreateHostEngine(store, hub, cache, orders, strategy))
            {
                var launch = await engine.TryLaunchAsync((await store.GetRunByIdAsync(runId))!);
                launch.Launched.Should().BeTrue(launch.Reason);
                await PublishTradesUntilAsync(hub, cache, "AAPL", 100m, () => strategy.TradesSeen >= 3);
                if (stop)
                    (await engine.StopRunAsync(runId)).Should().BeTrue();
            }

            ApplyFills(Portfolio, orders, 100m);
            return (orders.Requests.Count, strategy.HeldAtFirstTrade, (await store.GetRunByIdAsync(runId))!.LastLifecycleEvent);
        }

        public async Task<IReadOnlyList<string>> EventTypesAsync(string runId) =>
            (await new FileOperationalCaseHistoryStore(Path.Combine(_root, "runs")).ReadAsync(
                new Meridian.Contracts.Operations.OperationalCaseHistoryQuery { CaseId = $"strategy-run:{runId}" }))
            .Select(static record => record.EventType).ToArray();

        public void Dispose()
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
    }
}
