using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Adapters;
using Meridian.Execution.Interfaces;
using Meridian.Execution.Live;
using Meridian.Execution.Services;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Live;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Xunit;
using ExecutionSdk = Meridian.Execution.Sdk;
using Fixture = Meridian.Tests.Strategies.StrategyRunResearchComparisonTests;
using Queue = Meridian.Contracts.Workstation.StrategyRunReviewQueueTokens;
using Reviews = Meridian.Contracts.Workstation.StrategyRunReviewTokens;
using Tokens = Meridian.Contracts.Workstation.StrategyRunMonitoringTokens;

namespace Meridian.Tests.Strategies;

/// <summary>What the live session retains while it runs, and what a reader makes of it.</summary>
public sealed class LiveStrategyRunSessionObservationTests : IDisposable
{
    private static readonly StrategyRunReadScope Scope = new("tenant-a", "company-a");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-session-observations", Guid.NewGuid().ToString("N"));
    private readonly StrategyRunStore _runs = new();
    private readonly DateTimeOffset _firstDay = new(DateTime.UtcNow.Date.AddHours(15), TimeSpan.Zero);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    /// <summary>
    /// Backtest, deployment draft, approval, running paper session, limit passed, reviewer's queue,
    /// review, host restart, end. The run buys 1,000 at 100 with 100,000 of capital, and the price
    /// is 90 when the first day closes: a fall of 10,000, or 0.10. The draft stated 8,500 and the
    /// backtest's largest fall was 0.08.
    /// </summary>
    [Fact]
    public async Task FromAnApprovedDraft_ARunningRunPastItsTolerance_ReachesTheReviewer_WhileItStillRuns()
    {
        var promotions = new JsonlPromotionRecordStore(Path.Combine(_root, "promotions"), NullLogger<JsonlPromotionRecordStore>.Instance);
        var drafts = new StrategyDeploymentDraftService(_runs, new JsonlStrategyDeploymentDraftStore(_root), promotions);
        var backtest = StrategyDeploymentDraftTests.Promotable(Fixture.Research());
        await _runs.RecordRunAsync(backtest);
        var draft = (await drafts.CreateAsync(new CreateStrategyDeploymentDraftRequest(
            backtest.RunId, "Paper sleeve", 100_000m, "USD", LossTolerance: 8_500m), Scope, "operator-1")).Draft!;
        var approval = await StrategyDeploymentDraftTests.ApproveAsync(
            new PromotionService(_runs, new BacktestToLivePromoter(), promotions, NullLogger<PromotionService>.Instance, deploymentDrafts: drafts),
            backtest, draft.EvidenceReference);
        approval.Success.Should().BeTrue(approval.Reason);
        var runId = approval.NewRunId!;

        var store = new JsonlStrategyRunObservationStore(_root);
        var engine = new Sessions();
        var monitoring = new StrategyRunMonitoringService(_runs, store, drafts, engine);
        var reviewStore = new JsonlStrategyRunReviewStore(_root);
        var reviews = new StrategyRunReviewService(_runs, reviewStore);
        var queue = new StrategyRunReviewQueueService(_runs, reviewStore, reviews, monitoring: monitoring);

        // The paper run starts and buys. Nothing has closed yet, so nothing can be concluded.
        var first = await StartAsync(runId, store, engine);
        await first.PublishAsync(_firstDay, 100m);
        await first.PublishAsync(_firstDay.AddDays(1), 90m);
        await WaitForAsync(store, runId, observations: 2);

        (await _runs.GetRunByIdAsync(runId))!.Metrics.Should().BeNull("a running run has retained no result");
        var running = (await monitoring.GetAsync(runId, Scope))!;
        running.Activity.Status.Should().Be(Tokens.ActivityActive);
        running.Observations.Select(observation => observation.Kind).Should().Equal(Tokens.ObservationDayClose, Tokens.ObservationOpened);
        var close = running.Observations[0];
        (close.StartingCapital, close.Equity, close.MaxDrawdown, close.MaxDrawdownFraction).Should().Be((100_000m, 90_000m, 10_000m, 0.10m));
        (close.FillCount, close.TradedNotional, close.OpenPositions, close.OrdersPlaced, close.OrdersRefused).Should().Be((1, 100_000m, 1, 1, 0));
        close.SessionDate.Should().Be(DateOnly.FromDateTime(_firstDay.UtcDateTime));
        running.Tolerance.Should().Be(new StrategyRunToleranceReadingDto(
            draft.DraftId, 1, 8_500m, "USD", 100_000m, 100_000m, 10_000m, Exceeded: true,
            OnExceeded: StrategyDeploymentDraftTokens.LossToleranceActionWarn));
        running.Findings[0].Detail.Should().Contain("Nothing was stopped: the draft asks for a warning only");

        var item = (await queue.GetAsync(Scope)).Items.Single(candidate => candidate.RunId == runId);
        item.State.Should().Be(Queue.StateRunningAttention);
        item.Urgency.Should().Be(Queue.UrgencyAct);
        first.Strategy.Status.Should().Be(StrategyStatus.Running, "reading a passed tolerance stops nothing");

        // A reviewer answers it; the promotion gate is untouched by a run that is still open.
        (await reviews.RecordAsync(runId, new RecordStrategyRunReviewRequest(Reviews.ConclusionSupportsNextStage, "Looks fine."), "reviewer-1", Scope))!
            .Status.Should().Be(Reviews.ResultRefused, "a run with no retained result cannot support a live promotion");
        (await reviews.RecordAsync(runId, new RecordStrategyRunReviewRequest(Reviews.ConclusionContinueObserving, "One gap; keep watching."), "reviewer-1", Scope))!
            .Status.Should().Be(Reviews.ResultRecorded);
        (await queue.GetAsync(Scope)).Items.Single(candidate => candidate.RunId == runId).State.Should().Be(Queue.StateObserving);

        // The host shuts down with the position open and starts again.
        first.Session.RequestStop(completeRun: false);
        (await first.Execution).Should().BeNull("a host shutdown leaves the run open");
        engine.Current = null;
        (await store.LoadAsync(runId)).Observations[^1].Should().Match<StrategyRunObservationDto>(last =>
            last.Kind == Tokens.ObservationEnded && last.OpenPositions == 1);
        (await queue.GetAsync(Scope)).Items.Single(candidate => candidate.RunId == runId)
            .RunningFindings!.Should().Contain(finding => finding.Code == Tokens.FindingNotLoaded);

        // The first restart is declined; the run must still be known to have been active.
        var suspended = (await _runs.GetRunByIdAsync(runId))!;
        await _runs.RecordLifecycleEventAsync(
            suspended.ActivationDeferred("Synthetic refusal."), StrategyRunLifecycleEventType.ActivationDeferred);
        var second = await StartAsync(runId, store, engine);
        await second.PublishAsync(_firstDay.AddDays(2), 90m);
        await second.PublishAsync(_firstDay.AddDays(3), 90m);
        await WaitForAsync(store, runId, observations: 5);

        var resumed = (await monitoring.GetAsync(runId, Scope))!;
        resumed.Observations[0].ResumesRun.Should().BeTrue();
        resumed.Observations[0].PreviousActivationId.Should().Be(close.ActivationId);
        resumed.Tolerance.Exceeded.Should().BeTrue("the fall was measured before the restart");
        resumed.Measures.Single(measure => measure.Code == "return-per-day").Observed.Should().BeNull();

        // The operator stops the run. Its result is retained and the ordinary review path takes over.
        second.Session.RequestStop(completeRun: true);
        (await second.Execution)!.State.Should().Be(OperationTerminalState.Succeeded);
        engine.Current = null;
        var ended = (await monitoring.GetAsync(runId, Scope))!;
        ended.Activity.Status.Should().Be(Tokens.ActivityEnded);
        ended.ObservationCount.Should().Be(6);
        (await queue.GetAsync(Scope)).Items.Single(candidate => candidate.RunId == runId).RunningFindings.Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task ObservationThatCannotBeStored_LeavesTheRunAsItWouldHaveBeen()
    {
        var run = StrategyRunEntry.Start("buy-once", "Buy once", RunType.Paper);
        await _runs.RecordRunAsync(run);
        var store = Substitute.For<IStrategyRunObservationStore>();
        store.AppendAsync(Arg.Any<StrategyRunObservationDto>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new IOException("Synthetic observation disk failure.")));

        var started = await StartAsync(run.RunId, store, new Sessions());
        await started.PublishAsync(_firstDay, 100m);
        await started.PublishAsync(_firstDay.AddDays(1), 90m);
        started.Complete();

        (await started.Execution)!.State.Should().Be(OperationTerminalState.Succeeded);
        var retained = (await _runs.GetRunByIdAsync(run.RunId))!;
        retained.Metrics!.Metrics.MaxDrawdown.Should().Be(10_000m);
        retained.Metrics.Fills.Should().ContainSingle();
        await store.Received().AppendAsync(Arg.Any<StrategyRunObservationDto>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunThatEndsWhileAFailedWriteWaits_WritesEverythingAtOnce_InOrder()
    {
        var run = StrategyRunEntry.Start("buy-once", "Buy once", RunType.Paper);
        await _runs.RecordRunAsync(run);
        var retained = new JsonlStrategyRunObservationStore(_root);
        var store = new OutageStore(retained);
        // This clock never moves, so the wait before the next attempt cannot run out by itself.
        var started = await StartAsync(run.RunId, store, new Sessions(), time: new FakeTimeProvider());
        await started.PublishAsync(_firstDay, 100m);
        await started.PublishAsync(_firstDay.AddDays(1), 90m);
        await store.Refused.Task.WaitAsync(TimeSpan.FromSeconds(30));

        store.Down = false;
        started.Complete();

        (await started.Execution.WaitAsync(TimeSpan.FromSeconds(30)))!.State.Should().Be(OperationTerminalState.Succeeded);
        (await retained.LoadAsync(run.RunId)).Observations.Select(observation => observation.Kind)
            .Should().Equal(Tokens.ObservationOpened, Tokens.ObservationDayClose, Tokens.ObservationEnded);
    }

    [Fact]
    public async Task RunThatEndsWhileTheStoreStaysDown_EndsInBoundedTime_AndNamesWhatWasNotSaved()
    {
        var run = StrategyRunEntry.Start("buy-once", "Buy once", RunType.Paper);
        await _runs.RecordRunAsync(run);
        var store = new OutageStore(new JsonlStrategyRunObservationStore(_root));
        var time = new FakeTimeProvider();
        var log = new ErrorLog();
        var started = await StartAsync(run.RunId, store, new Sessions(), time: time, logger: log);
        await started.PublishAsync(_firstDay, 100m);
        await started.PublishAsync(_firstDay.AddDays(1), 90m);
        await store.Refused.Task.WaitAsync(TimeSpan.FromSeconds(30));
        started.Complete();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!started.Execution.IsCompleted)
        {
            time.Advance(TimeSpan.FromMilliseconds(500));
            await Task.Delay(10, timeout.Token);
        }

        (await started.Execution)!.State.Should().Be(OperationTerminalState.Succeeded, "monitoring does not decide the run's outcome");
        store.Attempts.Should().BeGreaterThan(1, "the ending session tries once more");
        log.Errors.Should().ContainSingle().Which
            .Should().Contain("3 of its observations").And.Contain(Tokens.ObservationOpened)
            .And.Contain(Tokens.ObservationDayClose).And.Contain(Tokens.ObservationEnded);
        var attempts = store.Attempts;
        time.Advance(TimeSpan.FromMinutes(5));
        await Task.Delay(50);
        store.Attempts.Should().Be(attempts, "the writer stopped with the session");
    }

    [Fact]
    public async Task StoreThatNeverAnswers_DelaysNeitherTheStrategyNorTheRunsOutcome()
    {
        var run = StrategyRunEntry.Start("buy-once", "Buy once", RunType.Paper);
        await _runs.RecordRunAsync(run);
        var store = Substitute.For<IStrategyRunObservationStore>();
        store.AppendAsync(Arg.Any<StrategyRunObservationDto>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.Delay(Timeout.Infinite, call.ArgAt<CancellationToken>(1)));

        var started = await StartAsync(run.RunId, store, new Sessions());
        // Both events are processed, across a day close, while the first write is still pending.
        await started.PublishAsync(_firstDay, 100m);
        await started.PublishAsync(_firstDay.AddDays(1), 90m);
        started.Execution.IsCompleted.Should().BeFalse();
        started.Complete();

        (await started.Execution.WaitAsync(TimeSpan.FromSeconds(30)))!.State.Should().Be(OperationTerminalState.Succeeded);
    }

    [Fact]
    public async Task RefusedOrders_AreCounted_AndLeaveNoFill()
    {
        var run = StrategyRunEntry.Start("buy-once", "Buy once", RunType.Paper);
        await _runs.RecordRunAsync(run);
        var store = new JsonlStrategyRunObservationStore(_root);

        var started = await StartAsync(run.RunId, store, new Sessions(), refuse: true);
        await started.PublishAsync(_firstDay, 100m);
        await started.PublishAsync(_firstDay.AddHours(1), 100m);
        started.Complete();
        await started.Execution;

        var last = (await store.LoadAsync(run.RunId)).Observations[^1];
        (last.OrdersPlaced, last.OrdersRefused, last.OrdersWorking, last.FillCount).Should().Be((2, 2, 0, 0));
        last.Equity.Should().Be(last.StartingCapital);
        last.EventsProcessed.Should().Be(2);
    }

    [Fact]
    public async Task OrderWithAnUnknownBrokerOutcome_StaysWorking_AndIsNeitherRefusedNorReportedDead()
    {
        var run = StrategyRunEntry.Start("buy-once", "Buy once", RunType.Paper);
        await _runs.RecordRunAsync(run);
        var store = new JsonlStrategyRunObservationStore(_root);

        var started = await StartAsync(run.RunId, store, new Sessions(), uncertain: true);
        await started.PublishAsync(_firstDay, 100m);
        await started.PublishAsync(_firstDay.AddDays(1), 100m);
        await WaitForAsync(store, run.RunId, observations: 2);

        var close = (await store.LoadAsync(run.RunId)).Observations.Single(observation => observation.Kind == Tokens.ObservationDayClose);
        (close.OrdersPlaced, close.OrdersRefused, close.OrdersWorking, close.FillCount).Should().Be((1, 0, 1, 0));
        started.Strategy.Terminated.Should().BeEmpty("the broker may still hold the order, so the strategy must not send it again");
        started.Complete();
        await started.Execution;
    }

    [Theory]
    [InlineData(true)] // the fill report states no price, so nothing is booked
    [InlineData(false)] // the send failed, and the broker may have the order
    public async Task OrderWhoseFillsAreNotKnown_IsRetained_SoTheRunsHoldingsAreNotTakenAsCertain(bool unpriced)
    {
        var run = StrategyRunEntry.Start("buy-once", "Buy once", RunType.Paper);
        await _runs.RecordRunAsync(run);
        var store = new JsonlStrategyRunObservationStore(_root);

        var started = await StartAsync(run.RunId, store, new Sessions(), unpriced: unpriced, sendFails: !unpriced);
        await started.PublishAsync(_firstDay, 100m);
        started.Complete();
        await started.Execution;

        var last = (await store.LoadAsync(run.RunId)).Observations[^1];
        (last.OrdersNotAccounted, last.OrdersWorking, last.FillCount).Should().Be((1, 0, 0));
    }

    private async Task<Started> StartAsync(string runId, IStrategyRunObservationStore store, Sessions engine, bool refuse = false, TimeProvider? time = null, ILogger? logger = null, bool uncertain = false, bool unpriced = false, bool sendFails = false)
    {
        var run = (await _runs.GetRunByIdAsync(runId))!;
        var feed = new Feed();
        var cache = new LiveMarketDataCache();
        var gateway = Substitute.For<IOrderGateway>();
        gateway.BrokerName.Returns("Paper");
        var context = new LiveStrategyExecutionContext(gateway, cache, new PaperTradingPortfolio(100_000m), new HashSet<string> { "AAPL" });
        var orders = Substitute.For<ExecutionSdk.IOrderManager>();
        orders.PlaceOrderAsync(Arg.Any<ExecutionSdk.OrderRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var request = call.ArgAt<ExecutionSdk.OrderRequest>(0);
            if (sendFails)
                throw new IOException("Synthetic send failure.");
            if (refuse)
                return new ExecutionSdk.OrderResult { Success = false, OrderId = request.ClientOrderId!, ErrorMessage = "Synthetic refusal." };
            if (uncertain)
                return new ExecutionSdk.OrderResult { Success = false, OrderId = request.ClientOrderId!, RequiresOrderReconciliation = true, ErrorMessage = "Synthetic lost answer." };
            return new ExecutionSdk.OrderResult
            {
                Success = true,
                OrderId = request.ClientOrderId!,
                OrderState = new ExecutionSdk.OrderState
                {
                    OrderId = request.ClientOrderId!,
                    Symbol = request.Symbol,
                    Side = request.Side,
                    Type = request.Type,
                    Quantity = request.Quantity,
                    FilledQuantity = request.Quantity,
                    Status = ExecutionSdk.OrderStatus.Filled,
                    AverageFillPrice = unpriced ? null : 100m,
                    LastUpdatedAt = DateTimeOffset.UtcNow
                }
            };
        });
        // A resumed strategy holds what it bought and does not buy again.
        var strategy = new BuyOnceStrategy(run.StrategyId, hasBought: run.LastActivationId is not null, retry: refuse);
        var session = new LiveStrategyRunSession(run, strategy, context, feed, orders, _runs, auditTrail: null,
            logger ?? NullLogger.Instance, useSynchronousFillFallback: true, fillReportQueueCapacity: 8);
        session.SetObservationStore(store, timeProvider: time);
        engine.Current = session;
        return new Started(session, strategy, feed, cache, session.ExecuteAsync(CancellationToken.None));
    }

    private static async Task WaitForAsync(IStrategyRunObservationStore store, string runId, int observations)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while ((await store.LoadAsync(runId, timeout.Token)).Observations.Count < observations)
            await Task.Delay(10, timeout.Token);
    }

    private sealed record Started(
        LiveStrategyRunSession Session, BuyOnceStrategy Strategy, Feed Feed, LiveMarketDataCache Cache, Task<VerifiedOperationOutcome?> Execution)
    {
        private long _sequence;

        /// <summary>Publishes a trade and returns once the session has processed it.</summary>
        public async Task PublishAsync(DateTimeOffset at, decimal price)
        {
            var trade = new Trade(at, "AAPL", price, 100, AggressorSide.Buy, ++_sequence);
            Cache.RecordTrade("AAPL", trade);
            await Feed.Events.Writer.WriteAsync(new LiveMarketEvent(at, "AAPL", trade));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (Strategy.TradesSeen < _sequence)
                await Task.Delay(5, timeout.Token);
        }

        public void Complete() => Feed.Events.Writer.Complete();
    }

    private sealed class ErrorLog : ILogger
    {
        public ConcurrentQueue<string> Errors { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error)
                Errors.Enqueue(formatter(state, exception));
        }
    }

    private sealed class OutageStore(IStrategyRunObservationStore inner) : IStrategyRunObservationStore
    {
        private int _attempts;

        public volatile bool Down = true;

        public int Attempts => Volatile.Read(ref _attempts);

        public TaskCompletionSource Refused { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task AppendAsync(StrategyRunObservationDto observation, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _attempts);
            if (!Down)
                return inner.AppendAsync(observation, ct);
            Refused.TrySetResult();
            return Task.FromException(new IOException("Synthetic observation disk failure."));
        }

        public Task<StrategyRunObservationLoad> LoadAsync(string runId, CancellationToken ct = default) => inner.LoadAsync(runId, ct);
    }

    private sealed class Sessions : IStrategyRunActivitySource
    {
        public LiveStrategyRunSession? Current { get; set; }

        public StrategyRunActivity? ReadActivity(string runId) => Current?.RunId == runId ? Current.ReadActivity() : null;
    }

    private sealed class Feed : ILiveMarketEventFeed
    {
        public Channel<LiveMarketEvent> Events { get; } = Channel.CreateUnbounded<LiveMarketEvent>();

        public async IAsyncEnumerable<LiveMarketEvent> SubscribeAsync(
            IReadOnlyCollection<string> symbols, [EnumeratorCancellation] CancellationToken ct = default)
        {
            await foreach (var next in Events.Reader.ReadAllAsync(ct))
                yield return next;
        }
    }

    private sealed class BuyOnceStrategy(string strategyId, bool hasBought, bool retry) : BacktestStrategyBase, ILiveStrategy, ILiveOrderOutcomeObserver
    {
        private bool _bought = hasBought;
        private int _tradesSeen;
        public override string Name => "Buy once";
        public string StrategyId => strategyId;
        public StrategyStatus Status { get; private set; } = StrategyStatus.Registered;
        public int TradesSeen => Volatile.Read(ref _tradesSeen);
        public System.Collections.Concurrent.ConcurrentQueue<LiveOrderOutcome> Terminated { get; } = new();

        public void OnOrderTerminated(Guid orderId, LiveOrderOutcome outcome) => Terminated.Enqueue(outcome);

        public override void OnTrade(Trade trade, IBacktestContext ctx)
        {
            if (!_bought)
                ctx.PlaceMarketOrder("AAPL", 1_000);
            _bought = !retry;
            Interlocked.Increment(ref _tradesSeen);
        }

        public Task StartAsync(IExecutionContext ctx, CancellationToken ct = default)
        {
            Status = StrategyStatus.Running;
            return Task.CompletedTask;
        }

        public Task PauseAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task StopAsync(CancellationToken ct = default)
        {
            Status = StrategyStatus.Stopped;
            return Task.CompletedTask;
        }
    }
}
