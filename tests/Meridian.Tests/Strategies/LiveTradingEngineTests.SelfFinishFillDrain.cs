using System.Diagnostics;
using System.Threading.Channels;
using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Workstation;
using Meridian.Execution;
using Meridian.Execution.Adapters;
using Meridian.Execution.Live;
using Meridian.Execution.Services;
using Meridian.Strategies.Live;
using Meridian.Strategies.Models;
using Meridian.Strategies.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using ExecutionSdk = Meridian.Execution.Sdk;

namespace Meridian.Tests.Strategies;

/// <summary>
/// A session that finishes on its own (its live feed ends) while a fill the OMS already accepted is
/// still on its way to the engine. The session must not close report admission ahead of that fill,
/// and must not wait for it past the drain timeout.
/// </summary>
public sealed partial class LiveTradingEngineTests
{
    private const string SelfFinishDrainWaitingMessage = "waiting up to";
    private const string SelfFinishDrainTimedOutMessage = "closed report admission before every OMS-accepted fill";

    [Fact]
    public async Task SelfFinish_WithOmsAcceptedFillInAccountingHandoff_DeliversFillBeforeClosingAdmission()
    {
        using var history = new RunHistoryFixture();
        var store = new StrategyRunStore(history.Store);
        var feed = new EndableMarketEventFeed();
        var cache = new LiveMarketDataCache();
        var gateway = new ControllableExecutionGateway();
        var handoff = new BlockingTradeEventPublisher();
        var strategy = new FinishRecordingLiveStrategy("self-finish-fill-strategy");
        var catalog = new LiveStrategyCatalog().Register(strategy.StrategyId, _ => strategy);
        var logs = new SignallingLoggerFactory();
        var drainWaiting = logs.SignalOn(SelfFinishDrainWaitingMessage);
        await using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance,
            tradeEventPublisher: handoff);
        await oms.StartAsync();
        var engine = CreateEngine(store, feed, cache, oms, catalog, loggerFactory: logs);
        var run = StrategyRunEntry.StartWithEvidence(
            strategy.StrategyId, strategy.Name, RunType.Paper, "self-finish-fill-run",
            parameterSet: new Dictionary<string, string> { ["symbols"] = "AAPL" });
        await store.RecordRunAsync(run);

        try
        {
            (await engine.TryLaunchAsync(run)).Launched.Should().BeTrue();
            await WaitForLifecycleAsync(store, run.RunId, StrategyRunLifecycleEventType.Activated);
            await PublishFeedTradesUntilAsync(feed, cache, "AAPL", 100m, () => !gateway.Requests.IsEmpty);
            var request = FindRequest(gateway, run.RunId);

            // The OMS accepts the fill and blocks in its accounting handoff, before publishing the
            // report to the engine's subscription.
            await gateway.PublishAsync(BuildFill(request));
            await handoff.Entered.Task.WaitAsync(WaitBudget);
            oms.GetOrder(request.ClientOrderId!)!.Status.Should().Be(ExecutionSdk.OrderStatus.Filled);

            // The feed ends, so the session finishes on its own. Either it reports that it is
            // waiting for the accepted fill, or (without the drain) it closes report admission and
            // reaches OnFinished while the fill is still held in the handoff.
            feed.End();
            var first = await Task.WhenAny(drainWaiting, strategy.Finished.Task).WaitAsync(WaitBudget);
            handoff.Release();

            first.Should().BeSameAs(drainWaiting,
                "a self-finishing session must wait for an OMS-accepted fill before closing report admission");
            (await strategy.FillReceived.Task.WaitAsync(WaitBudget)).Symbol.Should().Be("AAPL");
            await WaitForLifecycleAsync(store, run.RunId, StrategyRunLifecycleEventType.Completed);
            await WaitUntilAsync(() => engine.ActiveRunIds.Count == 0);
            strategy.FillReceivedBeforeFinish.Should().BeTrue(
                "the accepted fill reaches the strategy before its finish callback");

            var retained = (await new StrategyRunStore(history.Store).GetRunByIdAsync(run.RunId))!;
            retained.ExceptionMessage.Should().BeNull();
            retained.Metrics.Should().NotBeNull();
            retained.Metrics!.Fills.Should().ContainSingle(fill => fill.Symbol == "AAPL" && fill.FillPrice == 123m,
                "a fill the OMS accepted before the feed ended is part of the finished run's metrics");
        }
        finally
        {
            handoff.Release();
            await engine.DisposeAsync();
        }

        var afterShutdown = (await new StrategyRunStore(history.Store).GetRunByIdAsync(run.RunId))!;
        afterShutdown.LastLifecycleEvent.Should().Be(StrategyRunLifecycleEventType.Completed,
            "no undeliverable-fill failure may follow the self-finished run");
        logs.Messages.Should().NotContain(message => message.Contains(SelfFinishDrainTimedOutMessage, StringComparison.Ordinal));
    }

    [Fact]
    public async Task SelfFinish_WhenAcceptedFillNeverArrives_FinishesAfterDrainTimeout()
    {
        var drainTimeout = TimeSpan.FromMilliseconds(300);
        using var history = new RunHistoryFixture();
        var store = new StrategyRunStore(history.Store);
        var feed = new EndableMarketEventFeed();
        var cache = new LiveMarketDataCache();
        var gateway = new ControllableExecutionGateway();
        var handoff = new BlockingTradeEventPublisher();
        var strategy = new FinishRecordingLiveStrategy("self-finish-timeout-strategy");
        var catalog = new LiveStrategyCatalog().Register(strategy.StrategyId, _ => strategy);
        var logs = new SignallingLoggerFactory();
        var drainWaiting = logs.SignalOn(SelfFinishDrainWaitingMessage);
        var drainTimedOut = logs.SignalOn(SelfFinishDrainTimedOutMessage);
        var dataRoot = Path.Combine(Path.GetTempPath(), $"engine-self-finish-timeout-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataRoot);
        var auditTrail = new ExecutionAuditTrailService(
            new ExecutionAuditTrailOptions(Path.Combine(dataRoot, "audit")),
            NullLogger<ExecutionAuditTrailService>.Instance);
        await using var oms = new OrderManagementSystem(
            gateway,
            NullLogger<OrderManagementSystem>.Instance,
            tradeEventPublisher: handoff);
        await oms.StartAsync();
        var engine = CreateEngine(store, feed, cache, oms, catalog,
            new LiveTradingEngineOptions { StopFillDrainTimeout = drainTimeout }, auditTrail: auditTrail,
            loggerFactory: logs);
        var run = StrategyRunEntry.StartWithEvidence(
            strategy.StrategyId, strategy.Name, RunType.Paper, "self-finish-timeout-run",
            parameterSet: new Dictionary<string, string> { ["symbols"] = "AAPL" });
        await store.RecordRunAsync(run);

        try
        {
            (await engine.TryLaunchAsync(run)).Launched.Should().BeTrue();
            await WaitForLifecycleAsync(store, run.RunId, StrategyRunLifecycleEventType.Activated);
            await PublishFeedTradesUntilAsync(feed, cache, "AAPL", 100m, () => !gateway.Requests.IsEmpty);
            var request = FindRequest(gateway, run.RunId);

            // The accepted fill stays held in the OMS accounting handoff for the whole session.
            await gateway.PublishAsync(BuildFill(request));
            await handoff.Entered.Task.WaitAsync(WaitBudget);

            var elapsed = Stopwatch.StartNew();
            feed.End();

            await drainWaiting.WaitAsync(WaitBudget);
            await drainTimedOut.WaitAsync(WaitBudget);
            await strategy.Finished.Task.WaitAsync(WaitBudget);
            await WaitForLifecycleAsync(store, run.RunId, StrategyRunLifecycleEventType.Completed);
            await WaitUntilAsync(() => engine.ActiveRunIds.Count == 0);
            elapsed.Stop();

            elapsed.Elapsed.Should().BeGreaterThanOrEqualTo(drainTimeout,
                "the session waits out the drain timeout for the accepted fill");
            strategy.FillReceived.Task.IsCompleted.Should().BeFalse(
                "the fill never left the OMS handoff before the drain timed out");

            // A fill released after the drain gave up is still accounted, not silently dropped.
            handoff.Release();
            var failures = await WaitForFillDeliveryFailuresAsync(auditTrail, run.RunId, request.ClientOrderId);
            failures.Should().ContainSingle(entry => entry.OrderId == request.ClientOrderId);
        }
        finally
        {
            handoff.Release();
            await engine.DisposeAsync();
            await auditTrail.DisposeAsync();
            Directory.Delete(dataRoot, recursive: true);
        }
    }

    private static async Task PublishFeedTradesUntilAsync(
        EndableMarketEventFeed feed,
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
            feed.Publish(new LiveMarketEvent(trade.Timestamp, symbol, trade));
            await Task.Delay(25);
        }

        condition().Should().BeTrue("the strategy must route its order before the test proceeds");
    }

    /// <summary>Single-subscriber feed the test ends explicitly, as a finite live feed would.</summary>
    private sealed class EndableMarketEventFeed : ILiveMarketEventFeed
    {
        private readonly Channel<LiveMarketEvent> _events = Channel.CreateUnbounded<LiveMarketEvent>();

        public void Publish(LiveMarketEvent evt) => _events.Writer.TryWrite(evt);

        public void End() => _events.Writer.TryComplete();

        public IAsyncEnumerable<LiveMarketEvent> SubscribeAsync(
            IReadOnlyCollection<string> symbols,
            CancellationToken ct = default) =>
            _events.Reader.ReadAllAsync(ct);
    }

    private sealed class FinishRecordingLiveStrategy(string strategyId) : RecordingOrderLiveStrategy(strategyId)
    {
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool FillReceivedBeforeFinish { get; private set; }

        public override void OnFinished(IBacktestContext ctx)
        {
            FillReceivedBeforeFinish = FillReceived.Task.IsCompleted;
            base.OnFinished(ctx);
            Finished.TrySetResult();
        }
    }

    /// <summary>Logger factory that completes a task when a formatted message contains a marker.</summary>
    private sealed class SignallingLoggerFactory : ILoggerFactory
    {
        private readonly List<(string Marker, TaskCompletionSource Signal)> _signals = [];
        private readonly List<string> _messages = [];
        private readonly Lock _sync = new();

        public IReadOnlyList<string> Messages
        {
            get
            {
                lock (_sync)
                {
                    return _messages.ToArray();
                }
            }
        }

        public Task SignalOn(string marker)
        {
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_sync)
            {
                _signals.Add((marker, signal));
            }

            return signal.Task;
        }

        public ILogger CreateLogger(string categoryName) => new SignallingLogger(this);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        private void Record(string message)
        {
            lock (_sync)
            {
                _messages.Add(message);
                foreach (var (marker, signal) in _signals)
                {
                    if (message.Contains(marker, StringComparison.Ordinal))
                    {
                        signal.TrySetResult();
                    }
                }
            }
        }

        private sealed class SignallingLogger(SignallingLoggerFactory owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                owner.Record(formatter(state, exception));
        }
    }
}
