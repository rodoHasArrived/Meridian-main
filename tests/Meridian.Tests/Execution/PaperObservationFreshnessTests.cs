using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Execution.Adapters;
using Meridian.Execution.PaperMatching;
using Meridian.Execution.Sdk;
using Meridian.FSharp.Trading;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using ExecutionGateway = Meridian.Execution.PaperTradingGateway;
using OrderSide = Meridian.Execution.Sdk.OrderSide;

namespace Meridian.Tests.Execution;

/// <summary>
/// The opt-in observation freshness window: a stalled tick feed must not price, trigger, or fill
/// a paper order, and the default must keep matching the cache as it is.
/// </summary>
public sealed class PaperObservationFreshnessTests
{
    private static readonly DateTimeOffset Now = new(2026, 3, 2, 15, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(5);

    private static Trade TradeAt(DateTimeOffset at, decimal price, string symbol = "SPY") =>
        new(at, symbol, price, Size: 100, Aggressor: AggressorSide.Buy, SequenceNumber: 1);

    private static BboQuotePayload QuoteAt(DateTimeOffset at, decimal bid, decimal ask, string symbol = "SPY") =>
        new(at, symbol, bid, 100, ask, 100, (bid + ask) / 2m, ask - bid, 1);

    private static PaperObservationFreshnessPolicy Policy(TimeSpan? maxAge = null) =>
        new(maxAge ?? Window, () => Now);

    [Fact]
    public async Task InvalidSide_CannotTurnARealQuoteIntoAScaffoldFill()
    {
        var cache = new LiveMarketDataCache();
        cache.RecordQuote("SPY", QuoteAt(Now, 99m, 100m));
        await using var gateway = new ExecutionGateway(NullLogger<ExecutionGateway>.Instance,
            securityMaster: null, options: new PaperTradingGatewayOptions { AllowScaffoldMarketFills = true },
            liveFeed: cache);
        var order = new OrderRequest { Symbol = "SPY", Quantity = 1m, Type = OrderType.Market, Side = (OrderSide)99 };

        var validation = await gateway.ValidateOrderAsync(order, CancellationToken.None);
        validation.IsValid.Should().BeFalse();
        validation.Reason.Should().Contain("side");
        Func<Task> submit = () => gateway.SubmitOrderAsync(order);
        await submit.Should().ThrowAsync<InvalidOperationException>().WithMessage(validation.Reason!);
    }

    [Fact]
    public void StaleFlag_BlocksEveryPriceEvenWhenValuesAreSupplied()
    {
        var stale = PaperMarketObservation.Stale with { AskPrice = 101m, BidPrice = 99m, LastTradePrice = 100m };

        stale.HasAnyObservation.Should().BeFalse();
        stale.DescribeQuote().Should().Be(QuoteShape.Missing);
        stale.EnvelopeLow.Should().BeNull();
        stale.EnvelopeHigh.Should().BeNull();
        stale.MidPrice.Should().BeNull();
        stale.ResolveAggressiveReferencePrice(OrderSide.Buy).Should().BeNull();
        stale.ResolveStopTriggerPrice(OrderSide.Sell).Should().BeNull();
        stale.ExplainTouch(OrderSide.Buy).Reason.Should().Be(SelectionReason.StalledFeed);
        PaperOrderMatchingPolicy.Evaluate(OrderSide.Buy, OrderType.Market, null, null, false, stale)
            .FillPrice.Should().BeNull();
    }

    [Fact]
    public void Selection_ExplainsFallbackFromTheCapturedSnapshotOnly()
    {
        var cache = new LiveMarketDataCache();
        cache.RecordQuote("SPY", QuoteAt(Now.AddSeconds(-6), 98m, 99m));
        cache.RecordTrade("SPY", TradeAt(Now.AddSeconds(-5), 100m));
        var clockReads = 0;
        var policy = new PaperObservationFreshnessPolicy(Window, () => { clockReads++; return Now; });

        var observation = policy.Capture(cache, "SPY", out var window);
        cache.RecordQuote("SPY", QuoteAt(Now, 130m, 131m));

        window.Quote.Should().Be(TickStatus.Expired);
        window.Trade.Should().Be(TickStatus.Current);
        clockReads.Should().Be(1);
        observation.MarketDataEvidence.Should().ContainSingle().Which.ObservedAt.Should().Be(Now.AddSeconds(-5));
        var touch = observation.ExplainTouch(OrderSide.Buy);
        touch.Reason.Should().Be(SelectionReason.MissingTouch);
        touch.Origin.Should().Be(PriceOrigin.LastTrade);
        touch.Price.Should().Be(100m);
        observation.ExplainTrigger(OrderSide.Buy).Reason.Should().Be(SelectionReason.Preferred);
        PaperOrderMatchingPolicy.Evaluate(OrderSide.Buy, OrderType.Market, null, null, false, observation)
            .FillPrice.Should().Be(touch.Price);
    }

    [Fact]
    public void Selection_DistinguishesMissingFutureAndExpiredWithoutLeakingBarEvidence()
    {
        var cache = new LiveMarketDataCache();
        var none = Policy().Capture(cache, "SPY", out var empty);
        empty.Quote.Should().Be(TickStatus.Missing);
        none.ExplainTouch(OrderSide.Buy).Reason.Should().Be(SelectionReason.NoObservation);

        cache.RecordQuote("SPY", QuoteAt(Now.AddTicks(-Window.Ticks - 1), 99m, 100m));
        cache.RecordTrade("SPY", TradeAt(Now.AddTicks(Window.Ticks + 1), 100m));
        cache.RecordBar("SPY", new HistoricalBar("SPY", new DateOnly(2026, 2, 27), 95m, 97m, 94m, 96m, 1_000));
        var stale = Policy().Capture(cache, "SPY", out var window);

        window.Trade.Should().Be(TickStatus.Future);
        window.Quote.Should().Be(TickStatus.Expired);
        window.Stalled.Should().BeTrue();
        stale.MarketDataEvidence.Should().BeNullOrEmpty();
        stale.ExplainTouch(OrderSide.Sell).Reason.Should().Be(SelectionReason.StalledFeed);
        stale.ExplainTrigger(OrderSide.Buy).Price.Should().BeNull();
    }

    [Fact]
    public void Disabled_ExplainsCrossedQuoteAndTradeWithoutConsultingClock()
    {
        var cache = new LiveMarketDataCache();
        cache.RecordQuote("SPY", QuoteAt(Now, 102m, 101m));
        cache.RecordTrade("SPY", TradeAt(Now.AddHours(-1), 95m));
        var policy = new PaperObservationFreshnessPolicy(null, () => throw new InvalidOperationException());

        var observation = policy.Capture(cache, "SPY", out var window);

        window.Quote.Should().Be(TickStatus.Unfiltered);
        observation.DescribeQuote().Should().Be(QuoteShape.Crossed);
        observation.ExplainTouch(OrderSide.Sell).Origin.Should().Be(PriceOrigin.Bid);
        observation.ExplainTouch(OrderSide.Buy).Price.Should().Be(101m);
        observation.ExplainTrigger(OrderSide.Sell).Origin.Should().Be(PriceOrigin.LastTrade);
    }

    [Fact]
    public void Disabled_CapturesTheCacheAsItIs_HoweverOld()
    {
        var cache = new LiveMarketDataCache();
        cache.RecordTrade("SPY", TradeAt(Now.AddHours(-6), 130m));

        var observation = new PaperObservationFreshnessPolicy(null, () => Now).Capture(cache, "SPY");

        observation.IsStale.Should().BeFalse();
        observation.LastTradePrice.Should().Be(130m);
        PaperObservationFreshnessPolicy.From(new PaperTradingGatewayOptions()).MaxAge.Should().BeNull(
            "the freshness window is opt-in; the default preserves paper-match/1 behaviour");
    }

    [Fact]
    public void StalePrintBesideFreshQuote_DropsOnlyThePrint()
    {
        var cache = new LiveMarketDataCache();
        cache.RecordTrade("SPY", TradeAt(Now.AddMinutes(-6), 130m));
        cache.RecordQuote("SPY", QuoteAt(Now.AddSeconds(-1), 99m, 100m));

        var observation = Policy().Capture(cache, "SPY");

        observation.IsStale.Should().BeFalse();
        observation.LastTradePrice.Should().BeNull();
        observation.ResolveStopTriggerPrice(OrderSide.Buy).Should().Be(100m,
            "a buy stop must not fire off a print the market left six minutes ago");
    }

    [Fact]
    public void AllTickDataStale_WithholdsEverything_IncludingACachedBar()
    {
        var cache = new LiveMarketDataCache();
        cache.RecordQuote("SPY", QuoteAt(Now.AddSeconds(-30), 99m, 100m));
        cache.RecordBar("SPY", new HistoricalBar("SPY", new DateOnly(2026, 2, 27), 95m, 97m, 94m, 96m, 1_000));

        var observation = Policy().Capture(cache, "SPY");

        observation.IsStale.Should().BeTrue();
        observation.HasAnyObservation.Should().BeFalse(
            "a stalled tick feed must not fall through to an older bar close");
    }

    [Fact]
    public void BarOnlySymbol_IsUntouched()
    {
        var cache = new LiveMarketDataCache();
        cache.RecordBar("SPY", new HistoricalBar("SPY", new DateOnly(2026, 2, 27), 95m, 97m, 94m, 96m, 1_000));

        var observation = Policy().Capture(cache, "SPY");

        observation.IsStale.Should().BeFalse();
        observation.BarClose.Should().Be(96m);
    }

    [Fact]
    public void FutureDatedTick_BeyondTheWindow_IsNotCurrent()
    {
        var cache = new LiveMarketDataCache();
        cache.RecordTrade("SPY", TradeAt(Now.AddMinutes(10), 130m));

        Policy().Capture(cache, "SPY").IsStale.Should().BeTrue();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void NonPositiveWindow_IsRejectedAtComposition(int seconds)
    {
        var act = () => PaperObservationFreshnessPolicy.From(
            new PaperTradingGatewayOptions { MaxObservationAgeSeconds = seconds });

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecutionGateway_MarketOrder_StaleFeed_Rejects_EvenWithScaffoldEnabled(bool allowScaffold)
    {
        var cache = new LiveMarketDataCache();
        cache.RecordTrade("SPY", TradeAt(DateTimeOffset.UtcNow.AddMinutes(-10), 100m));
        var gateway = new ExecutionGateway(
            NullLogger<ExecutionGateway>.Instance,
            securityMaster: null,
            options: new PaperTradingGatewayOptions
            {
                MaxObservationAgeSeconds = 60,
                AllowScaffoldMarketFills = allowScaffold,
                ScaffoldMarketFillPrice = 42m
            },
            liveFeed: cache);

        var report = await gateway.SubmitOrderAsync(new OrderRequest
        {
            Symbol = "SPY",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 3m
        });

        report.OrderStatus.Should().Be(OrderStatus.Rejected);
        report.FilledQuantity.Should().Be(0);
        report.RejectReason.Should().Contain("SPY").And.Contain("MaxObservationAgeSeconds");
    }

    [Fact]
    public async Task ExecutionGateway_MarketOrder_FreshFeed_StillFillsUnderTheWindow()
    {
        var cache = new LiveMarketDataCache();
        cache.RecordTrade("SPY", TradeAt(DateTimeOffset.UtcNow, 100m));
        var gateway = new ExecutionGateway(
            NullLogger<ExecutionGateway>.Instance,
            securityMaster: null,
            options: new PaperTradingGatewayOptions { MaxObservationAgeSeconds = 60 },
            liveFeed: cache);

        var report = await gateway.SubmitOrderAsync(new OrderRequest
        {
            Symbol = "SPY",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Quantity = 3m
        });

        report.OrderStatus.Should().Be(OrderStatus.Filled);
        report.FillPrice.Should().Be(100m);
    }

    [Fact]
    public async Task ExecutionGateway_MarketableLimit_StaleFeed_RestsInsteadOfFilling()
    {
        var cache = new LiveMarketDataCache();
        cache.RecordTrade("SPY", TradeAt(DateTimeOffset.UtcNow.AddMinutes(-10), 100m));
        var gateway = new ExecutionGateway(
            NullLogger<ExecutionGateway>.Instance,
            securityMaster: null,
            options: new PaperTradingGatewayOptions { MaxObservationAgeSeconds = 60 },
            liveFeed: cache);

        var report = await gateway.SubmitOrderAsync(new OrderRequest
        {
            Symbol = "SPY",
            Side = OrderSide.Buy,
            Type = OrderType.Limit,
            Quantity = 3m,
            LimitPrice = 105m
        });

        report.OrderStatus.Should().Be(OrderStatus.Accepted,
            "a limit that only looks marketable against a stale print must wait for current data");
    }

}
