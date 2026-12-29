using System.Runtime.CompilerServices;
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
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Storage.Operations;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Live;
using Meridian.Strategies.Models;
using Meridian.Strategies.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;
using ExecutionSdk = Meridian.Execution.Sdk;

namespace Meridian.Tests.Strategies;

/// <summary>What a run's journal holds when delivery, storage or the strategy goes wrong.</summary>
public sealed class LiveStrategyRunSessionJournalTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-session-journal", Guid.NewGuid().ToString("N"));
    private readonly StrategyRunEntry _run = StrategyRunEntry.Start("journal-strategy", "Journal strategy", RunType.Paper);

    private FileLedgerJournalLogFactory Journals => new(Path.Combine(_root, "journals"));
    private StrategyRunStore Store => new(new FileOperationalCaseHistoryStore(Path.Combine(_root, "runs")));

    [Fact]
    public async Task RedeliveredFillOfAnUntrackedOrder_IsJournaledOnce_AndOtherRunsFillsAreNot()
    {
        var session = CreateSession(Journals, new FillStrategy());
        var late = Fill(LiveStrategyRunSession.BuildClientOrderIdPrefix(_run.RunId) + "beforerestart");
        await session.EnqueueExecutionReportAsync(late);
        await session.EnqueueExecutionReportAsync(late);
        await session.EnqueueExecutionReportAsync(Fill(LiveStrategyRunSession.BuildClientOrderIdPrefix("another-run") + "1"));
        await session.EnqueueExecutionReportAsync(Fill("manual-order"));

        (await session.ExecuteAsync(CancellationToken.None))!.State.Should().Be(OperationTerminalState.Succeeded);

        // Opening capital, the late fill, and the strategy's own order.
        var journal = (await Journals.LoadAsync(_run.RunId))!.Journal;
        journal.Should().HaveCount(3);
        journal.Count(entry => entry.Metadata.Tags!["strategyRun.sequence"] != "0"
            && entry.Metadata.Tags.GetValueOrDefault("orderId") == late.ClientOrderId).Should().Be(1);
    }

    [Theory]
    [InlineData(0)] // the opening capital cannot be stored
    [InlineData(1)] // the first fill cannot be stored
    public async Task JournalThatCannotBeStored_FailsTheRun(int storedBeforeFailure)
    {
        var strategy = new FillStrategy();
        var session = CreateSession(new FailingJournals(Journals, storedBeforeFailure), strategy);

        var outcome = await session.ExecuteAsync(CancellationToken.None);

        outcome!.State.Should().Be(OperationTerminalState.Failed);
        var retained = (await Store.GetRunByIdAsync(_run.RunId))!;
        retained.TerminalStatus.Should().Be(StrategyRunStatus.Failed);
        retained.ExceptionMessage.Should().Contain("Synthetic journal disk failure");
        strategy.Status.Should().Be(StrategyStatus.Stopped, "the strategy must still be cleaned up");
    }

    [Fact]
    public async Task StrategyFailureAfterAFill_KeepsTheFillInTheJournal_AndTheJournalOutOfTheSnapshot()
    {
        var session = CreateSession(Journals, new FillStrategy(throwOnFill: true));

        (await session.ExecuteAsync(CancellationToken.None))!.State.Should().Be(OperationTerminalState.Failed);

        (await Journals.LoadAsync(_run.RunId))!.Journal.Should().HaveCount(2, "the broker's fill happened whatever the strategy did next");
        var retained = (await Store.GetRunByIdAsync(_run.RunId))!;
        retained.TerminalStatus.Should().Be(StrategyRunStatus.Failed);
        (retained.Metrics?.Ledger?.Journal.Count ?? 0).Should().Be(0);
    }

    private LiveStrategyRunSession CreateSession(ILedgerJournalLogFactory journals, ILiveStrategy strategy)
    {
        var gateway = Substitute.For<IOrderGateway>();
        gateway.BrokerName.Returns("Paper");
        var context = new LiveStrategyExecutionContext(gateway, new LiveMarketDataCache(),
            new PaperTradingPortfolio(100_000m), new HashSet<string> { "AAPL" });
        var orders = Substitute.For<ExecutionSdk.IOrderManager>();
        orders.PlaceOrderAsync(Arg.Any<ExecutionSdk.OrderRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var request = call.ArgAt<ExecutionSdk.OrderRequest>(0);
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
                    AverageFillPrice = 100m,
                    LastUpdatedAt = DateTimeOffset.UtcNow
                }
            };
        });
        return new LiveStrategyRunSession(_run, strategy, context, new OneTradeFeed(), orders, Store, auditTrail: null,
            NullLogger.Instance, useSynchronousFillFallback: true, fillReportQueueCapacity: 8, ledgerJournals: journals);
    }

    private static ExecutionSdk.ExecutionReport Fill(string orderId) => new()
    {
        OrderId = orderId,
        ClientOrderId = orderId,
        ReportType = ExecutionSdk.ExecutionReportType.Fill,
        Symbol = "AAPL",
        Side = ExecutionSdk.OrderSide.Buy,
        OrderStatus = ExecutionSdk.OrderStatus.Filled,
        OrderQuantity = 5m,
        FilledQuantity = 5m,
        FillPrice = 90m,
        Timestamp = new DateTimeOffset(2026, 3, 2, 14, 30, 0, TimeSpan.Zero)
    };

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private sealed class FillStrategy(bool throwOnFill = false) : BacktestStrategyBase, ILiveStrategy
    {
        public override string Name => "Journal strategy";
        public string StrategyId => "journal-strategy";
        public StrategyStatus Status { get; private set; } = StrategyStatus.Registered;

        public override void OnTrade(Trade trade, IBacktestContext ctx) => ctx.PlaceMarketOrder("AAPL", 10);

        public override void OnOrderFill(FillEvent fill, IBacktestContext ctx)
        {
            if (throwOnFill)
                throw new InvalidOperationException("Synthetic strategy failure.");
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

    private sealed class OneTradeFeed : ILiveMarketEventFeed
    {
        public async IAsyncEnumerable<LiveMarketEvent> SubscribeAsync(IReadOnlyCollection<string> symbols,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            var timestamp = DateTimeOffset.UtcNow;
            yield return new LiveMarketEvent(timestamp, "AAPL", new Trade(timestamp, "AAPL", 100m, 1, AggressorSide.Buy, 1));
            await Task.CompletedTask;
        }
    }

    private sealed class FailingJournals(ILedgerJournalLogFactory inner, int stored) : ILedgerJournalLogFactory
    {
        public ILedgerJournalLog Open(string scopeId, LedgerPolicy? policy) => new FailingLog(inner.Open(scopeId, policy), stored);
        public Task<LedgerJournalChainVerification?> VerifyAsync(string scopeId, CancellationToken ct = default) => inner.VerifyAsync(scopeId, ct);
        public Task<IReadOnlyLedger?> LoadAsync(string scopeId, CancellationToken ct = default) => inner.LoadAsync(scopeId, ct);
    }

    private sealed class FailingLog(ILedgerJournalLog inner, int stored) : ILedgerJournalLog
    {
        private int _stored;
        public string ScopeId => inner.ScopeId;
        public Task AppendAsync(JournalEntry entry, CancellationToken ct = default)
            => _stored++ < stored ? inner.AppendAsync(entry, ct) : throw new IOException("Synthetic journal disk failure.");
        public Task<Meridian.Ledger.Ledger> LoadLedgerAsync(CancellationToken ct = default) => inner.LoadLedgerAsync(ct);
        public Task<LedgerJournalChainVerification> VerifyAsync(CancellationToken ct = default) => inner.VerifyAsync(ct);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
