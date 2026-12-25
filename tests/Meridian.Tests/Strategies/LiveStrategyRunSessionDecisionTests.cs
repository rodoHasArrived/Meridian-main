using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Events;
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
/// Each order a strategy run places says which call of the strategy placed it and, for a market
/// event, exactly which observation the strategy was handling.
/// </summary>
public sealed class LiveStrategyRunSessionDecisionTests
{
    private static readonly DateTimeOffset EventTime = DateTimeOffset.Parse("2026-11-10T15:00:00Z");

    [Fact]
    public async Task OrdersPlacedInOneCall_ShareADecision_AndTheNextEventIsAnother()
    {
        var first = TradeAt(0, 100.25m, sequence: 41);
        var second = TradeAt(1, 100.50m, sequence: 42);
        using var fixture = new Fixture(ctx =>
        {
            ctx.PlaceMarketOrder("AAPL", 10);
            ctx.PlaceMarketOrder("MSFT", -10);
        }, first, second);

        await fixture.RunAsync();

        fixture.Submitted.Should().HaveCount(4);
        var decisions = fixture.Submitted.Select(order => order.StrategyDecision!).ToArray();
        decisions[0].Should().Be(decisions[1], "one call placed both legs");
        decisions[2].Should().Be(decisions[3]);
        decisions[2].DecisionId.Should().NotBe(decisions[0].DecisionId);
        decisions[2].Sequence.Should().Be(decisions[0].Sequence + 1);
        decisions[0].RunId.Should().Be(fixture.RunId);
        decisions[0].Trigger.Should().Be(ExecutionSdk.StrategyDecisionTriggers.Trade);
        decisions[0].TriggeredAt.Should().Be(EventTime);
        // The MSFT leg is not priced from an AAPL trade, but it was decided on one.
        fixture.Submitted[1].DecisionReference.Should().BeNull();
        decisions[1].TriggerSymbol.Should().Be("AAPL");
        decisions[0].Data!.Source.Should().Be("synthetic");
        decisions[0].Data!.Sequence.Should().Be(41);
        decisions[0].Data!.ContentSha256.Should().NotBe(decisions[2].Data!.ContentSha256);
    }

    [Fact]
    public async Task RestartedRun_CountsFromOneAgain_WithoutReusingADecisionId()
    {
        var run = StrategyRunEntry.Start("deciding-strategy", "Deciding strategy", RunType.Paper);
        using var before = new Fixture(static ctx => ctx.PlaceMarketOrder("AAPL", 10), run, TradeAt(0, 100m, 1));
        await before.RunAsync();
        using var after = new Fixture(static ctx => ctx.PlaceMarketOrder("AAPL", 10), run, TradeAt(0, 100m, 1));
        await after.RunAsync();

        var earlier = before.Submitted.Should().ContainSingle().Which.StrategyDecision!;
        var later = after.Submitted.Should().ContainSingle().Which.StrategyDecision!;
        later.RunId.Should().Be(earlier.RunId);
        later.Sequence.Should().Be(earlier.Sequence);
        later.DecisionId.Should().NotBe(earlier.DecisionId);
        // The same observation is still recognisably the same one.
        later.Data.Should().Be(earlier.Data);
        // The id follows from the recorded parts, so it can be checked from the record alone.
        ExecutionSdk.StrategyDecision.Create(later.RunId, later.ActivationId, later.Sequence, later.Trigger, later.TriggeredAt)
            .DecisionId.Should().Be(later.DecisionId);
    }

    [Fact]
    public async Task OrderPlacedWhenTheStrategyStarts_IsAttributedToTheStartWithNoObservation()
    {
        using var fixture = new Fixture(static _ => { }, TradeAt(0, 100m, 1)) { OnInitialize = ctx => ctx.PlaceMarketOrder("AAPL", 10) };

        await fixture.RunAsync();

        var decision = fixture.Submitted.Should().ContainSingle().Which.StrategyDecision!;
        decision.Trigger.Should().Be(ExecutionSdk.StrategyDecisionTriggers.Start);
        decision.Data.Should().BeNull();
    }

    [Fact]
    public async Task OrderPlacedOnAFill_IsAttributedToTheFill_NotToTheEventBeforeIt()
    {
        using var fixture = new Fixture(static ctx => ctx.PlaceMarketOrder("AAPL", 10), TradeAt(0, 100m, 1), TradeAt(1, 100m, 2))
        {
            FillPrice = 100m,
            OnFill = static ctx => ctx.PlaceMarketOrder("MSFT", -10)
        };

        await fixture.RunAsync();

        var hedge = fixture.Submitted.First(order => order.Symbol == "MSFT").StrategyDecision!;
        hedge.Trigger.Should().Be(ExecutionSdk.StrategyDecisionTriggers.OrderFill);
        hedge.TriggerSymbol.Should().Be("AAPL");
        hedge.Data.Should().BeNull();
        hedge.DecisionId.Should().NotBe(fixture.Submitted[0].StrategyDecision!.DecisionId);
    }

    [Fact]
    public async Task EventFromAnUnnamedProvider_LeavesTheSourceUnknown()
    {
        using var fixture = new Fixture(static ctx => ctx.PlaceMarketOrder("AAPL", 10),
            TradeAt(0, 100m, 0) with { Source = null });

        await fixture.RunAsync();

        var data = fixture.Submitted.Should().ContainSingle().Which.StrategyDecision!.Data!;
        data.Source.Should().BeNull();
        data.Sequence.Should().BeNull();
        data.ContentSha256.Should().HaveLength(64);
    }

    [Theory]
    [InlineData(true, 7L)]
    [InlineData(false, null)]
    public async Task Quote_KeepsItsSequence_OnlyWhenTheProviderSentIt(bool isProviderSequence, long? expected)
    {
        var quote = BboQuotePayload.FromUpdate(EventTime, "AAPL", 100m, 1, 101m, 1, 7)
            with
        { IsProviderSequence = isProviderSequence };
        using var fixture = new Fixture(static ctx => ctx.PlaceMarketOrder("AAPL", 10),
            new LiveMarketEvent(EventTime, "AAPL", quote) { Source = "ALPACA", Sequence = 7 });

        await fixture.RunAsync();

        fixture.Submitted.Should().ContainSingle().Which.StrategyDecision!.Data!.Sequence.Should().Be(expected);
    }

    [Fact]
    public async Task Decision_KeepsTheProviderAgreementKnownWhenItWasMade_AndAFailedCheckNeverStopsTheOrder()
    {
        var disputed = new ExecutionSdk.StrategyDecisionAgreement(ExecutionSdk.StrategyDecisionAgreementStatuses.Disputed, EventTime)
        {
            Dispute = new("Price", "100", "POLYGON", "102", 1.960784m, 0.5)
        };
        var agreement = Substitute.For<IStrategyDecisionAgreementSource>();
        agreement.Read("AAPL", "synthetic", EventTime, Arg.Is<Trade>(static trade => trade.Price == 100m)).Returns(disputed);
        agreement.Read("AAPL", "synthetic", EventTime.AddSeconds(1), Arg.Any<MarketEventPayload>())
            .Returns(_ => throw new InvalidOperationException("comparison unavailable"));
        using var fixture = new Fixture(static ctx => ctx.PlaceMarketOrder("AAPL", 10), agreement,
            TradeAt(0, 100m, 1), TradeAt(1, 100m, 2), TradeAt(2, 100m, 3) with { Source = null });

        await fixture.RunAsync();

        fixture.Submitted.Should().HaveCount(3);
        var first = fixture.Submitted[0].StrategyDecision!;
        first.Data!.Agreement.Should().Be(disputed);
        JsonSerializer.Deserialize<ExecutionSdk.StrategyDecision>(JsonSerializer.Serialize(first)).Should().Be(first);
        fixture.Submitted[1].StrategyDecision!.Data!.Agreement.Should().BeNull();
        fixture.Submitted[2].StrategyDecision!.Data!.Agreement!.Status
            .Should().Be(ExecutionSdk.StrategyDecisionAgreementStatuses.NotCompared, "an unnamed provider cannot be compared");
    }

    [Fact]
    public void ObservationHash_IgnoresConditionsStorageAdds_ButNotTheProvidersOwn()
    {
        var seen = new Trade(EventTime, "AAPL", 100.25m, 5, AggressorSide.Buy, 41) { RawConditions = ["@"] };
        var hash = LiveStrategyExecutionContext.HashObservation(seen);

        LiveStrategyExecutionContext.HashObservation(seen with { CanonicalConditions = [CanonicalTradeCondition.Regular] })
            .Should().Be(hash);
        LiveStrategyExecutionContext.HashObservation(seen with { RawConditions = ["T"] }).Should().NotBe(hash);
    }

    [Fact]
    public async Task SizingExplanation_RecordedByTheStrategy_RidesOnItsOrderOnly()
    {
        var sizing = new ExecutionSdk.OrderSizingExplanation(ExecutionSdk.OrderSizingRules.FixedNotional, 9.97m,
            ExecutionSdk.OrderSizingRounding.Floor, 9m)
        {
            SizingValue = 1_000m,
            Price = 100.25m,
            PriceSource = "synthetic",
            CapsApplied = [new("max-shares", "synthetic-cap", 12m, 9m) { Limit = 9m }]
        };
        using var fixture = new Fixture(ctx =>
        {
            var sized = ctx.PlaceMarketOrder("AAPL", 9);
            ((IOrderSizingExplanationSink)ctx).RecordSizingExplanation(sized, sizing);
            ctx.PlaceMarketOrder("MSFT", -10);
        }, TradeAt(0, 100.25m, sequence: 1));

        await fixture.RunAsync();

        fixture.Submitted.Should().HaveCount(2);
        fixture.Submitted.Single(order => order.Symbol == "AAPL").SizingExplanation.Should().BeSameAs(sizing);
        fixture.Submitted.Single(order => order.Symbol == "MSFT").SizingExplanation.Should().BeNull("its strategy did not say how it sized it");
    }

    [Fact]
    public async Task BuyAndHold_RecordsItsFixedShareSizing_WithoutChangingTheQuantity()
    {
        var strategy = new Meridian.Strategies.Live.Strategies.BuyAndHoldLiveStrategy(quantityPerSymbol: 7);
        var trade = new Trade(EventTime, "AAPL", 100.25m, 1, AggressorSide.Buy, 1);
        using var fixture = new Fixture(ctx =>
        {
            strategy.OnTrade(trade, ctx);
            strategy.OnTrade(trade, ctx);
        }, TradeAt(0, 100.25m, sequence: 1));

        await fixture.RunAsync();

        var order = fixture.Submitted.Should().ContainSingle("buy-and-hold enters each symbol once").Subject;
        order.Quantity.Should().Be(7m, "the explanation does not change the fixed share count");
        order.Side.Should().Be(ExecutionSdk.OrderSide.Buy);
        var sizing = order.SizingExplanation!;
        sizing.Rule.Should().Be(ExecutionSdk.OrderSizingRules.FixedShares);
        sizing.SizingValue.Should().Be(7m);
        sizing.RawQuantity.Should().Be(7m);
        sizing.Rounding.Should().Be(ExecutionSdk.OrderSizingRounding.None);
        sizing.Quantity.Should().Be(7m);
        sizing.Price.Should().Be(100.25m);
        sizing.PriceSource.Should().Be("trade");
        sizing.CapsApplied.Should().BeEmpty();
    }

    [Fact]
    public void SizingExplanation_ForAnOrderNoLongerQueued_IsNotRetained()
    {
        var gateway = Substitute.For<IOrderGateway>();
        var context = new LiveStrategyExecutionContext(gateway, new LiveMarketDataCache(),
            new PaperTradingPortfolio(100_000m), new HashSet<string> { "AAPL" });
        var sizing = new ExecutionSdk.OrderSizingExplanation(ExecutionSdk.OrderSizingRules.FixedShares, 5m,
            ExecutionSdk.OrderSizingRounding.None, 5m);
        var cancelled = context.PlaceMarketOrder("AAPL", 5);
        context.CancelOrder(cancelled);

        ((IOrderSizingExplanationSink)context).RecordSizingExplanation(cancelled, sizing);
        ((IOrderSizingExplanationSink)context).RecordSizingExplanation(Guid.NewGuid(), sizing);

        context.TakeSizingExplanation(cancelled).Should().BeNull();
    }

    [Fact]
    public void ObservationHash_SurvivesStorage_AndChangesWhenThePriceIsRevised()
    {
        MarketEventPayload seen = new Trade(EventTime, "AAPL", 100.25m, 5, AggressorSide.Buy, 41);
        var hash = LiveStrategyExecutionContext.HashObservation(seen);

        var stored = JsonSerializer.Deserialize<MarketEventPayload>(JsonSerializer.Serialize(seen))!;
        LiveStrategyExecutionContext.HashObservation(stored).Should().Be(hash);
        LiveStrategyExecutionContext.HashObservation(new Trade(EventTime, "AAPL", 100.20m, 5, AggressorSide.Buy, 41))
            .Should().NotBe(hash);
    }

    private static LiveMarketEvent TradeAt(int seconds, decimal price, long sequence) =>
        new(EventTime.AddSeconds(seconds), "AAPL",
            new Trade(EventTime.AddSeconds(seconds), "AAPL", price, 1, AggressorSide.Buy, sequence))
        { Source = "synthetic", Sequence = sequence };

    private sealed class Fixture : IDisposable
    {
        private readonly string _dataRoot = Path.Combine(Path.GetTempPath(), $"session-decision-id-{Guid.NewGuid():N}");
        private readonly LiveStrategyRunSession _session;
        private readonly DecidingStrategy _strategy;

        public List<ExecutionSdk.OrderRequest> Submitted { get; } = [];
        public string RunId { get; }
        public decimal? FillPrice { get; init; }
        public Action<IBacktestContext>? OnFill { init => _strategy.OnFill = value; }
        public Action<IBacktestContext>? OnInitialize { init => _strategy.OnInitialize = value; }

        public Fixture(Action<IBacktestContext> onTrade, params LiveMarketEvent[] events)
            : this(onTrade, StrategyRunEntry.Start("deciding-strategy", "Deciding strategy", RunType.Paper), events) { }

        public Fixture(Action<IBacktestContext> onTrade, IStrategyDecisionAgreementSource agreement, params LiveMarketEvent[] events)
            : this(onTrade, StrategyRunEntry.Start("deciding-strategy", "Deciding strategy", RunType.Paper), agreement, events) { }

        public Fixture(Action<IBacktestContext> onTrade, StrategyRunEntry run, params LiveMarketEvent[] events)
            : this(onTrade, run, null, events) { }

        private Fixture(Action<IBacktestContext> onTrade, StrategyRunEntry run, IStrategyDecisionAgreementSource? agreement, LiveMarketEvent[] events)
        {
            RunId = run.RunId;
            _strategy = new DecidingStrategy(onTrade);
            var gateway = Substitute.For<IOrderGateway>();
            gateway.BrokerName.Returns("Paper");
            var context = new LiveStrategyExecutionContext(gateway, new LiveMarketDataCache(),
                new PaperTradingPortfolio(100_000m), new HashSet<string> { "AAPL", "MSFT" })
            {
                DecisionAgreement = agreement
            };
            var orders = Substitute.For<ExecutionSdk.IOrderManager>();
            orders.PlaceOrderAsync(Arg.Any<ExecutionSdk.OrderRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
            {
                var request = call.ArgAt<ExecutionSdk.OrderRequest>(0);
                Submitted.Add(request);
                // Only the AAPL order fills, so a fill callback cannot trigger itself.
                var fill = request.Symbol == "AAPL" ? FillPrice : null;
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
                        Status = fill is null ? ExecutionSdk.OrderStatus.Accepted : ExecutionSdk.OrderStatus.Filled,
                        FilledQuantity = fill is null ? 0m : request.Quantity,
                        AverageFillPrice = fill,
                        LastUpdatedAt = DateTimeOffset.UtcNow
                    }
                };
            });
            _session = new LiveStrategyRunSession(run, _strategy, context, new Feed(events), orders,
                new StrategyRunStore(new FileOperationalCaseHistoryStore(_dataRoot)), auditTrail: null,
                NullLogger.Instance, useSynchronousFillFallback: true, fillReportQueueCapacity: 2);
        }

        public async Task RunAsync() => (await _session.ExecuteAsync(CancellationToken.None))!
            .State.Should().Be(OperationTerminalState.Succeeded);

        public void Dispose()
        {
            if (Directory.Exists(_dataRoot))
                Directory.Delete(_dataRoot, recursive: true);
        }
    }

    private sealed class DecidingStrategy(Action<IBacktestContext> onTrade) : BacktestStrategyBase, ILiveStrategy
    {
        public Action<IBacktestContext>? OnInitialize { get; set; }
        public Action<IBacktestContext>? OnFill { get; set; }
        public override string Name => "Deciding strategy";
        public string StrategyId => "deciding-strategy";
        public StrategyStatus Status { get; private set; } = StrategyStatus.Registered;

        public override void Initialize(IBacktestContext ctx) => OnInitialize?.Invoke(ctx);
        public override void OnTrade(Trade trade, IBacktestContext ctx) => onTrade(ctx);
        public override void OnQuote(BboQuotePayload quote, IBacktestContext ctx) => onTrade(ctx);
        public override void OnOrderFill(FillEvent fill, IBacktestContext ctx) => OnFill?.Invoke(ctx);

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

    private sealed class Feed(LiveMarketEvent[] events) : ILiveMarketEventFeed
    {
        public async IAsyncEnumerable<LiveMarketEvent> SubscribeAsync(IReadOnlyCollection<string> symbols,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var evt in events)
                yield return evt;
            await Task.CompletedTask;
        }
    }
}
