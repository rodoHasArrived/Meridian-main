using System.Runtime.CompilerServices;
using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.RuleEvaluation;
using Meridian.Execution.Adapters;
using Meridian.Execution.Interfaces;
using Meridian.Execution.Live;
using Meridian.Execution.Services;
using Meridian.Storage.Ledger;
using Meridian.Storage.Operations;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Live;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;
using ExecutionSdk = Meridian.Execution.Sdk;

namespace Meridian.Tests.Strategies;

/// <summary>
/// A paper or live run retains its strategy's decision trace as the strategy records it, joined
/// to the client order id the OMS saw, so the trace survives a host that never finishes.
/// </summary>
public sealed class LiveStrategyRunSessionDecisionTraceTests : IDisposable
{
    private static readonly DateTimeOffset EventTime = DateTimeOffset.Parse("2026-11-10T15:00:00Z");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-session-trace", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task EachDecision_IsRetainedBeforeTheNextEvent_SoAHostThatNeverFinishesKeepsIt()
    {
        var traces = new JsonlStrategyDecisionTraceStore(_root);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = StrategyRunEntry.Start("tracing-strategy", "Tracing strategy", RunType.Paper);
        var fixture = new Fixture(_root, run, traces, new GatedFeed(release.Task, TradeAt(0, 101m)));
        using var stop = new CancellationTokenSource();
        var running = fixture.Session.ExecuteAsync(stop.Token);

        // The feed is parked after one event: the run is mid-flight, as if the host had died here.
        var retained = await WaitForAsync(async () => (await traces.LoadAsync(run.RunId)).Decisions, static lines => lines.Count == 1);
        var line = retained.Single();
        line.Decision!.Input.SubjectId.Should().Be("AAPL");
        line.Decision.OrderId.Should().NotBeNull("the order was linked before the trace was flushed");
        line.ClientOrderId.Should().Be(fixture.Submitted.Single().ClientOrderId,
            "the trace names the client order id the OMS received");
        line.IntentId.Should().BeNull("a run without its own paper session submits orders, not intents");
        running.IsCompleted.Should().BeFalse("the trace was retained while the run was still executing");

        await stop.CancelAsync();
        release.TrySetResult();
        await running;
    }

    [Fact]
    public async Task CompletedPaperRun_DecisionOrderFillAndJournalPostingShareOneIdentityChain()
    {
        var traces = new JsonlStrategyDecisionTraceStore(_root);
        var journals = new FileLedgerJournalLogFactory(Path.Combine(_root, "journals"));
        var run = StrategyRunEntry.Start("tracing-strategy", "Tracing strategy", RunType.Paper);
        var fixture = new Fixture(_root, run, traces, new GatedFeed(Task.CompletedTask, TradeAt(0, 101m)), journals) { FillPrice = 101m };
        await fixture.Runs.RecordRunAsync(run);

        (await fixture.Session.ExecuteAsync(CancellationToken.None))!.State
            .Should().Be(Meridian.Contracts.Operations.OperationTerminalState.Succeeded);

        var decision = (await traces.LoadAsync(run.RunId)).Decisions.Should().ContainSingle().Subject;
        var orderId = decision.Decision!.OrderId!.Value;
        var request = fixture.Submitted.Should().ContainSingle().Subject;
        decision.ClientOrderId.Should().Be(request.ClientOrderId);
        decision.ClientOrderId.Should().Be($"{LiveStrategyRunSession.BuildClientOrderIdPrefix(run.RunId)}{orderId:N}");

        var completed = (await fixture.Runs.GetRunByIdAsync(run.RunId))!;
        var fill = completed.Metrics!.Fills.Should().ContainSingle().Subject;
        fill.OrderId.Should().Be(orderId, "the run's fill names the strategy order the decision placed");
        var posting = (await journals.LoadAsync(run.RunId))!.Journal
            .Should().ContainSingle(entry => entry.Metadata.FillId == fill.FillId).Subject;
        posting.Metadata.OrderId.Should().Be(orderId);
        posting.Metadata.IdempotencyKey.Should().Be($"strategy-run:{run.RunId}:{fill.FillId:D}:fill");
        posting.Metadata.Tags!["orderId"].Should().Be(request.ClientOrderId);
    }

    [Fact]
    public async Task StrategyWithoutATrace_WritesNoHistory()
    {
        var traces = new JsonlStrategyDecisionTraceStore(_root);
        var run = StrategyRunEntry.Start("plain-strategy", "Plain strategy", RunType.Paper);
        var fixture = new Fixture(_root, run, traces, new GatedFeed(Task.CompletedTask, TradeAt(0, 101m)), traceless: true);

        await fixture.Session.ExecuteAsync(CancellationToken.None);

        fixture.Submitted.Should().ContainSingle();
        File.Exists(traces.PathFor(run.RunId)).Should().BeFalse();
    }

    [Fact]
    public async Task UnwritableTraceHistory_DoesNotFailTheRun()
    {
        var run = StrategyRunEntry.Start("tracing-strategy", "Tracing strategy", RunType.Paper);
        var fixture = new Fixture(_root, run, new BrokenStore(), new GatedFeed(Task.CompletedTask, TradeAt(0, 101m)));

        (await fixture.Session.ExecuteAsync(CancellationToken.None))!.State
            .Should().Be(Meridian.Contracts.Operations.OperationTerminalState.Succeeded,
                "the trace explains decisions; losing it must not stop a run with positions open");
        fixture.Submitted.Should().ContainSingle();
    }

    [Fact]
    public async Task UnexpectedTraceFailure_AbandonsTheTraceWithAMarker_AndTheRunStillEndsCleanly()
    {
        var inner = new JsonlStrategyDecisionTraceStore(_root);
        var store = new RejectingDecisionsStore(inner);
        var run = StrategyRunEntry.Start("tracing-strategy", "Tracing strategy", RunType.Paper);
        var fixture = new Fixture(_root, run, store,
            new GatedFeed(Task.CompletedTask, TradeAt(0, 101m), TradeAt(1, 102m)))
        { FillPrice = 101m };
        await fixture.Runs.RecordRunAsync(run);

        (await fixture.Session.ExecuteAsync(CancellationToken.None))!.State
            .Should().Be(Meridian.Contracts.Operations.OperationTerminalState.Succeeded,
                "a trace failure of any kind must not fault the run or skip its teardown");
        fixture.Submitted.Should().ContainSingle();
        store.DecisionAppendAttempts.Should().Be(1, "a failure that would recur on every retry stops the capture");

        var completed = (await fixture.Runs.GetRunByIdAsync(run.RunId))!;
        completed.EndedAt.Should().NotBeNull("the run reached its terminal state");
        var load = await inner.LoadAsync(run.RunId);
        load.Decisions.Should().BeEmpty();
        load.Truncation!.Note.Should().Contain(nameof(ArgumentException)).And.Contain("not retained");
    }

    [Fact]
    public void TraceSource_IsFoundThroughTheLiveAdapterAndARestoredPause()
    {
        var strategy = new TracingStrategy();
        var adapter = new BacktestStrategyLiveAdapter("tracing-strategy", strategy);
        LiveStrategyRunSession.ResolveDecisionTraceSource(adapter).Should().BeSameAs(strategy);

        var context = new LiveStrategyExecutionContext(Substitute.For<IOrderGateway>(), new LiveMarketDataCache(),
            new PaperTradingPortfolio(100_000m), new HashSet<string> { "AAPL" });
        LiveStrategyRunSession.ResolveDecisionTraceSource(new RestoredPausedLiveStrategy(adapter, context))
            .Should().BeSameAs(strategy);
        LiveStrategyRunSession.ResolveDecisionTraceSource(new BacktestStrategyLiveAdapter("plain", new PlainStrategy()))
            .Should().BeNull();
    }

    private static async Task<T> WaitForAsync<T>(Func<Task<T>> read, Func<T, bool> done)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var value = await read();
            if (done(value))
                return value;
            await Task.Delay(20, timeout.Token);
        }
    }

    internal static LiveMarketEvent TradeAt(int seconds, decimal price) =>
        new(EventTime.AddSeconds(seconds), "AAPL",
            new Trade(EventTime.AddSeconds(seconds), "AAPL", price, 1, AggressorSide.Buy, seconds + 1))
        { Source = "synthetic", Sequence = seconds + 1 };

    internal sealed class Fixture
    {
        public Fixture(string root, StrategyRunEntry run, IStrategyDecisionTraceStore traces, ILiveMarketEventFeed feed,
            ILedgerJournalLogFactory? journals = null, bool traceless = false)
        {
            Runs = new StrategyRunStore(new FileOperationalCaseHistoryStore(Path.Combine(root, "runs")));
            IBacktestStrategy inner = traceless ? new PlainStrategy() : new TracingStrategy();
            var gateway = Substitute.For<IOrderGateway>();
            gateway.BrokerName.Returns("Paper");
            var context = new LiveStrategyExecutionContext(gateway, new LiveMarketDataCache(),
                new PaperTradingPortfolio(100_000m), new HashSet<string> { "AAPL" });
            var orders = Substitute.For<ExecutionSdk.IOrderManager>();
            orders.PlaceOrderAsync(Arg.Any<ExecutionSdk.OrderRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
            {
                var request = call.ArgAt<ExecutionSdk.OrderRequest>(0);
                Submitted.Add(request);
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
                        Status = FillPrice is null ? ExecutionSdk.OrderStatus.Accepted : ExecutionSdk.OrderStatus.Filled,
                        FilledQuantity = FillPrice is null ? 0m : request.Quantity,
                        AverageFillPrice = FillPrice,
                        LastUpdatedAt = EventTime
                    }
                };
            });
            Session = new LiveStrategyRunSession(run, new BacktestStrategyLiveAdapter(run.StrategyId, inner), context, feed, orders,
                Runs, auditTrail: null, NullLogger.Instance, useSynchronousFillFallback: true, fillReportQueueCapacity: 2,
                ledgerJournals: journals, decisionTraces: traces);
        }

        public List<ExecutionSdk.OrderRequest> Submitted { get; } = [];
        public decimal? FillPrice { get; init; }
        public StrategyRunStore Runs { get; }
        public LiveStrategyRunSession Session { get; }
    }

    /// <summary>Enters AAPL on the first trade it sees and records why, the way a designer run does.</summary>
    internal sealed class TracingStrategy : BacktestStrategyBase, IStrategyDecisionTraceSource
    {
        private readonly List<StrategyDecisionRecord> _records = [];

        public override string Name => "Tracing strategy";
        public IReadOnlyList<StrategyDecisionRecord> DecisionTraces => _records;

        public override void OnTrade(Trade trade, IBacktestContext ctx)
        {
            if (_records.Count == 0)
            {
                var record = StrategyDecisionTraceStoreTests.Decision(trade.Symbol, StrategyDecisionOutcome.Enter);
                _records.Add(record);
                var orderId = ctx.PlaceMarketOrder(trade.Symbol, 10);
                _records[0] = record with { OrderId = orderId };
                return;
            }

            if (_records.Count == 1)
            {
                // A second decision the strategy could not act on: it records why, and places nothing.
                var held = StrategyDecisionTraceStoreTests.Decision("MSFT", StrategyDecisionOutcome.Enter);
                _records.Add(held with
                {
                    Decision = held.Decision with
                    {
                        Reasons = [.. held.Decision.Reasons, new DecisionReason("buy-equities", 0.0, "POSITION_CAP_FULL",
                            "No order: 1 of 1 position slot(s) are held or pending")]
                    }
                });
            }
        }
    }

    internal sealed class PlainStrategy : BacktestStrategyBase
    {
        private bool _placed;
        public override string Name => "Plain strategy";

        public override void OnTrade(Trade trade, IBacktestContext ctx)
        {
            if (_placed)
                return;
            _placed = true;
            ctx.PlaceMarketOrder(trade.Symbol, 10);
        }
    }

    private sealed class BrokenStore : IStrategyDecisionTraceStore
    {
        public Task AppendAsync(string runId, IReadOnlyList<StoredStrategyDecisionTrace> lines, CancellationToken ct = default) =>
            throw new IOException("read-only volume");

        public Task<StrategyDecisionTraceLoad> LoadAsync(string runId, CancellationToken ct = default) =>
            Task.FromResult(StrategyDecisionTraceLoad.Empty);
    }

    /// <summary>
    /// Rejects every decision line the way an unserializable record would, and lets the truncation
    /// marker through to the real store.
    /// </summary>
    private sealed class RejectingDecisionsStore(IStrategyDecisionTraceStore inner) : IStrategyDecisionTraceStore
    {
        public int DecisionAppendAttempts { get; private set; }

        public Task AppendAsync(string runId, IReadOnlyList<StoredStrategyDecisionTrace> lines, CancellationToken ct = default)
        {
            if (lines.Any(static line => line.Kind == StoredStrategyDecisionTraceKinds.Decision))
            {
                DecisionAppendAttempts++;
                throw new ArgumentException("'NaN' is not a valid JSON number.");
            }

            return inner.AppendAsync(runId, lines, ct);
        }

        public Task<StrategyDecisionTraceLoad> LoadAsync(string runId, CancellationToken ct = default) => inner.LoadAsync(runId, ct);
    }

    /// <summary>Yields its events, then waits for <c>release</c> before ending the stream.</summary>
    internal sealed class GatedFeed(Task release, params LiveMarketEvent[] events) : ILiveMarketEventFeed
    {
        public async IAsyncEnumerable<LiveMarketEvent> SubscribeAsync(IReadOnlyCollection<string> symbols,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var evt in events)
                yield return evt;
            await release.WaitAsync(ct);
        }
    }
}
