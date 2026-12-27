using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Adapters;
using Meridian.Execution.Events;
using Meridian.Execution.Interfaces;
using Meridian.Execution.Live;
using Meridian.Execution.Services;
using Meridian.Execution;
using Meridian.Contracts.Workstation;
using Meridian.Storage.Operations;
using Meridian.Ui.Shared.Services;
using Meridian.Strategies.Artifacts;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Live;
using Meridian.Strategies.Live.Strategies;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Meridian.Storage.Operations;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using ExecutionSdk = Meridian.Execution.Sdk;
using BrokerageConfiguration = Meridian.Execution.Sdk.BrokerageConfiguration;
using BrokerFlowFlags = Meridian.Execution.Sdk.BrokerFlowFlags;
using BrokerValidationGateOptions = Meridian.Execution.Sdk.BrokerValidationGateOptions;

namespace Meridian.Tests.Strategies;

/// <summary>
/// Closed-circuit coverage for the live trading engine: promoted runs must actually execute —
/// live events drive strategy callbacks, strategy orders reach the order manager, and fills
/// flow back into the strategy and the run's recorded metrics. It also protects the terminal
/// cleanup path when a market-data feed completes without an operator stop request.
/// </summary>
public sealed partial class LiveTradingEngineTests
{
    private const string CanonicalPromotionVaultReference =
        "evidence://evidence-vault/ev-0123456789abcdef01234567";
    private static readonly TimeSpan WaitBudget = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResumePendingRunsAsync_RetainsAccountThroughRealOmsReadinessAndBrokerDispatch(bool authorized)
    {
        var dataRoot = Path.Combine(Path.GetTempPath(), "Meridian.Tests", Guid.NewGuid().ToString("N"));
        try
        {
            var accountId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
            var run = StrategyRunEntry.StartForFundAccount(
                BuyAndHoldLiveStrategy.CatalogId,
                "Buy and hold",
                RunType.Live,
                accountId,
                parameterSet: new Dictionary<string, string>
                {
                    ["symbols"] = "AAPL",
                    ["quantity"] = "1",
                    ["fundAccountId"] = Guid.NewGuid().ToString()
                });
            await new StrategyRunStore(new FileOperationalCaseHistoryStore(dataRoot)).RecordRunAsync(run);
            var repository = new StrategyRunStore(new FileOperationalCaseHistoryStore(dataRoot));
            var hub = new LiveMarketEventHub();
            var cache = new LiveMarketDataCache();
            var gateway = new ControllableExecutionGateway(live: true);
            var brokerage = CreateLiveBrokerageConfiguration();
            var provider = new AccountReadinessProvider(run.RunId, authorized ? accountId : Guid.NewGuid());
            var gate = new TradingOperatorLiveOrderReadinessGate(provider,
                NullLogger<TradingOperatorLiveOrderReadinessGate>.Instance);
            await using var auditTrail = new ExecutionAuditTrailService(
                new ExecutionAuditTrailOptions(Path.Combine(dataRoot, "audit")),
                NullLogger<ExecutionAuditTrailService>.Instance);
            // Strategy orders route under typed run authority, which binds them to an active run
            // that an approved live promotion targets.
            await using var oms = new OrderManagementSystem(gateway, NullLogger<OrderManagementSystem>.Instance,
                brokerageConfiguration: brokerage, liveOrderReadinessGate: gate, auditTrail: auditTrail,
                accountPermissions: new Meridian.Tests.TestHelpers.LiveRunOrderAuthority(accountId),
                strategyRunAuthority: await LivePromotionAuthorityAsync(repository, run.RunId));
            await oms.StartAsync();
            await using var engine = CreateEngine(repository, hub, cache, oms,
                options: new LiveTradingEngineOptions { AllowLiveRuns = true }, brokerageConfiguration: brokerage);

            (await engine.ResumePendingRunsAsync()).Should().Be(1);
            await PublishTradesUntilAsync(hub, cache, "AAPL", 101m, () => provider.Called.Task.IsCompleted);
            (await provider.Called.Task.WaitAsync(WaitBudget)).Should().Be(accountId);

            if (authorized)
            {
                await WaitUntilAsync(() => !gateway.Requests.IsEmpty);
                var dispatched = gateway.Requests.Should().ContainSingle().Subject;
                dispatched.FundAccountId.Should().Be(accountId);
                dispatched.Metadata!["runId"].Should().Be(run.RunId);
            }
            else
            {
                await WaitUntilAsync(() => oms.GetCompletedOrders().Count > 0);
                oms.GetCompletedOrders().Should().ContainSingle()
                    .Which.Status.Should().Be(ExecutionSdk.OrderStatus.Rejected);
                gateway.Requests.Should().BeEmpty("a run with readiness for a different account cannot dispatch");
            }

            await engine.StopRunAsync(run.RunId);
            if (authorized)
            {
                var audit = await auditTrail.GetAllAsync();
                audit.Should().ContainSingle(entry => entry.Action == "OrderSubmitted" && entry.RunId == run.RunId)
                    .Which.Metadata!["liveReadinessEvidenceReference"].Should()
                    .Be("live-readiness:AUDIT-LIVE-001;snapshot:snapshot-live-001");
            }
            var retained = await repository.GetRunByIdAsync(run.RunId);
            retained!.FundAccountId.Should().Be(accountId);
            retained.LastLifecycleEvent.Should().Be(StrategyRunLifecycleEventType.Completed);
            retained.InputHashSha256.Should().Be(StrategyRunEntry.ComputeAccountBoundInputHash(retained));
        }
        finally
        {
            if (Directory.Exists(dataRoot))
            {
                Directory.Delete(dataRoot, recursive: true);
            }
        }
    }

    // ---- Full trading loop ----

    [Fact]
    public async Task TryLaunchAsync_PaperRun_DrivesFeedIntoStrategyAndRoutesOrders()
    {
        var repository = new InMemoryRunRepository();
        var hub = new LiveMarketEventHub();
        var cache = new LiveMarketDataCache();
        var orderManager = new RecordingOrderManager(fillPrice: 101.5m);
        await using var engine = CreateEngine(repository, hub, cache, orderManager);

        var run = CreatePaperRun(
            strategyId: BuyAndHoldLiveStrategy.CatalogId,
            parameters: new Dictionary<string, string> { ["symbols"] = "AAPL", ["quantity"] = "5" });
        await repository.RecordRunAsync(run);

        var launch = await engine.TryLaunchAsync(run);

        launch.Launched.Should().BeTrue(launch.Reason);
        engine.ActiveRunIds.Should().Contain(run.RunId);

        await PublishTradesUntilAsync(hub, cache, "AAPL", 101.5m, () => !orderManager.Requests.IsEmpty);

        orderManager.Requests.Should().NotBeEmpty("the strategy should have placed an order from the live feed");
        var request = orderManager.Requests.First();
        request.Symbol.Should().Be("AAPL");
        request.Side.Should().Be(ExecutionSdk.OrderSide.Buy);
        request.Quantity.Should().Be(5m);
        request.StrategyId.Should().Be(BuyAndHoldLiveStrategy.CatalogId);
        request.ClientOrderId.Should().StartWith($"mlt-{run.RunId}-",
            "engine orders must carry the run identity so fills route back to the owning session");

        var stopped = await engine.StopRunAsync(run.RunId);

        stopped.Should().BeTrue();
        var recorded = await ((IStrategyRepository)repository).GetRunByIdAsync(run.RunId);
        recorded.Should().NotBeNull();
        recorded!.EndedAt.Should().NotBeNull("stopping a run must record its terminal state");
        recorded.LastLifecycleEvent.Should().Be(StrategyRunLifecycleEventType.Completed);
        recorded.Metrics.Should().NotBeNull("completed live runs must retain summary metrics for promotion evaluation");
        recorded.Metrics!.Metrics.TotalTrades.Should().Be(0, "entry fills do not establish completed trade outcomes");
        recorded.Metrics.Fills.Should().ContainSingle(fill => fill.Symbol == "AAPL" && fill.FilledQuantity == 5)
            .Which.ObservedCosts.Should().Be(new ObservedFillCostEvidence(507.50m, false));
        double.IsNaN(recorded.Metrics.Metrics.WinRate).Should().BeTrue();
        double.IsNaN(recorded.Metrics.Metrics.ProfitFactor).Should().BeTrue();
        recorded.Metrics.EngineMetadata!.ResultKind.Should().Be(BacktestResultKinds.SummaryOnly);
    }

    [Fact]
    public async Task Scenario_FractionalBrokerFill_FailsRunClosedWithoutTruncatingQuantity()
    {
        var repository = new InMemoryRunRepository();
        var hub = new LiveMarketEventHub();
        var cache = new LiveMarketDataCache();
        var executionGateway = new ControllableExecutionGateway();
        await using var oms = new OrderManagementSystem(
            executionGateway,
            NullLogger<OrderManagementSystem>.Instance);
        await oms.StartAsync();
        await using var engine = CreateEngine(repository, hub, cache, oms);
        var run = CreatePaperRun(
            strategyId: BuyAndHoldLiveStrategy.CatalogId,
            parameters: new Dictionary<string, string> { ["symbols"] = "AAPL", ["quantity"] = "1" });
        await repository.RecordRunAsync(run);

        (await engine.TryLaunchAsync(run)).Launched.Should().BeTrue();
        await PublishTradesUntilAsync(
            hub,
            cache,
            "AAPL",
            101.5m,
            () => !executionGateway.Requests.IsEmpty);
        var request = executionGateway.Requests.Should().ContainSingle().Subject;

        await executionGateway.PublishAsync(new ExecutionSdk.ExecutionReport
        {
            OrderId = request.ClientOrderId!,
            ClientOrderId = request.ClientOrderId,
            ReportType = ExecutionSdk.ExecutionReportType.PartialFill,
            Symbol = request.Symbol,
            Side = request.Side,
            OrderStatus = ExecutionSdk.OrderStatus.PartiallyFilled,
            OrderQuantity = request.Quantity,
            FilledQuantity = 0.5m,
            FillPrice = 101.5m,
            Commission = 0m,
            Timestamp = DateTimeOffset.UtcNow
        });

        var failed = await repository.FailedRun.Task.WaitAsync(WaitBudget);
        failed.RunId.Should().Be(run.RunId);
        failed.TerminalStatus.Should().Be(Meridian.Contracts.Workstation.StrategyRunStatus.Failed);
        failed.ExceptionMessage.Should().Contain("fractional quantity");
        failed.Metrics.Should().BeNull(
            "a 0.5-unit broker fill must never be recorded as a silently truncated zero-unit strategy fill");
    }

    [Fact]
    public async Task EngineShutdown_LeavesRunOpenForResume()
    {
        var repository = new InMemoryRunRepository();
        var hub = new LiveMarketEventHub();
        var cache = new LiveMarketDataCache();
        var orderManager = new RecordingOrderManager(fillPrice: 50m);
        var engine = CreateEngine(repository, hub, cache, orderManager);

        var run = CreatePaperRun(
            strategyId: BuyAndHoldLiveStrategy.CatalogId,
            parameters: new Dictionary<string, string> { ["symbols"] = "MSFT" });
        await repository.RecordRunAsync(run);
        (await engine.TryLaunchAsync(run)).Launched.Should().BeTrue();

        await engine.DisposeAsync();

        var recorded = await ((IStrategyRepository)repository).GetRunByIdAsync(run.RunId);
        recorded!.EndedAt.Should().BeNull("host shutdown must leave the run open so a restarted engine resumes it");
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(false, StrategyRunStatus.Running)]
    [InlineData(false, StrategyRunStatus.Pending)]
    [InlineData(true, null)]
    public async Task StopBeforeActivation_CancelsStartupWithoutInvokingCleanup(bool operatorStop, StrategyRunStatus? retainedStatus)
    {
        using var history = new RunHistoryFixture();
        var repository = new StrategyRunStore(history.Store);
        var strategy = new BeforeActivationLiveStrategy();
        var catalog = new LiveStrategyCatalog().Register(strategy.StrategyId, _ => strategy);
        await using var engine = CreateEngine(repository, new LiveMarketEventHub(),
            new LiveMarketDataCache(), new RecordingOrderManager(50m), catalog);
        var run = CreatePaperRun(strategy.StrategyId, new Dictionary<string, string> { ["symbols"] = "MSFT" }) with
        {
            TerminalStatus = retainedStatus
        };
        await repository.RecordRunAsync(run);
        (await engine.TryLaunchAsync(run)).Launched.Should().BeTrue();
        await strategy.StartEntered.Task.WaitAsync(WaitBudget);

        var stop = operatorStop ? engine.StopRunWithOutcomeAsync(run.RunId) : null;
        Task shutdown = stop is null ? engine.DisposeAsync().AsTask() : stop;
        try
        {
            await strategy.StartCancelled.Task.WaitAsync(WaitBudget);
        }
        finally
        {
            strategy.ReleaseStart.TrySetResult();
        }
        await shutdown.WaitAsync(WaitBudget);

        var recorded = await new StrategyRunStore(history.Store).GetRunByIdAsync(run.RunId);
        recorded.Should().NotBeNull();
        if (operatorStop)
        {
            (await stop!)!.State.Should().Be(OperationTerminalState.Succeeded);
            recorded!.LastLifecycleEvent.Should().Be(StrategyRunLifecycleEventType.Completed);
            recorded.TerminalStatus.Should().Be(StrategyRunStatus.Stopped);
            recorded.EndedAt.Should().NotBeNull();
            recorded.Metrics.Should().NotBeNull();
            recorded.LifecycleFacts.Should().BeEmpty("the strategy never entered a state that emits stopped facts");
            var events = await history.Store.ReadAsync(new OperationalCaseHistoryQuery { CaseId = $"strategy-run:{run.RunId}" });
            events.Select(record => record.EventType).Should().ContainInOrder("StartRequested", "StopRequested", "Completed");
        }
        else
        {
            recorded!.EndedAt.Should().BeNull("host cancellation before activation must leave the run resumable");
            recorded.LastLifecycleEvent.Should().Be(StrategyRunLifecycleEventType.StartRequested);

            var resumedStrategy = new BuyAndHoldLiveStrategy(strategy.StrategyId);
            var resumedCatalog = new LiveStrategyCatalog().Register(strategy.StrategyId, _ => resumedStrategy);
            var resumedFeed = new LiveMarketEventHub();
            await using var resumedEngine = CreateEngine(new StrategyRunStore(history.Store), resumedFeed,
                new LiveMarketDataCache(), new RecordingOrderManager(50m), resumedCatalog);
            (await resumedEngine.ResumePendingRunsAsync()).Should().Be(1);
            await WaitUntilAsync(() => resumedFeed.ActiveSubscriptionCount == 1 || !resumedEngine.ActiveRunIds.Contains(run.RunId));
            var resumed = await new StrategyRunStore(history.Store).GetRunByIdAsync(run.RunId);
            resumed!.ExceptionMessage.Should().BeNull();
            resumedFeed.ActiveSubscriptionCount.Should().Be(1);
            resumedEngine.ActiveRunIds.Should().Contain(run.RunId);
            (await resumedEngine.StopRunWithOutcomeAsync(run.RunId))!.State.Should().Be(OperationTerminalState.Succeeded);
            var events = await history.Store.ReadAsync(new OperationalCaseHistoryQuery { CaseId = $"strategy-run:{run.RunId}" });
            events.Should().ContainSingle(record => record.EventType == "StartRequested",
                "the resumed session must join the retained activation intent");
        }
        recorded!.ExceptionMessage.Should().BeNull();
        strategy.Status.Should().Be(StrategyStatus.Registered);
        strategy.FinishedCalls.Should().Be(0);
        strategy.StopCalls.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EngineShutdown_CancellingPartialStartup_RetainsCleanupOutcome(bool cleanupFails)
    {
        using var history = new RunHistoryFixture();
        var repository = new StrategyRunStore(history.Store);
        var strategy = new CancellingWarmupLiveStrategy(cleanupFails);
        var catalog = new LiveStrategyCatalog().Register(strategy.StrategyId, _ => strategy);
        await using var engine = CreateEngine(repository, new LiveMarketEventHub(),
            new LiveMarketDataCache(), new RecordingOrderManager(50m), catalog);
        var run = CreatePaperRun(strategy.StrategyId, new Dictionary<string, string> { ["symbols"] = "MSFT" });
        await repository.RecordRunAsync(run);
        (await engine.TryLaunchAsync(run)).Launched.Should().BeTrue();
        await strategy.WarmupEntered.Task.WaitAsync(WaitBudget);

        await engine.DisposeAsync().AsTask().WaitAsync(WaitBudget);

        var retained = await new StrategyRunStore(history.Store).GetRunByIdAsync(run.RunId);
        strategy.StopCalls.Should().Be(1);
        var events = await history.Store.ReadAsync(new OperationalCaseHistoryQuery
        {
            CaseId = $"strategy-run:{run.RunId}"
        });
        events.Should().NotContain(record => record.EventType == "EvidencePersistenceFailed",
            "cancelling warmup must retain its actual cleanup outcome without a fabricated persistence failure");
        if (cleanupFails)
        {
            retained!.LastLifecycleEvent.Should().Be(StrategyRunLifecycleEventType.Failed);
            retained.TerminalStatus.Should().Be(StrategyRunStatus.Failed);
            retained.EndedAt.Should().NotBeNull();
            retained.ExceptionMessage.Should().Contain("partial startup cleanup failed");
            strategy.Status.Should().Be(StrategyStatus.Faulted);
            return;
        }

        retained!.LastLifecycleEvent.Should().Be(StrategyRunLifecycleEventType.Suspended);
        retained.TerminalStatus.Should().BeNull();
        retained.EndedAt.Should().BeNull();
        retained.ExceptionMessage.Should().BeNull();
        strategy.Status.Should().Be(StrategyStatus.Stopped);
        events.Select(record => record.EventType).Should().ContainInOrder("StartRequested", "Suspended");

        var resumedStore = new StrategyRunStore(history.Store);
        var resumedStrategy = new BuyAndHoldLiveStrategy(strategy.StrategyId);
        await using var resumedEngine = CreateEngine(resumedStore, new LiveMarketEventHub(),
            new LiveMarketDataCache(), new RecordingOrderManager(50m),
            new LiveStrategyCatalog().Register(strategy.StrategyId, _ => resumedStrategy));
        (await resumedEngine.ResumePendingRunsAsync()).Should().Be(1);
        await WaitForLifecycleAsync(resumedStore, run.RunId, StrategyRunLifecycleEventType.Recovered);
        (await resumedStore.GetRunByIdAsync(run.RunId))!.ParameterSet.Should().BeEquivalentTo(run.ParameterSet);
        (await resumedEngine.StopRunWithOutcomeAsync(run.RunId))!.State.Should().Be(OperationTerminalState.Succeeded);
    }

    [Fact]
    public async Task SynchronousFallback_BurstBeyondInboxCapacity_DoesNotSelfDeadlock()
    {
        const int orderCount = 8;
        var repository = new InMemoryRunRepository();
        var hub = new LiveMarketEventHub();
        var cache = new LiveMarketDataCache();
        var orderManager = new RecordingOrderManager(fillPrice: 42m);
        var catalog = new LiveStrategyCatalog()
            .Register(BurstOrderLiveStrategy.CatalogId, context =>
                new BurstOrderLiveStrategy(context.StrategyId, orderCount));
        await using var engine = CreateEngine(
            repository,
            hub,
            cache,
            orderManager,
            catalog,
            new LiveTradingEngineOptions { FillReportQueueCapacity = 1 });
        var run = CreatePaperRun(
            BurstOrderLiveStrategy.CatalogId,
            new Dictionary<string, string> { ["symbols"] = "AAPL" });
        await repository.RecordRunAsync(run);

        (await engine.TryLaunchAsync(run)).Launched.Should().BeTrue();
        await PublishTradesUntilAsync(
            hub,
            cache,
            "AAPL",
            42m,
            () => orderManager.Requests.Count == orderCount);

        orderManager.Requests.Should().HaveCount(orderCount,
            "synchronous fills are processed inline on the sole event loop rather than written to its own full inbox");
        (await engine.StopRunAsync(run.RunId)).Should().BeTrue();
        var recorded = await ((IStrategyRepository)repository).GetRunByIdAsync(run.RunId);
        recorded!.Metrics!.Fills.Should().HaveCount(orderCount,
            "every admitted synchronous fill must be retained before the run stops");
        recorded.Metrics.Fills.Select(fill => fill.OrderId).Should().OnlyHaveUniqueItems();
        recorded.Metrics.Metrics.TotalTrades.Should().Be(0, "entry fills do not establish completed trade outcomes");
        double.IsNaN(recorded.Metrics.Metrics.WinRate).Should().BeTrue();
        double.IsNaN(recorded.Metrics.Metrics.ProfitFactor).Should().BeTrue();
        recorded.Metrics.EngineMetadata!.ResultKind.Should().Be(BacktestResultKinds.SummaryOnly);
    }

    [Fact]
    public async Task LateFillForRetiredRun_FailsThatRunAndPumpContinuesForAnotherRun()
    {
        var repository = new InMemoryRunRepository();
        var hub = new LiveMarketEventHub();
        var cache = new LiveMarketDataCache();
        var gateway = new ControllableExecutionGateway();
        var retiredStrategy = new RecordingOrderLiveStrategy("retired-run-strategy");
        var healthyStrategy = new RecordingOrderLiveStrategy("healthy-run-strategy");
        var catalog = new LiveStrategyCatalog()
            .Register(retiredStrategy.StrategyId, _ => retiredStrategy)
            .Register(healthyStrategy.StrategyId, _ => healthyStrategy);
        await using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance);
        await oms.StartAsync();
        await using var engine = CreateEngine(repository, hub, cache, oms, catalog);
        var retiredRun = CreatePaperRun(
            retiredStrategy.StrategyId,
            new Dictionary<string, string> { ["symbols"] = "AAPL" });
        var healthyRun = CreatePaperRun(
            healthyStrategy.StrategyId,
            new Dictionary<string, string> { ["symbols"] = "MSFT" });
        await repository.RecordRunAsync(retiredRun);
        await repository.RecordRunAsync(healthyRun);

        (await engine.TryLaunchAsync(retiredRun)).Launched.Should().BeTrue();
        (await engine.TryLaunchAsync(healthyRun)).Launched.Should().BeTrue();
        await PublishTradesUntilAsync(hub, cache, "AAPL", 100m, () =>
            gateway.Requests.Any(request => request.ClientOrderId!.StartsWith(
                BuildRunOrderPrefix(retiredRun.RunId),
                StringComparison.Ordinal)));
        await PublishTradesUntilAsync(hub, cache, "MSFT", 200m, () =>
            gateway.Requests.Any(request => request.ClientOrderId!.StartsWith(
                BuildRunOrderPrefix(healthyRun.RunId),
                StringComparison.Ordinal)));
        var retiredRequest = FindRequest(gateway, retiredRun.RunId);
        var healthyRequest = FindRequest(gateway, healthyRun.RunId);

        (await engine.StopRunAsync(retiredRun.RunId)).Should().BeTrue();
        await WaitUntilAsync(() => !engine.ActiveRunIds.Contains(retiredRun.RunId));

        await gateway.PublishAsync(BuildFill(retiredRequest));
        await gateway.PublishAsync(BuildFill(healthyRequest));

        var failed = await repository.FailedRun.Task.WaitAsync(WaitBudget);
        failed.RunId.Should().Be(retiredRun.RunId);
        failed.ExceptionMessage.Should().Contain(retiredRequest.ClientOrderId);
        var healthyFill = await healthyStrategy.FillReceived.Task.WaitAsync(WaitBudget);
        healthyFill.Symbol.Should().Be("MSFT",
            "a retired run's late fill must not terminate the sole pump for other runs");
    }

    [Fact]
    public async Task SaturatedRunInbox_DoesNotBlockFillDeliveryToAnotherRun()
    {
        const int blockedOrderCount = 5;
        var repository = new InMemoryRunRepository();
        var hub = new LiveMarketEventHub();
        var cache = new LiveMarketDataCache();
        var gateway = new ControllableExecutionGateway();
        var blockedStrategy = new BlockingFillLiveStrategy("blocked-run-strategy", blockedOrderCount);
        var healthyStrategy = new RecordingOrderLiveStrategy("isolated-run-strategy");
        var catalog = new LiveStrategyCatalog()
            .Register(blockedStrategy.StrategyId, _ => blockedStrategy)
            .Register(healthyStrategy.StrategyId, _ => healthyStrategy);
        await using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance);
        await oms.StartAsync();
        await using var engine = CreateEngine(
            repository,
            hub,
            cache,
            oms,
            catalog,
            new LiveTradingEngineOptions { FillReportQueueCapacity = 1 });
        var blockedRun = CreatePaperRun(
            blockedStrategy.StrategyId,
            new Dictionary<string, string> { ["symbols"] = "AAPL" });
        var healthyRun = CreatePaperRun(
            healthyStrategy.StrategyId,
            new Dictionary<string, string> { ["symbols"] = "MSFT" });
        await repository.RecordRunAsync(blockedRun);
        await repository.RecordRunAsync(healthyRun);

        (await engine.TryLaunchAsync(blockedRun)).Launched.Should().BeTrue();
        (await engine.TryLaunchAsync(healthyRun)).Launched.Should().BeTrue();
        await PublishTradesUntilAsync(hub, cache, "AAPL", 100m, () =>
            gateway.Requests.Count(request => request.ClientOrderId!.StartsWith(
                BuildRunOrderPrefix(blockedRun.RunId),
                StringComparison.Ordinal)) == blockedOrderCount);
        await PublishTradesUntilAsync(hub, cache, "MSFT", 200m, () =>
            gateway.Requests.Any(request => request.ClientOrderId!.StartsWith(
                BuildRunOrderPrefix(healthyRun.RunId),
                StringComparison.Ordinal)));
        var blockedRequests = gateway.Requests
            .Where(request => request.ClientOrderId!.StartsWith(
                BuildRunOrderPrefix(blockedRun.RunId),
                StringComparison.Ordinal))
            .ToArray();
        var healthyRequest = FindRequest(gateway, healthyRun.RunId);

        try
        {
            await gateway.PublishAsync(BuildFill(blockedRequests[0]));
            await blockedStrategy.FillHandlerEntered.Task.WaitAsync(WaitBudget);
            foreach (var request in blockedRequests.Skip(1))
            {
                await gateway.PublishAsync(BuildFill(request));
            }
            await gateway.PublishAsync(BuildFill(healthyRequest));

            var healthyFill = await healthyStrategy.FillReceived.Task.WaitAsync(WaitBudget);
            healthyFill.Symbol.Should().Be("MSFT",
                "the sole OMS pump must continue while another run's event loop and inbox are saturated");
            (await repository.FailedRun.Task.WaitAsync(WaitBudget)).RunId.Should().Be(blockedRun.RunId);
        }
        finally
        {
            blockedStrategy.Release();
        }
    }

    [Fact]
    public async Task EngineShutdown_DrainsDequeuedOmsFillIntoSessionBeforeClosingIt()
    {
        var repository = new InMemoryRunRepository();
        var hub = new LiveMarketEventHub();
        var cache = new LiveMarketDataCache();
        var gateway = new ControllableExecutionGateway();
        var handoff = new BlockingTradeEventPublisher();
        var strategy = new RecordingOrderLiveStrategy("shutdown-drain-strategy");
        var catalog = new LiveStrategyCatalog().Register(strategy.StrategyId, _ => strategy);
        await using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance,
            tradeEventPublisher: handoff);
        await oms.StartAsync();
        await using var engine = CreateEngine(repository, hub, cache, oms, catalog);
        var run = CreatePaperRun(
            strategy.StrategyId,
            new Dictionary<string, string> { ["symbols"] = "AAPL" });
        await repository.RecordRunAsync(run);

        (await engine.TryLaunchAsync(run)).Launched.Should().BeTrue();
        await PublishTradesUntilAsync(hub, cache, "AAPL", 100m, () => !gateway.Requests.IsEmpty);
        var request = FindRequest(gateway, run.RunId);

        try
        {
            await gateway.PublishAsync(BuildFill(request));
            await handoff.Entered.Task.WaitAsync(WaitBudget);

            var shutdown = engine.DisposeAsync().AsTask();
            shutdown.IsCompleted.Should().BeFalse(
                "the engine must keep its session and report workers alive while a dequeued OMS fill is in flight");

            handoff.Release();
            await shutdown.WaitAsync(WaitBudget);

            var delivered = await strategy.FillReceived.Task.WaitAsync(WaitBudget);
            delivered.Symbol.Should().Be("AAPL");
        }
        finally
        {
            handoff.Release();
        }
    }

    [Fact]
    public async Task TryLaunchAsync_RacingDispose_CannotCommitRunAfterAdmissionCloses()
    {
        var repository = new InMemoryRunRepository();
        var catalog = new BlockingLiveStrategyCatalog();
        var engine = CreateEngine(
            repository,
            new LiveMarketEventHub(),
            new LiveMarketDataCache(),
            new RecordingOrderManager(10m),
            catalog);
        var run = CreatePaperRun(
            BuyAndHoldLiveStrategy.CatalogId,
            new Dictionary<string, string> { ["symbols"] = "AAPL" });
        await repository.RecordRunAsync(run);

        var launch = Task.Run(() => engine.TryLaunchAsync(run));
        await catalog.Entered.Task.WaitAsync(WaitBudget);
        var shutdown = engine.DisposeAsync().AsTask();

        catalog.Release();

        var launchResult = await launch.WaitAsync(WaitBudget);
        await shutdown.WaitAsync(WaitBudget);
        launchResult.Launched.Should().BeFalse();
        engine.ActiveRunIds.Should().BeEmpty(
            "a launch that had not committed when shutdown closed admission must not escape the shutdown snapshot");
    }

    [Fact]
    public async Task HostedStopAsync_CancellationLeavesOwnedCleanupRunningAndObserved()
    {
        var repository = new InMemoryRunRepository();
        var catalog = new BlockingLiveStrategyCatalog();
        var engine = CreateEngine(
            repository,
            new LiveMarketEventHub(),
            new LiveMarketDataCache(),
            new RecordingOrderManager(10m),
            catalog);
        var hosted = new global::Meridian.LiveTradingEngineHostedService(
            engine,
            NullLogger<global::Meridian.LiveTradingEngineHostedService>.Instance);
        var run = CreatePaperRun(
            BuyAndHoldLiveStrategy.CatalogId,
            new Dictionary<string, string> { ["symbols"] = "AAPL" });
        await repository.RecordRunAsync(run);
        var launch = Task.Run(() => engine.TryLaunchAsync(run));
        await catalog.Entered.Task.WaitAsync(WaitBudget);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        try
        {
            Func<Task> stop = () => hosted.StopAsync(cancelled.Token);
            await stop.Should().ThrowAsync<OperationCanceledException>();
        }
        finally
        {
            catalog.Release();
        }

        (await launch.WaitAsync(WaitBudget)).Launched.Should().BeFalse();
        await hosted.StopAsync(CancellationToken.None).WaitAsync(WaitBudget);
        engine.ActiveRunIds.Should().BeEmpty();
    }

    [Fact]
    public async Task Scenario_MarketFeedTermination_CompletesRunAndRemovesItFromEngine()
    {
        var repository = new InMemoryRunRepository();
        await using var engine = CreateEngine(
            repository,
            new CompletedMarketEventFeed(),
            new LiveMarketDataCache(),
            new RecordingOrderManager(50m));
        var run = CreatePaperRun(
            BuyAndHoldLiveStrategy.CatalogId,
            new Dictionary<string, string> { ["symbols"] = "MSFT" });
        await repository.RecordRunAsync(run);

        var launch = await engine.TryLaunchAsync(run);
        var completed = await repository.CompletedRun.Task.WaitAsync(WaitBudget);

        launch.Launched.Should().BeTrue(launch.Reason);
        completed.RunId.Should().Be(run.RunId);
        completed.EndedAt.Should().NotBeNull("a completed market feed must finalize the live run");
        completed.LastLifecycleEvent.Should().Be(StrategyRunLifecycleEventType.Completed);
        await WaitUntilAsync(() => !engine.ActiveRunIds.Contains(run.RunId));
    }

    // ---- Launch gating ----

    [Theory]
    [InlineData(null)]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task TryLaunchAsync_LiveRunWithoutAccount_DefersBeforeOrderDispatch(string? accountId)
    {
        var repository = new InMemoryRunRepository();
        var manager = new RecordingOrderManager(10m);
        await using var engine = CreateEngine(repository, new LiveMarketEventHub(), new LiveMarketDataCache(), manager,
            options: new LiveTradingEngineOptions { AllowLiveRuns = true },
            brokerageConfiguration: CreateLiveBrokerageConfiguration());
        var run = CreatePaperRun(BuyAndHoldLiveStrategy.CatalogId,
            new Dictionary<string, string> { ["symbols"] = "AAPL", ["fundAccountId"] = Guid.NewGuid().ToString() }) with
        {
            RunType = RunType.Live,
            FundAccountId = accountId is null ? null : Guid.Parse(accountId)
        };

        var result = await engine.TryLaunchAsync(run);

        result.Launched.Should().BeFalse();
        result.Reason.Should().Contain("retained fund account");
        manager.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task TryLaunchAsync_UnknownStrategy_DefersWithCatalogGuidance()
    {
        var repository = new InMemoryRunRepository();
        await using var engine = CreateEngine(repository, new LiveMarketEventHub(), new LiveMarketDataCache(), new RecordingOrderManager(10m));
        var run = CreatePaperRun("no-such-strategy", new Dictionary<string, string> { ["symbols"] = "AAPL" });

        var launch = await engine.TryLaunchAsync(run);

        launch.Launched.Should().BeFalse();
        launch.Reason.Should().Contain("No live strategy implementation is registered");
        launch.Reason.Should().Contain(BuyAndHoldLiveStrategy.CatalogId);
        engine.ActiveRunIds.Should().BeEmpty();
    }

    [Fact]
    public async Task TryLaunchAsync_UnknownStrategy_RecordsTheDeferralOnTheRunItself()
    {
        // #2726 requires catalog-resolution failure to be a visible workflow state, not only an
        // audit row. The sibling test above proves the *caller* is told; this proves the operator
        // is, which is the part that was missing: the deferral reached an execution-audit row that
        // nothing reads and a log line, so a promoted run sat looking promoted and never ran.
        //
        // CreateEngine registers no ExecutionAuditTrailService, which is the point — RecordAuditAsync
        // no-ops entirely without one, so before this change this scenario retained nothing at all.
        var repository = new InMemoryRunRepository();
        await using var engine = CreateEngine(repository, new LiveMarketEventHub(), new LiveMarketDataCache(), new RecordingOrderManager(10m));
        var run = CreatePaperRun("no-such-strategy", new Dictionary<string, string> { ["symbols"] = "AAPL" });

        var launch = await engine.TryLaunchAsync(run);

        launch.Launched.Should().BeFalse();

        var retained = await ((IStrategyRepository)repository).GetRunByIdAsync(run.RunId);
        retained.Should().NotBeNull("a deferred activation must reach the run an operator reads");
        retained!.LastLifecycleEvent.Should().Be(StrategyRunLifecycleEventType.ActivationDeferred);
        retained.Reason.Should().Contain(
            "No live strategy implementation is registered",
            "the visible state must carry why it was deferred, not just that it was");

        // Deferral is not failure: the run stays intact so a later attempt can activate it once a
        // live strategy source resolves it. Pinning this keeps a future change from folding the
        // state into StartFailed, which would read to an operator as work already lost.
        retained.LastLifecycleEvent.Should().NotBe(StrategyRunLifecycleEventType.StartFailed);
        retained.EndedAt.Should().BeNull();
        retained.ExceptionType.Should().BeNull();
    }

    [Fact]
    public async Task TryLaunchAsync_LiveRun_IsDeferredUntilLiveExecutionIsEnabled()
    {
        var repository = new InMemoryRunRepository();
        await using var engine = CreateEngine(repository, new LiveMarketEventHub(), new LiveMarketDataCache(), new RecordingOrderManager(10m));
        var run = CreatePaperRun(
            BuyAndHoldLiveStrategy.CatalogId,
            new Dictionary<string, string> { ["symbols"] = "AAPL" }) with
        {
            RunType = RunType.Live,
            Engine = "BrokerLive"
        };

        var launch = await engine.TryLaunchAsync(run);

        launch.Launched.Should().BeFalse();
        launch.Reason.Should().Contain("AllowLiveRuns");
        engine.ActiveRunIds.Should().BeEmpty();
    }

    [Fact]
    public async Task TryLaunchAsync_WithoutUniverse_Defers()
    {
        var repository = new InMemoryRunRepository();
        await using var engine = CreateEngine(repository, new LiveMarketEventHub(), new LiveMarketDataCache(), new RecordingOrderManager(10m));
        var run = CreatePaperRun(BuyAndHoldLiveStrategy.CatalogId, parameters: null);

        var launch = await engine.TryLaunchAsync(run);

        launch.Launched.Should().BeFalse();
        launch.Reason.Should().Contain("symbols");
    }

    // ---- Startup resume sweep ----

    [Fact]
    public async Task ResumePendingRunsAsync_ActivatesOpenRunsAndSkipsFinishedOnes()
    {
        var repository = new InMemoryRunRepository();
        await using var engine = CreateEngine(repository, new LiveMarketEventHub(), new LiveMarketDataCache(), new RecordingOrderManager(10m));

        var openRun = CreatePaperRun(
            BuyAndHoldLiveStrategy.CatalogId,
            new Dictionary<string, string> { ["symbols"] = "AAPL" });
        var finishedRun = CreatePaperRun(
            BuyAndHoldLiveStrategy.CatalogId,
            new Dictionary<string, string> { ["symbols"] = "MSFT" }) with
        {
            EndedAt = DateTimeOffset.UtcNow
        };
        var backtestRun = StrategyRunEntry.Start("s1", "Strategy One", RunType.Backtest);
        await repository.RecordRunAsync(openRun);
        await repository.RecordRunAsync(finishedRun);
        await repository.RecordRunAsync(backtestRun);

        var resumed = await engine.ResumePendingRunsAsync();

        resumed.Should().Be(1);
        engine.ActiveRunIds.Should().BeEquivalentTo([openRun.RunId]);
    }

    // ---- Promotion integration ----

    [Fact]
    public async Task DurablePromotion_ActivatesShutsDownAndRecoversWithoutDuplicateStart()
    {
        var dataRoot = Path.Combine(Path.GetTempPath(), "meridian-live-lifecycle", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new StrategyRunStore(new FileOperationalCaseHistoryStore(dataRoot));
            var hub = new LiveMarketEventHub();
            var cache = new LiveMarketDataCache();
            var orders = new RecordingOrderManager(100m);
            var source = StrategyRunEntry.StartWithEvidence(
                BuyAndHoldLiveStrategy.CatalogId, "Buy and hold", RunType.Backtest, "durable-promotion-source",
                engine: "MeridianNative",
                parameterSet: new Dictionary<string, string> { ["symbols"] = "AAPL", ["quantity"] = "7" },
                retainedEvidenceReferences: [CanonicalPromotionVaultReference]).Complete(BuildPassingResult());
            var artifacts = new StrategyArtifactRegistry(dataRoot);
            source = source.WithStrategyArtifact(await RetainCodeArtifactAsync(artifacts, source, typeof(BuyAndHoldLiveStrategy)));
            await store.RecordRunAsync(source);
            string promotedId;
            await using (var engine = CreateEngine(store, hub, cache, orders, artifacts: artifacts))
            {
                var service = new PromotionService(store, new BacktestToLivePromoter(),
                    new InMemoryPromotionRecordStore(), NullLogger<PromotionService>.Instance, runLauncher: engine);
                var checklist = PromotionApprovalChecklist.CreateRequiredFor(RunType.Paper);
                var result = await service.ApproveAsync(new PromotionApprovalRequest(source.RunId,
                    ApprovedBy: "ops", ApprovalReason: "Ready for paper.",
                    ApprovalChecklist: checklist,
                    EvidenceReferences: checklist.Select(item => $"{item}:{CanonicalPromotionVaultReference}").ToArray()));
                result.Success.Should().BeTrue(result.Reason);
                promotedId = result.NewRunId!;
                await WaitForLifecycleAsync(store, promotedId, StrategyRunLifecycleEventType.Activated);
                await PublishTradesUntilAsync(hub, cache, "AAPL", 100m, () => !orders.Requests.IsEmpty);
                orders.Requests.First().Quantity.Should().Be(7);
            }

            var restartedStore = new StrategyRunStore(new FileOperationalCaseHistoryStore(dataRoot));
            var suspended = (await restartedStore.GetRunByIdAsync(promotedId))!;
            suspended.LastLifecycleEvent.Should().Be(StrategyRunLifecycleEventType.Suspended);
            suspended.EndedAt.Should().BeNull();
            suspended.ParentRunId.Should().Be(source.RunId);
            var restartedHub = new LiveMarketEventHub();
            var restartedCache = new LiveMarketDataCache();
            var restartedOrders = new RecordingOrderManager(101m);
            await using (var engine = CreateEngine(restartedStore, restartedHub, restartedCache, restartedOrders, artifacts: artifacts))
            {
                (await engine.ResumePendingRunsAsync()).Should().Be(1);
                await WaitForLifecycleAsync(restartedStore, promotedId, StrategyRunLifecycleEventType.Recovered);
                await PublishTradesUntilAsync(restartedHub, restartedCache, "AAPL", 101m, () => !restartedOrders.Requests.IsEmpty);
                (await engine.StopRunAsync(promotedId)).Should().BeTrue();
            }

            var completed = (await new StrategyRunStore(new FileOperationalCaseHistoryStore(dataRoot))
                .GetRunByIdAsync(promotedId))!;
            completed.LastLifecycleEvent.Should().Be(StrategyRunLifecycleEventType.Completed);
            completed.TerminalStatus.Should().Be(StrategyRunStatus.Stopped);
            completed.Metrics!.Metrics.Xirr.Should().Be(double.NaN);
            completed.ParameterSet.Should().BeEquivalentTo(source.ParameterSet);
            completed.ParentRunId.Should().Be(source.RunId);
        }
        finally
        {
            if (Directory.Exists(dataRoot))
                Directory.Delete(dataRoot, recursive: true);
        }
    }

    [Fact]
    public async Task DurableOperatorStop_ConcurrentHostShutdown_RetainsCompletedOutcome()
    {
        var dataRoot = Path.Combine(Path.GetTempPath(), "meridian-stop-shutdown", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new StrategyRunStore(new FileOperationalCaseHistoryStore(dataRoot));
            var strategy = new BlockingStopLiveStrategy("operator-stop-strategy");
            var run = StrategyRunEntry.StartWithEvidence(
                strategy.StrategyId, strategy.Name, RunType.Paper, "operator-stop-run",
                parameterSet: new Dictionary<string, string> { ["symbols"] = "MSFT" });
            await store.RecordRunAsync(run);
            var engine = CreateEngine(
                store, new LiveMarketEventHub(), new LiveMarketDataCache(), new RecordingOrderManager(100m),
                new LiveStrategyCatalog().Register(strategy.StrategyId, _ => strategy));
            try
            {
                (await engine.TryLaunchAsync(run)).Launched.Should().BeTrue();
                await WaitForLifecycleAsync(store, run.RunId, StrategyRunLifecycleEventType.Activated);
                var stop = engine.StopRunAsync(run.RunId);
                await strategy.StopEntered.Task.WaitAsync(WaitBudget);

                // The explicit stop already drained this engine's delivery worker. With no
                // external report pump or pending launch, Dispose synchronously requests host
                // suspension before awaiting this blocked strategy cleanup.
                var shutdown = engine.DisposeAsync().AsTask();
                shutdown.IsCompleted.Should().BeFalse();
                strategy.ReleaseStop.TrySetResult();

                await Task.WhenAll(stop, shutdown).WaitAsync(WaitBudget);
                stop.Result.Should().BeTrue();
                var restarted = new StrategyRunStore(new FileOperationalCaseHistoryStore(dataRoot));
                var completed = (await restarted.GetRunByIdAsync(run.RunId))!;
                completed.LastLifecycleEvent.Should().Be(StrategyRunLifecycleEventType.Completed);
                completed.TerminalStatus.Should().Be(StrategyRunStatus.Stopped);
                completed.EndedAt.Should().NotBeNull("host shutdown cannot downgrade an explicit stop to a recoverable suspension");
            }
            finally
            {
                strategy.ReleaseStop.TrySetResult();
                await engine.DisposeAsync();
            }
        }
        finally
        {
            if (Directory.Exists(dataRoot))
                Directory.Delete(dataRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DurableHostShutdown_OperatorStopDuringSuspensionCommit_CompletesWithoutRepeatingCleanup(
        bool blockSuspensionAppend)
    {
        using var history = new RunHistoryFixture();
        var store = new StrategyRunStore(history.Store);
        var strategy = new ShutdownCleanupProbeStrategy();
        var repository = new ShutdownPersistenceGateRepository(store, blockSuspensionAppend,
            () => strategy.Status == StrategyStatus.Stopped);
        var run = CreatePaperRun(strategy.StrategyId,
            new Dictionary<string, string> { ["symbols"] = "MSFT" });
        await store.RecordRunAsync(run);
        var engine = CreateEngine(repository, new LiveMarketEventHub(), new LiveMarketDataCache(),
            new RecordingOrderManager(100m), new LiveStrategyCatalog().Register(strategy.StrategyId, _ => strategy));
        try
        {
            (await engine.TryLaunchAsync(run)).Launched.Should().BeTrue();
            await WaitForLifecycleAsync(store, run.RunId, StrategyRunLifecycleEventType.Activated);

            var shutdown = engine.DisposeAsync().AsTask();
            await repository.Entered.Task.WaitAsync(WaitBudget);
            strategy.FinishedCalls.Should().Be(1);
            strategy.StopCalls.Should().Be(1);

            // Host cleanup already chose suspension before this operator request. Its final
            // read or append is still pending, so the engine must finish the admitted stop
            // after that execution returns without running strategy cleanup a second time.
            var stop = engine.StopRunWithOutcomeAsync(run.RunId);
            stop.IsCompleted.Should().BeFalse();
            repository.Release.TrySetResult();

            var receipt = await stop.WaitAsync(WaitBudget);
            await shutdown.WaitAsync(WaitBudget);

            receipt.Should().NotBeNull();
            receipt!.State.Should().Be(OperationTerminalState.Succeeded);
            receipt.CorrelationId.Should().Be(run.RunId);
            var retained = (await new StrategyRunStore(history.Store).GetRunByIdAsync(run.RunId))!;
            retained.LastLifecycleEvent.Should().Be(StrategyRunLifecycleEventType.Completed);
            retained.TerminalStatus.Should().Be(StrategyRunStatus.Stopped);
            retained.EndedAt.Should().NotBeNull();
            retained.Metrics.Should().NotBeNull();
            retained.ExceptionMessage.Should().BeNull();
            strategy.FinishedCalls.Should().Be(1);
            strategy.StopCalls.Should().Be(1);
            engine.ActiveRunIds.Should().BeEmpty();
            var events = await history.Store.ReadAsync(new OperationalCaseHistoryQuery
            {
                CaseId = $"strategy-run:{run.RunId}"
            });
            events.Select(record => record.EventType).Should().ContainInOrder(
                "Activated", "Suspended", "StopRequested", "Completed");
            events.Should().ContainSingle(record => record.EventType == "Completed");
        }
        finally
        {
            repository.Release.TrySetResult();
            await engine.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DurablePausedRun_RestoresControlsAndRequiresExplicitResumeWithSameInputsAndLineage(bool resume)
    {
        var dataRoot = Path.Combine(Path.GetTempPath(), "meridian-paused-lifecycle", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new StrategyRunStore(new FileOperationalCaseHistoryStore(dataRoot));
            var fundAccountId = Guid.NewGuid();
            PaperTradingPortfolio CreateOwnedPaperBook() => new([
                new AccountDefinition(fundAccountId.ToString("D"), "Lifecycle paper account",
                    Meridian.Execution.Models.AccountKind.Brokerage, 100_000m)
            ]);
            var run = StrategyRunEntry.StartForFundAccount(
                BuyAndHoldLiveStrategy.CatalogId, "Configured paper", RunType.Paper, fundAccountId, "durable-paused-run",
                parameterSet: new Dictionary<string, string> { ["symbols"] = "MSFT", ["quantity"] = "9" }) with
            {
                ParentRunId = "approved-backtest",
                InputHashSha256 = null
            };
            await store.RecordRunAsync(run);
            var manager = new StrategyLifecycleManager(store, NullLogger<StrategyLifecycleManager>.Instance);
            var hub = new LiveMarketEventHub();
            var cache = new LiveMarketDataCache();
            await using (var engine = CreateEngine(store, hub, cache, new RecordingOrderManager(100m),
                lifecycleManager: manager, portfolio: CreateOwnedPaperBook()))
            {
                (await engine.TryLaunchAsync(run)).Launched.Should().BeTrue();
                await WaitForLifecycleAsync(store, run.RunId, StrategyRunLifecycleEventType.Activated);
                (await manager.PauseAsync(run.StrategyId)).State.Should()
                    .Be(Meridian.Contracts.Operations.OperationTerminalState.Succeeded);
            }
            manager.GetStatuses().Should().BeEmpty("the drained engine no longer owns a controllable session");
            await manager.DisposeAsync();

            var restarted = new StrategyRunStore(new FileOperationalCaseHistoryStore(dataRoot));
            var paused = (await restarted.GetRunByIdAsync(run.RunId))!;
            paused.TerminalStatus.Should().Be(StrategyRunStatus.Paused);
            paused.FundAccountId.Should().Be(fundAccountId);
            var controls = new StrategyLifecycleManager(restarted, NullLogger<StrategyLifecycleManager>.Instance);
            var restoredStrategy = new ResumeProbeStrategy(run.StrategyId);
            var catalog = new LiveStrategyCatalog().Register(run.StrategyId, _ => restoredStrategy);
            var orders = new RecordingOrderManager(100m);
            await using (var engine = CreateEngine(restarted, new LiveMarketEventHub(), new LiveMarketDataCache(), orders,
                catalog, lifecycleManager: controls, portfolio: CreateOwnedPaperBook()))
            {
                (await engine.ResumePendingRunsAsync()).Should().Be(0, "restoration must not execute a paused run");
                engine.PausedRunIds.Should().Contain(run.RunId);
                controls.GetStatuses()[run.StrategyId].Should().Be(StrategyStatus.Paused);
                restoredStrategy.StartCount.Should().Be(0);
                restoredStrategy.InitializeCount.Should().Be(0);
                orders.Requests.Should().BeEmpty();
                if (!resume)
                {
                    (await engine.StopRunAsync(run.RunId)).Should().BeTrue();
                    restoredStrategy.StartCount.Should().Be(0);
                    (await restarted.GetRunByIdAsync(run.RunId))!.LastLifecycleEvent.Should()
                        .Be(StrategyRunLifecycleEventType.Completed);
                    return;
                }
                (await engine.ResumeRunAsync(run.RunId)).Should().BeTrue();
                engine.PausedRunIds.Should().NotContain(run.RunId);
                restoredStrategy.StartCount.Should().Be(1);
                restoredStrategy.InitializeCount.Should().Be(1);
                var resumed = (await restarted.GetRunByIdAsync(run.RunId))!;
                resumed.LastLifecycleEvent.Should().Be(StrategyRunLifecycleEventType.Resumed);
                resumed.TerminalStatus.Should().BeNull();
                resumed.ParameterSet.Should().BeEquivalentTo(paused.ParameterSet);
                resumed.ParentRunId.Should().Be(paused.ParentRunId);
                resumed.InputHashSha256.Should().Be(paused.InputHashSha256);
                resumed.FundAccountId.Should().Be(fundAccountId);
                resumed.InputHashSha256.Should().Be(StrategyRunEntry.ComputeAccountBoundInputHash(resumed));
                resumed.AttemptId.Should().Be(paused.AttemptId);
                (await engine.StopRunAsync(run.RunId)).Should().BeTrue();
            }
        }
        finally
        {
            if (Directory.Exists(dataRoot))
                Directory.Delete(dataRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DurablePausedRuns_WithSameStrategyId_DeferAnotherRunUntilOwnerStops(bool olderFirst)
    {
        var dataRoot = Path.Combine(Path.GetTempPath(), "meridian-paused-run-identity", Guid.NewGuid().ToString("N"));
        try
        {
            const string strategyId = "shared-configured-strategy";
            var store = new StrategyRunStore(new FileOperationalCaseHistoryStore(dataRoot));
            var startedAt = DateTimeOffset.UtcNow.AddHours(-1);
            var older = StrategyRunEntry.StartWithEvidence(
                strategyId, "Configured strategy", RunType.Paper, "older-paused-run",
                parameterSet: new Dictionary<string, string> { ["symbols"] = "AAPL" }) with
            {
                StartedAt = startedAt,
                LifecycleEventAtUtc = startedAt
            };
            var newer = StrategyRunEntry.StartWithEvidence(
                strategyId, "Configured strategy", RunType.Paper, "newer-paused-run",
                parameterSet: new Dictionary<string, string> { ["symbols"] = "MSFT" }) with
            {
                StartedAt = startedAt.AddMinutes(1),
                LifecycleEventAtUtc = startedAt.AddMinutes(1)
            };
            foreach (var run in new[] { older, newer })
            {
                await store.RecordRunAsync(run);
                await store.RecordLifecycleEventAsync(
                    run.Paused("operator") with { TerminalStatus = StrategyRunStatus.Paused },
                    StrategyRunLifecycleEventType.Paused);
            }

            var restarted = new StrategyRunStore(new FileOperationalCaseHistoryStore(dataRoot));
            var manager = new StrategyLifecycleManager(restarted, NullLogger<StrategyLifecycleManager>.Instance);
            var olderStrategy = new ResumeProbeStrategy(strategyId);
            var newerStrategy = new ResumeProbeStrategy(strategyId);
            var catalog = new LiveStrategyCatalog().Register(strategyId,
                context => context.Parameters["symbols"] == "AAPL" ? olderStrategy : newerStrategy);
            await using var engine = CreateEngine(
                restarted, new LiveMarketEventHub(), new LiveMarketDataCache(), new RecordingOrderManager(100m),
                catalog, lifecycleManager: manager);
            var first = olderFirst ? older : newer;
            var second = olderFirst ? newer : older;
            var firstStrategy = olderFirst ? olderStrategy : newerStrategy;
            var secondStrategy = olderFirst ? newerStrategy : olderStrategy;
            var retainedFirst = (await restarted.GetRunByIdAsync(first.RunId))!;

            (await engine.TryLaunchAsync(retainedFirst)).Launched.Should().BeTrue();
            (await engine.ResumePendingRunsAsync()).Should().Be(0,
                "restoring paused controls must not execute either strategy");
            engine.PausedRunIds.Should().Equal(first.RunId);
            manager.GetStatuses()[strategyId].Should().Be(StrategyStatus.Paused);
            (await engine.ResumeRunWithOutcomeAsync(second.RunId)).Should().BeNull(
                "the other paused run must remain deferred while this strategy has an owner");
            firstStrategy.StartCount.Should().Be(0);
            secondStrategy.StartCount.Should().Be(0);

            var firstOutcome = await engine.ResumeRunWithOutcomeAsync(first.RunId);

            firstOutcome!.State.Should().Be(Meridian.Contracts.Operations.OperationTerminalState.Succeeded);
            firstOutcome.CorrelationId.Should().Be(first.RunId);
            firstStrategy.StartCount.Should().Be(1);
            secondStrategy.StartCount.Should().Be(0);
            engine.PausedRunIds.Should().BeEmpty();
            (await restarted.GetRunByIdAsync(first.RunId))!.LastLifecycleEvent.Should()
                .Be(StrategyRunLifecycleEventType.Resumed);
            (await restarted.GetRunByIdAsync(second.RunId))!.LastLifecycleEvent.Should()
                .Be(StrategyRunLifecycleEventType.ActivationDeferred);
            (await restarted.GetRunByIdAsync(second.RunId))!.TerminalStatus.Should()
                .Be(StrategyRunStatus.Paused);

            // Strategy-level controls must retain the instance/run pair selected by resume,
            // even when another run of the same strategy has a later start timestamp.
            (await manager.PauseAsync(strategyId)).State.Should()
                .Be(Meridian.Contracts.Operations.OperationTerminalState.Succeeded);
            (await restarted.GetRunByIdAsync(first.RunId))!.LastLifecycleEvent.Should()
                .Be(StrategyRunLifecycleEventType.Paused);
            (await engine.ResumeRunWithOutcomeAsync(second.RunId)).Should().BeNull(
                "pausing the owner must not release its strategy registration");
            secondStrategy.StartCount.Should().Be(0);
            engine.PausedRunIds.Should().Equal(first.RunId);

            var stop = await manager.StopAsync(strategyId);

            stop.State.Should().Be(OperationTerminalState.Succeeded);
            stop.CorrelationId.Should().Be(first.RunId);
            var stopped = (await restarted.GetRunByIdAsync(first.RunId))!;
            stopped.LastLifecycleEvent.Should().Be(StrategyRunLifecycleEventType.Completed);
            stopped.TerminalStatus.Should().Be(StrategyRunStatus.Stopped);
            stopped.EndedAt.Should().NotBeNull();
            stopped.Metrics.Should().NotBeNull();
            stopped.ParameterSet.Should().BeEquivalentTo(first.ParameterSet);
            engine.ActiveRunIds.Should().NotContain(first.RunId);

            var secondOutcome = await engine.ResumeRunWithOutcomeAsync(second.RunId);

            secondOutcome!.State.Should().Be(Meridian.Contracts.Operations.OperationTerminalState.Succeeded);
            secondOutcome.CorrelationId.Should().Be(second.RunId);
            firstStrategy.StartCount.Should().Be(1);
            secondStrategy.StartCount.Should().Be(1);
            engine.PausedRunIds.Should().BeEmpty();
            (await restarted.GetRunByIdAsync(first.RunId))!.TerminalStatus.Should().Be(StrategyRunStatus.Stopped);
            var resumedSecond = (await restarted.GetRunByIdAsync(second.RunId))!;
            resumedSecond.LastLifecycleEvent.Should().Be(StrategyRunLifecycleEventType.Resumed);
            resumedSecond.ParameterSet.Should().BeEquivalentTo(second.ParameterSet);
            manager.GetStatuses()[strategyId].Should().Be(StrategyStatus.Running);
        }
        finally
        {
            if (Directory.Exists(dataRoot))
                Directory.Delete(dataRoot, recursive: true);
        }
    }

    [Fact]
    public async Task PromotionApproval_HandsNewRunToTheRunLauncher()
    {
        var dataRoot = Path.Combine(Path.GetTempPath(), "Meridian.Tests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new StrategyRunStore(new FileOperationalCaseHistoryStore(dataRoot));
            var launcher = new RecordingRunLauncher();
            var service = new PromotionService(
                store,
                new BacktestToLivePromoter(),
                new JsonlPromotionRecordStore(Path.Combine(dataRoot, "promotions"),
                    NullLogger<JsonlPromotionRecordStore>.Instance),
                NullLogger<PromotionService>.Instance,
                runLauncher: launcher);
            var approvalChecklist = PromotionApprovalChecklist.CreateRequiredFor(RunType.Paper);
            var fundAccountId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
            var run = StrategyRunEntry.StartForFundAccount(
                BuyAndHoldLiveStrategy.CatalogId,
                "Buy and hold",
                RunType.Backtest,
                fundAccountId,
                runId: "promotion-launch-source",
                parameterSet: new Dictionary<string, string>
                {
                    ["symbols"] = "AAPL",
                    ["quantity"] = "1"
                },
                retainedEvidenceReferences: [CanonicalPromotionVaultReference]);
            run.InputHashSha256.Should().Be(StrategyRunEntry.ComputeAccountBoundInputHash(run));
            var artifacts = new StrategyArtifactRegistry(dataRoot);
            run = run.WithStrategyArtifact(await RetainCodeArtifactAsync(artifacts, run, typeof(BuyAndHoldLiveStrategy)));
            await store.RecordRunAsync(run);
            await store.RecordRunAsync(run.Complete(BuildPassingResult()));

            var result = await service.ApproveAsync(new PromotionApprovalRequest(
                run.RunId,
                ApprovedBy: "ops",
                ApprovalReason: "Metrics cleared for paper.",
                ApprovalChecklist: approvalChecklist,
                EvidenceReferences: approvalChecklist
                    .Select(item => $"{item}:{CanonicalPromotionVaultReference}")
                    .ToArray()));

            result.Success.Should().BeTrue(result.Reason);
            launcher.LaunchedRuns.Should().ContainSingle(
                "approving a promotion must hand the new run to the execution engine");
            launcher.LaunchedRuns[0].RunId.Should().Be(result.NewRunId);
            launcher.LaunchedRuns[0].RunType.Should().Be(RunType.Paper);
            launcher.LaunchedRuns[0].FundAccountId.Should().Be(fundAccountId);

            var restarted = new StrategyRunStore(new FileOperationalCaseHistoryStore(dataRoot));
            var target = (await restarted.GetRunByIdAsync(result.NewRunId!))!;
            target.FundAccountId.Should().Be(fundAccountId);
            target.InputHashSha256.Should().Be(StrategyRunEntry.ComputeArtifactBoundInputHash(target));
            var hub = new LiveMarketEventHub();
            var cache = new LiveMarketDataCache();
            var manager = new RecordingOrderManager(101m);
            var portfolio = new PaperTradingPortfolio([
                new AccountDefinition(fundAccountId.ToString("D"), "Promoted paper account",
                    Meridian.Execution.Models.AccountKind.Brokerage, 100_000m)
            ]);
            await using var engine = CreateEngine(restarted, hub, cache, manager, portfolio: portfolio, artifacts: artifacts);
            (await engine.ResumePendingRunsAsync()).Should().Be(1);
            await PublishTradesUntilAsync(hub, cache, "AAPL", 101m, () => !manager.Requests.IsEmpty);
            manager.Requests.Should().ContainSingle().Which.FundAccountId.Should().Be(fundAccountId);
            await engine.StopRunAsync(target.RunId);
        }
        finally
        {
            if (Directory.Exists(dataRoot))
            {
                Directory.Delete(dataRoot, recursive: true);
            }
        }
    }

    // ------------------------------------------------------------------ //
    // Helpers                                                            //
    // ------------------------------------------------------------------ //

    private static BacktestResult BuildPassingResult()
    {
        var request = new BacktestRequest(
            From: new DateOnly(2026, 1, 1),
            To: new DateOnly(2026, 3, 1),
            Symbols: ["SPY"],
            InitialCash: 100_000m,
            DataRoot: "./data");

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
            Snapshots: [],
            CashFlows: [],
            Fills: [],
            Metrics: metrics,
            Ledger: new global::Meridian.Ledger.Ledger(),
            ElapsedTime: TimeSpan.FromMinutes(5),
            TotalEventsProcessed: 500);
    }

    private static Task<string> RetainCodeArtifactAsync(StrategyArtifactRegistry artifacts, StrategyRunEntry run, Type implementation) =>
        artifacts.RetainAsync(new StrategyArtifact(run.StrategyId, StrategyAuthoringRoute.Code,
            StrategyArtifact.CodeRevision(implementation), run.ParameterSet!, ["AAPL"], null, null));

    private static LiveTradingEngine CreateEngine(
        IStrategyRepository repository,
        ILiveMarketEventFeed feed,
        LiveMarketDataCache cache,
        ExecutionSdk.IOrderManager orderManager,
        ILiveStrategyCatalog? catalog = null,
        LiveTradingEngineOptions? options = null,
        BrokerageConfiguration? brokerageConfiguration = null,
        StrategyLifecycleManager? lifecycleManager = null,
        Meridian.Execution.Models.IPortfolioState? portfolio = null,
        ExecutionAuditTrailService? auditTrail = null,
        Microsoft.Extensions.Logging.ILoggerFactory? loggerFactory = null,
        StrategyArtifactRegistry? artifacts = null,
        Meridian.Storage.Ledger.ILedgerJournalLogFactory? ledgerJournals = null,
        Func<PaperFillPricing?>? paperFillPricing = null,
        StrategyRunBudgetRegistry? runBudgets = null)
    {
        // The engine reads only the gateway's name and mode; a host hands it this read-only view
        // over the paper IExecutionGateway.
        var gateway = new OmsGovernedExecutionOrderGateway(new PaperTradingGateway(
            NullLogger<PaperTradingGateway>.Instance,
            securityMaster: null,
            options: null,
            liveFeed: cache));
        return new LiveTradingEngine(
            catalog ?? LiveStrategyCatalog.CreateDefault(),
            feed,
            cache,
            gateway,
            orderManager,
            portfolio ?? new PaperTradingPortfolio(100_000m),
            repository,
            options: options ?? new LiveTradingEngineOptions(),
            loggerFactory: loggerFactory ?? NullLoggerFactory.Instance,
            brokerageConfiguration: brokerageConfiguration,
            auditTrail: auditTrail,
            artifacts: artifacts,
            lifecycleManager: lifecycleManager,
            ledgerJournals: ledgerJournals,
            paperFillPricing: paperFillPricing,
            runBudgets: runBudgets);
    }

    private static string BuildRunOrderPrefix(string runId) => $"mlt-{runId}-";

    private static ExecutionSdk.OrderRequest FindRequest(
        ControllableExecutionGateway gateway,
        string runId) =>
        gateway.Requests.Single(request => request.ClientOrderId!.StartsWith(
            BuildRunOrderPrefix(runId),
            StringComparison.Ordinal));

    private static ExecutionSdk.ExecutionReport BuildFill(ExecutionSdk.OrderRequest request) => new()
    {
        OrderId = request.ClientOrderId!,
        ClientOrderId = request.ClientOrderId,
        ReportType = ExecutionSdk.ExecutionReportType.Fill,
        Symbol = request.Symbol,
        Side = request.Side,
        OrderStatus = ExecutionSdk.OrderStatus.Filled,
        OrderQuantity = request.Quantity,
        FilledQuantity = request.Quantity,
        FillPrice = 123m,
        Commission = 0m,
        Timestamp = DateTimeOffset.UtcNow
    };

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        // The engine removes its completed background task after session finalization, so
        // poll the externally observable registry rather than synchronizing on internals.
        var stopwatch = Stopwatch.StartNew();
        while (!condition() && stopwatch.Elapsed < WaitBudget)
        {
            await Task.Delay(25);
        }

        condition().Should().BeTrue("the completed session must be removed from the active-run registry");
    }

    private static async Task WaitForLifecycleAsync(IStrategyRepository store, string runId, StrategyRunLifecycleEventType expected)
    {
        using var timeout = new CancellationTokenSource(WaitBudget);
        while ((await store.GetRunByIdAsync(runId, timeout.Token))?.LastLifecycleEvent != expected)
        {
            await Task.Delay(25, timeout.Token);
        }
    }

    private sealed class BlockingStopLiveStrategy(string strategyId) : LiveStrategyBase
    {
        public override string StrategyId => strategyId;
        public override string Name => "Blocking stop";
        public TaskCompletionSource StopEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseStop { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task OnStoppedAsync(CancellationToken ct)
        {
            StopEntered.TrySetResult();
            await ReleaseStop.Task.WaitAsync(ct);
        }
    }

    private sealed class ShutdownCleanupProbeStrategy : LiveStrategyBase
    {
        public override string StrategyId => "shutdown-cleanup-probe";
        public override string Name => "Shutdown cleanup probe";
        public int FinishedCalls { get; private set; }
        public int StopCalls { get; private set; }

        public override void OnFinished(IBacktestContext context) => FinishedCalls++;

        protected override Task OnStoppedAsync(CancellationToken ct)
        {
            StopCalls++;
            return Task.CompletedTask;
        }
    }

    private sealed class ShutdownPersistenceGateRepository(
        IStrategyRepository inner, bool blockSuspensionAppend, Func<bool> cleanupFinished) : IStrategyRepository
    {
        private int _gateClaimed;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task RecordRunAsync(StrategyRunEntry entry, CancellationToken ct = default) =>
            inner.RecordRunAsync(entry, ct);

        public async Task RecordLifecycleEventAsync(StrategyRunEntry entry,
            StrategyRunLifecycleEventType eventType, CancellationToken ct = default)
        {
            if (blockSuspensionAppend && eventType == StrategyRunLifecycleEventType.Suspended)
                await WaitAtGateAsync(ct);
            await inner.RecordLifecycleEventAsync(entry, eventType, ct);
        }

        public async Task<StrategyRunEntry?> GetRunByIdAsync(string runId, CancellationToken ct = default)
        {
            var retained = await inner.GetRunByIdAsync(runId, ct);
            if (!blockSuspensionAppend && cleanupFinished())
                await WaitAtGateAsync(ct);
            return retained;
        }

        public IAsyncEnumerable<StrategyRunEntry> GetRunsAsync(string strategyId, CancellationToken ct = default) =>
            inner.GetRunsAsync(strategyId, ct);

        public IAsyncEnumerable<StrategyRunEntry> GetAllRunsAsync(CancellationToken ct = default) =>
            inner.GetAllRunsAsync(ct);

        public Task<StrategyRunEntry?> GetLatestRunAsync(string strategyId, CancellationToken ct = default) =>
            inner.GetLatestRunAsync(strategyId, ct);

        private async Task WaitAtGateAsync(CancellationToken ct)
        {
            if (Interlocked.CompareExchange(ref _gateClaimed, 1, 0) != 0)
                return;
            Entered.TrySetResult();
            await Release.Task.WaitAsync(ct);
        }
    }

    private sealed class ResumeProbeStrategy(string strategyId) : LiveStrategyBase
    {
        public override string StrategyId => strategyId;
        public override string Name => "Resume probe";
        public int StartCount { get; private set; }
        public int InitializeCount { get; private set; }
        protected override Task OnStartingAsync(Meridian.Execution.Interfaces.IExecutionContext ctx, CancellationToken ct)
        {
            StartCount++;
            return Task.CompletedTask;
        }
        public override void Initialize(IBacktestContext ctx) => InitializeCount++;
    }

    private static StrategyRunEntry CreatePaperRun(
        string strategyId,
        IReadOnlyDictionary<string, string>? parameters) =>
        StrategyRunEntry.Start(
            strategyId,
            strategyId,
            RunType.Paper,
            Guid.NewGuid().ToString("N"),
            engine: "BrokerPaper",
            parameterSet: parameters);

    private sealed class BurstOrderLiveStrategy(string strategyId, int orderCount) : LiveStrategyBase
    {
        public const string CatalogId = "burst-orders";
        private int _submitted;

        public override string StrategyId { get; } = strategyId;

        public override string Name => "Burst orders";

        public override void OnTrade(Trade trade, IBacktestContext ctx)
        {
            if (Interlocked.Exchange(ref _submitted, 1) != 0)
            {
                return;
            }

            for (var order = 0; order < orderCount; order++)
            {
                ctx.PlaceMarketOrder(trade.Symbol, 1);
            }
        }
    }

    private class RecordingOrderLiveStrategy(string strategyId) : LiveStrategyBase
    {
        private int _submitted;

        public override string StrategyId { get; } = strategyId;

        public override string Name => "Recording live strategy";

        public TaskCompletionSource<FillEvent> FillReceived { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override void OnTrade(Trade trade, IBacktestContext ctx)
        {
            if (Interlocked.Exchange(ref _submitted, 1) == 0)
            {
                ctx.PlaceMarketOrder(trade.Symbol, 1);
            }
        }

        public override void OnOrderFill(FillEvent fill, IBacktestContext ctx)
            => FillReceived.TrySetResult(fill);
    }

    private sealed class BlockingFillLiveStrategy(string strategyId, int orderCount)
        : RecordingOrderLiveStrategy(strategyId)
    {
        private readonly ManualResetEventSlim _release = new(initialState: false);
        private int _fillEntered;
        private int _ordersSubmitted;

        public TaskCompletionSource FillHandlerEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override void OnTrade(Trade trade, IBacktestContext ctx)
        {
            if (Interlocked.Exchange(ref _ordersSubmitted, 1) != 0)
            {
                return;
            }

            for (var order = 0; order < orderCount; order++)
            {
                ctx.PlaceMarketOrder(trade.Symbol, 1);
            }
        }

        public override void OnOrderFill(FillEvent fill, IBacktestContext ctx)
        {
            if (Interlocked.Exchange(ref _fillEntered, 1) == 0)
            {
                FillHandlerEntered.TrySetResult();
                _release.Wait();
            }

            base.OnOrderFill(fill, ctx);
        }

        public void Release() => _release.Set();
    }

    private sealed class BlockingLiveStrategyCatalog : ILiveStrategyCatalog
    {
        private readonly ManualResetEventSlim _release = new(initialState: false);

        public IReadOnlyCollection<string> StrategyIds => [BuyAndHoldLiveStrategy.CatalogId];

        public TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool TryCreate(
            string strategyId,
            IReadOnlyDictionary<string, string>? parameters,
            out Meridian.Strategies.Interfaces.ILiveStrategy? strategy,
            out string? failureReason)
        {
            Entered.TrySetResult();
            _release.Wait();
            strategy = new BuyAndHoldLiveStrategy(strategyId, quantityPerSymbol: 1);
            failureReason = null;
            return true;
        }

        public void Release() => _release.Set();
    }

    private sealed class BlockingTradeEventPublisher : ITradeEventPublisher
    {
        private readonly ManualResetEventSlim _release = new(initialState: false);

        public TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Publish(TradeExecutedEvent tradeEvent)
        {
            Entered.TrySetResult();
            _release.Wait();
        }

        public void Release() => _release.Set();
    }

    private static async Task PublishTradesUntilAsync(
        LiveMarketEventHub hub,
        LiveMarketDataCache cache,
        string symbol,
        decimal price,
        Func<bool> condition)
    {
        var stopwatch = Stopwatch.StartNew();
        var sequence = 0L;
        while (!condition() && stopwatch.Elapsed < WaitBudget)
        {
            var trade = new Trade(
                DateTimeOffset.UtcNow,
                symbol,
                price,
                Size: 100,
                Aggressor: AggressorSide.Buy,
                SequenceNumber: ++sequence);
            cache.RecordTrade(symbol, trade);
            hub.Publish(new LiveMarketEvent(trade.Timestamp, symbol, trade));
            await Task.Delay(25);
        }

        // Give the session loop a moment to finish routing after the condition flips.
        await Task.Delay(50);
    }

    private sealed class BeforeActivationLiveStrategy : LiveStrategyBase, IStrategyLifecycle
    {
        public override string Name => "Before activation";
        public override string StrategyId => "before-activation";
        public TaskCompletionSource StartEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource StartCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseStart { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int FinishedCalls { get; private set; }
        public int StopCalls { get; private set; }

        async Task IStrategyLifecycle.StartAsync(IExecutionContext context, CancellationToken ct)
        {
            using var registration = ct.Register(() => StartCancelled.TrySetResult());
            StartEntered.TrySetResult();
            await ReleaseStart.Task;
            // Exercise LiveStrategyBase's real pre-activation lifecycle gate with an
            // already-cancelled token, rather than making a test adapter throw itself.
            await base.StartAsync(context, ct);
        }

        public override void OnFinished(IBacktestContext context) => FinishedCalls++;

        protected override Task OnStoppedAsync(CancellationToken ct)
        {
            StopCalls++;
            return Task.CompletedTask;
        }
    }

    private sealed class CancellingWarmupLiveStrategy(bool cleanupFails) : LiveStrategyBase
    {
        public override string Name => "Cancelling warmup";
        public override string StrategyId => "cancelling-warmup";
        public TaskCompletionSource WarmupEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int StopCalls { get; private set; }

        protected override async Task OnStartingAsync(IExecutionContext context, CancellationToken ct)
        {
            WarmupEntered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }

        protected override Task OnStoppedAsync(CancellationToken ct)
        {
            StopCalls++;
            if (cleanupFails)
                throw new InvalidOperationException("partial startup cleanup failed");
            return Task.CompletedTask;
        }
    }

    private sealed class RunHistoryFixture : IDisposable
    {
        private readonly string _dataRoot = Path.Combine(Path.GetTempPath(), $"engine-startup-stop-{Guid.NewGuid():N}");

        public RunHistoryFixture()
        {
            Directory.CreateDirectory(_dataRoot);
            Store = new FileOperationalCaseHistoryStore(_dataRoot);
        }

        public FileOperationalCaseHistoryStore Store { get; }

        public void Dispose() => Directory.Delete(_dataRoot, recursive: true);
    }

    private sealed class InMemoryRunRepository : IStrategyRepository
    {
        private readonly ConcurrentDictionary<string, StrategyRunEntry> _runs = new(StringComparer.Ordinal);

        public TaskCompletionSource<StrategyRunEntry> CompletedRun { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<StrategyRunEntry> FailedRun { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task RecordRunAsync(StrategyRunEntry entry, CancellationToken ct = default)
        {
            _runs[entry.RunId] = entry;
            return Task.CompletedTask;
        }

        public Task RecordLifecycleEventAsync(
            StrategyRunEntry entry,
            StrategyRunLifecycleEventType eventType,
            CancellationToken ct = default)
        {
            var recorded = entry with { LastLifecycleEvent = eventType };
            _runs[recorded.RunId] = recorded;
            if (eventType == StrategyRunLifecycleEventType.Completed)
            {
                CompletedRun.TrySetResult(recorded);
            }
            else if (eventType == StrategyRunLifecycleEventType.Failed)
            {
                FailedRun.TrySetResult(recorded);
            }

            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<StrategyRunEntry> GetRunsAsync(
            string strategyId,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var run in _runs.Values.Where(run => run.StrategyId == strategyId).OrderBy(run => run.StartedAt))
                yield return run;

            await Task.CompletedTask;
        }

        public async IAsyncEnumerable<StrategyRunEntry> GetAllRunsAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var run in _runs.Values.OrderBy(run => run.StartedAt))
                yield return run;

            await Task.CompletedTask;
        }

        public Task<StrategyRunEntry?> GetLatestRunAsync(string strategyId, CancellationToken ct = default) =>
            Task.FromResult(_runs.Values
                .Where(run => run.StrategyId == strategyId)
                .OrderBy(run => run.StartedAt)
                .LastOrDefault());
    }

    private sealed class RecordingOrderManager(decimal fillPrice) : ExecutionSdk.IOrderManager
    {
        public ConcurrentQueue<ExecutionSdk.OrderRequest> Requests { get; } = new();

        // Strategy runs with a fund account submit under typed authority; record the order the same way.
        public Task<ExecutionSdk.OrderResult> SubmitAsync(ExecutionSdk.OrderSubmitCommand command, CancellationToken ct = default) =>
            PlaceOrderAsync(command.Order, ct);

        public Task<ExecutionSdk.OrderResult> PlaceOrderAsync(
            ExecutionSdk.OrderRequest request,
            CancellationToken ct = default)
        {
            Requests.Enqueue(request);
            var orderId = request.ClientOrderId ?? Guid.NewGuid().ToString("N");
            var state = new ExecutionSdk.OrderState
            {
                OrderId = orderId,
                Symbol = request.Symbol,
                Side = request.Side,
                Type = request.Type,
                Quantity = request.Quantity,
                FilledQuantity = request.Quantity,
                Status = ExecutionSdk.OrderStatus.Filled,
                AverageFillPrice = fillPrice,
                CreatedAt = DateTimeOffset.UtcNow,
                LastUpdatedAt = DateTimeOffset.UtcNow,
                StrategyId = request.StrategyId
            };
            return Task.FromResult(new ExecutionSdk.OrderResult
            {
                Success = true,
                OrderId = orderId,
                OrderState = state
            });
        }

        public Task<ExecutionSdk.OrderResult> CancelOrderAsync(string orderId, CancellationToken ct = default) =>
            Task.FromResult(new ExecutionSdk.OrderResult { Success = true, OrderId = orderId });

        public Task<ExecutionSdk.OrderResult> ModifyOrderAsync(
            string orderId,
            ExecutionSdk.OrderModification modification,
            CancellationToken ct = default) =>
            Task.FromResult(new ExecutionSdk.OrderResult { Success = true, OrderId = orderId });

        public IReadOnlyList<ExecutionSdk.OrderState> GetOpenOrders() => [];

        public ExecutionSdk.OrderState? GetOrder(string orderId) => null;

        public Task<ExecutionSdk.KillSwitchSweepResult> CancelAllAsync(CancellationToken ct = default) =>
            Task.FromResult(ExecutionSdk.KillSwitchSweepResult.Empty);

        public IReadOnlyList<ExecutionSdk.OrderState> GetCompletedOrders(int take = 20) => [];
    }

    private sealed class ControllableExecutionGateway(bool live = false) :
        ExecutionSdk.IExecutionGateway,
        ExecutionSdk.IExecutionGatewayModeProvider
    {
        private readonly Channel<ExecutionSdk.ExecutionReport> _reports =
            Channel.CreateUnbounded<ExecutionSdk.ExecutionReport>();

        public ConcurrentQueue<ExecutionSdk.OrderRequest> Requests { get; } = new();

        public string GatewayId => live ? "alpaca" : "fractional-fill-test";

        public bool IsConnected => true;

        public ExecutionSdk.ExecutionMode ExecutionMode => live ? ExecutionSdk.ExecutionMode.Live : ExecutionSdk.ExecutionMode.Paper;

        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task<ExecutionSdk.ExecutionReport> SubmitOrderAsync(
            ExecutionSdk.OrderRequest request,
            CancellationToken ct = default)
        {
            Requests.Enqueue(request);
            var orderId = request.ClientOrderId ?? Guid.NewGuid().ToString("N");
            return Task.FromResult(new ExecutionSdk.ExecutionReport
            {
                OrderId = orderId,
                ClientOrderId = request.ClientOrderId,
                ReportType = ExecutionSdk.ExecutionReportType.New,
                Symbol = request.Symbol,
                Side = request.Side,
                OrderStatus = ExecutionSdk.OrderStatus.Accepted,
                OrderQuantity = request.Quantity,
                FilledQuantity = 0m,
                Timestamp = DateTimeOffset.UtcNow
            });
        }

        public Task<ExecutionSdk.ExecutionReport> CancelOrderAsync(
            string orderId,
            CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<ExecutionSdk.ExecutionReport> ModifyOrderAsync(
            string orderId,
            ExecutionSdk.OrderModification modification,
            CancellationToken ct = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<ExecutionSdk.ExecutionReport> StreamExecutionReportsAsync(
            CancellationToken ct = default) =>
            _reports.Reader.ReadAllAsync(ct);

        public ValueTask PublishAsync(ExecutionSdk.ExecutionReport report) =>
            _reports.Writer.WriteAsync(report);
    }

    private static BrokerageConfiguration CreateLiveBrokerageConfiguration() => new()
    {
        Gateway = "alpaca",
        LiveExecutionEnabled = true,
        ReadOnlyVerificationPassed = true,
        PaperLifecycleTestsPassed = true,
        ReplayEvidencePassed = true,
        ProductionRoutingPhaseEnabled = true,
        ValidationGates = new BrokerValidationGateOptions { RequireValidationArtifactsForOrderPlacement = false },
        BrokerFlows = new Dictionary<string, BrokerFlowFlags>(StringComparer.OrdinalIgnoreCase)
        {
            ["alpaca"] = new()
            {
                ReadOnlyDataEnabled = true,
                PaperOrderFlowEnabled = true,
                ProductionOrderRoutingEnabled = true
            }
        }
    };

    /// <summary>
    /// Production run authority over the test's own run store, with an approved live promotion
    /// targeting <paramref name="runId"/> (the promotion the readiness fakes already assume).
    /// </summary>
    private static async Task<Meridian.Execution.OrderManagement.IStrategyRunAuthoritySource> LivePromotionAuthorityAsync(
        IStrategyRepository runs,
        string runId)
    {
        var promotions = new InMemoryPromotionRecordStore();
        await promotions.AppendAsync(new StrategyPromotionRecord(
            PromotionId: $"promotion-{runId}",
            StrategyId: "live-strategy",
            StrategyName: "Live strategy",
            SourceRunType: RunType.Paper,
            TargetRunType: RunType.Live,
            SourceRunId: "paper-source",
            TargetRunId: runId,
            QualifyingSharpe: 1.0,
            QualifyingMaxDrawdownPercent: 1m,
            QualifyingTotalReturn: 0.1m,
            Decision: PromotionDecisionKinds.Approved,
            PromotedAt: DateTimeOffset.UtcNow,
            AuditReference: "AUDIT-LIVE-001"));
        return new StrategyRunAuthoritySource(runs, promotions);
    }

    private sealed class AccountReadinessProvider(string runId, Guid authorizedAccountId)
        : ITradingOperatorReadinessProvider
    {
        public TaskCompletionSource<Guid?> Called { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<TradingOperatorReadinessDto> GetAsync(Guid? fundAccountId = null, CancellationToken ct = default)
        {
            var approved = fundAccountId == authorizedAccountId;
            var readiness = new TradingOperatorReadinessDto(
                AsOf: DateTimeOffset.UtcNow,
                ActiveSession: null,
                Sessions: [],
                Replay: null,
                Controls: new TradingControlReadinessDto(false, null, null, null, 0, 0, 100m),
                Promotion: new TradingPromotionReadinessDto("Approved", "Retained approval", false,
                    "paper-source", runId, "Live", "AUDIT-LIVE-001", "Approved", null, "governance"),
                TrustGate: new TradingTrustGateReadinessDto("dk1", "Ready", true, false, "NotRequired",
                    DateTimeOffset.UtcNow, "evidence/dk1.json", "Trusted data", 1, 1, 1, [], [], "Ready"),
                BrokerageSync: null,
                WorkItems: [],
                Warnings: [])
            {
                ReadyForLiveOperation = approved,
                LiveOperationBlockers = approved ? [] : ["fund-account-mismatch"],
                SnapshotVersion = "snapshot-live-001",
                LiveOperationRequirements = PromotionApprovalChecklist.CreateRequiredFor(RunType.Live)
                    .Select(item => new TradingLiveOperationRequirementDto(item, item,
                        TradingAcceptanceGateStatusDto.Ready, "Retained evidence", item,
                        $"{item}:retained-evidence", true, true, null)).ToArray()
            };
            Called.TrySetResult(fundAccountId);
            return Task.FromResult(readiness);
        }
    }

    private sealed class CompletedMarketEventFeed : ILiveMarketEventFeed
    {
        public async IAsyncEnumerable<LiveMarketEvent> SubscribeAsync(
            IReadOnlyCollection<string> symbols,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class RecordingRunLauncher : IPromotedRunLauncher
    {
        public List<StrategyRunEntry> LaunchedRuns { get; } = [];

        public Task<RunLaunchResult> TryLaunchAsync(StrategyRunEntry run, CancellationToken ct = default)
        {
            LaunchedRuns.Add(run);
            return Task.FromResult(RunLaunchResult.Success());
        }
    }

    private sealed class InMemoryPromotionRecordStore : IPromotionRecordStore
    {
        private readonly List<StrategyPromotionRecord> _records = [];
        private readonly SemaphoreSlim _decisionGate = new(1, 1);

        public Task AppendAsync(StrategyPromotionRecord record, CancellationToken ct = default)
        {
            _records.Add(record);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<StrategyPromotionRecord>> LoadAllAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<StrategyPromotionRecord>>(_records.ToArray());

        public async Task<PromotionDecisionReservation> ReserveFirstDecisionAsync(
            StrategyPromotionRecord record,
            CancellationToken ct = default)
        {
            await _decisionGate.WaitAsync(ct);
            var existing = _records.FirstOrDefault(candidate =>
                candidate.SourceRunId == record.SourceRunId &&
                candidate.SourceRunType == record.SourceRunType &&
                candidate.TargetRunType == record.TargetRunType);
            var wasAppended = existing is null;
            if (wasAppended)
            {
                _records.Add(record);
            }

            return new PromotionDecisionReservation(
                existing ?? record,
                wasAppended,
                () =>
                {
                    _decisionGate.Release();
                    return ValueTask.CompletedTask;
                });
        }
    }
}
