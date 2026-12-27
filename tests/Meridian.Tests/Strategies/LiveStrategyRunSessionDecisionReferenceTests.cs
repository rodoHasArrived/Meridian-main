using System.Runtime.CompilerServices;
using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Operations;
using Meridian.Execution.Adapters;
using Meridian.Execution.Interfaces;
using Meridian.Execution.Live;
using Meridian.Execution.Services;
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
/// A strategy order carries the price in the market event the strategy was handling when it
/// placed the order, so execution cost can later be measured from the decision and not only from
/// dispatch. The price is evidence only: an order in another symbol carries none, never a guess
/// from an older price in the feed cache.
/// </summary>
public sealed class LiveStrategyRunSessionDecisionReferenceTests
{
    private static readonly DateTimeOffset EventTime = DateTimeOffset.Parse("2026-11-10T15:00:00Z");

    [Fact]
    public async Task OrderPlacedWhileHandlingATrade_CarriesThatTradesPriceAndTime()
    {
        using var fixture = new Fixture("AAPL", new Trade(EventTime, "AAPL", 100.25m, 1, AggressorSide.Buy, 1));

        var outcome = await fixture.Session.ExecuteAsync(CancellationToken.None);

        outcome!.State.Should().Be(OperationTerminalState.Succeeded);
        var request = fixture.Submitted.Should().ContainSingle().Subject;
        // The feed cache still holds an older AAPL trade at 90. The event in hand, 100.25, is what the strategy acted on.
        request.DecisionReference.Should().Be(new ExecutionSdk.OrderMarketReference(
            100.25m, EventTime, ExecutionSdk.OrderDecisionReferenceSources.Trade));
        // The limit the strategy chose is a term of the order, not the price it was looking at.
        request.LimitPrice.Should().Be(99m);
    }

    [Fact]
    public async Task OrderPlacedWhileHandlingABar_CarriesTheBarsClose()
    {
        using var fixture = new Fixture("AAPL", new HistoricalBar("AAPL", DateOnly.FromDateTime(EventTime.UtcDateTime),
            Open: 99m, High: 102m, Low: 98m, Close: 101.50m, Volume: 1_000, Source: "synthetic"));

        await fixture.Session.ExecuteAsync(CancellationToken.None);

        fixture.Submitted.Should().ContainSingle().Which.DecisionReference.Should().Be(new ExecutionSdk.OrderMarketReference(
            101.50m, EventTime, ExecutionSdk.OrderDecisionReferenceSources.BarClose));
    }

    [Fact]
    public async Task OrderInAnotherSymbolThanTheEvent_CarriesNoDecisionPrice()
    {
        using var fixture = new Fixture("MSFT", new Trade(EventTime, "AAPL", 100.25m, 1, AggressorSide.Buy, 1));

        var outcome = await fixture.Session.ExecuteAsync(CancellationToken.None);

        outcome!.State.Should().Be(OperationTerminalState.Succeeded);
        fixture.Submitted.Should().ContainSingle().Which.DecisionReference.Should().BeNull(
            "an AAPL trade at 100.25 says nothing about the price of MSFT");
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _dataRoot = Path.Combine(Path.GetTempPath(), $"session-decision-{Guid.NewGuid():N}");

        public List<ExecutionSdk.OrderRequest> Submitted { get; } = [];
        public LiveStrategyRunSession Session { get; }

        public Fixture(string orderSymbol, Meridian.Contracts.Domain.Events.MarketEventPayload payload)
        {
            var run = StrategyRunEntry.Start("ordering-strategy", "Ordering strategy", RunType.Paper);
            var repository = new StrategyRunStore(new FileOperationalCaseHistoryStore(_dataRoot));
            var gateway = Substitute.For<IOrderGateway>();
            gateway.BrokerName.Returns("Paper");
            // An older price in the feed cache. It must never stand in for the event in hand.
            var feed = new LiveMarketDataCache();
            feed.Subscribe("AAPL");
            feed.RecordTrade("AAPL", new Trade(EventTime.AddHours(-3), "AAPL", 90m, 1, AggressorSide.Buy, 1));
            var context = new LiveStrategyExecutionContext(gateway, feed,
                new PaperTradingPortfolio(100_000m), new HashSet<string> { "AAPL", "MSFT" });

            var orders = Substitute.For<ExecutionSdk.IOrderManager>();
            orders.PlaceOrderAsync(Arg.Any<ExecutionSdk.OrderRequest>(), Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    var request = callInfo.ArgAt<ExecutionSdk.OrderRequest>(0);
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
                            Status = ExecutionSdk.OrderStatus.Accepted,
                            LastUpdatedAt = DateTimeOffset.UtcNow
                        }
                    };
                });

            Session = new LiveStrategyRunSession(run, new OrderingStrategy(orderSymbol), context, new OneEventFeed(payload),
                orders, repository, auditTrail: null,
                NullLogger.Instance, useSynchronousFillFallback: true, fillReportQueueCapacity: 2);
        }

        public void Dispose()
        {
            if (Directory.Exists(_dataRoot))
                Directory.Delete(_dataRoot, recursive: true);
        }
    }

    private sealed class OrderingStrategy(string orderSymbol) : BacktestStrategyBase, ILiveStrategy
    {
        private bool _ordered;

        public override string Name => "Ordering strategy";
        public string StrategyId => "ordering-strategy";
        public StrategyStatus Status { get; private set; } = StrategyStatus.Registered;

        public override void OnTrade(Trade trade, IBacktestContext ctx) => Order(ctx);
        public override void OnBar(HistoricalBar bar, IBacktestContext ctx) => Order(ctx);

        private void Order(IBacktestContext ctx)
        {
            if (_ordered)
                return;
            _ordered = true;
            ctx.PlaceLimitOrder(orderSymbol, 10, 99m);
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

    private sealed class OneEventFeed(Meridian.Contracts.Domain.Events.MarketEventPayload payload) : ILiveMarketEventFeed
    {
        public async IAsyncEnumerable<LiveMarketEvent> SubscribeAsync(IReadOnlyCollection<string> symbols,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return new LiveMarketEvent(EventTime, "AAPL", payload);
            await Task.CompletedTask;
        }
    }
}
