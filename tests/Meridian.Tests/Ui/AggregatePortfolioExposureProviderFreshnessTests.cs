using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Execution.Adapters;
using Meridian.Execution.PaperMatching;
using Meridian.Domain.Collectors;
using Meridian.Domain.Models;
using Meridian.Execution.PreTradeRisk;
using Meridian.Tests.TestHelpers;
using Meridian.Risk;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Services;
using NSubstitute;
using Xunit;
using OrderSide = Meridian.Execution.Sdk.OrderSide;

namespace Meridian.Tests.Ui;

/// <summary>
/// The pre-trade guard predicts the paper matcher, so under an observation freshness window it
/// must drop exactly the observations the matcher drops.
/// </summary>
public sealed class AggregatePortfolioExposureProviderFreshnessTests
{
    private static readonly DateTimeOffset Now = new(2026, 3, 2, 15, 0, 0, TimeSpan.Zero);

    private static TradeDataCollector TradesAt(DateTimeOffset at)
    {
        var publisher = new TestMarketEventPublisher();
        var trades = new TradeDataCollector(publisher,
            new QuoteCollector(publisher));
        trades.OnTrade(new MarketTradeUpdate(
            Timestamp: at, Symbol: "AAPL", Price: 130m, Size: 100,
            Aggressor: AggressorSide.Buy, SequenceNumber: 1, Source: "TEST"));
        return trades;
    }

    [Fact]
    public void StalledPaperFeed_CannotResurrectTheSameTradeThroughTheLongerRiskWindow()
    {
        var cache = new LiveMarketDataCache();
        var at = Now.AddSeconds(-6);
        cache.RecordTrade("AAPL", new Trade(at, "AAPL", 130m, 100, AggressorSide.Buy, 1));
        var trades = TradesAt(at);
        var provider = new AggregatePortfolioExposureProvider(
            Substitute.For<IAggregatePortfolioService>().AsExposurePositionSource(), trades: trades, clock: () => Now,
            liveFeedAccessor: () => cache, paperMatchingIsAuthoritative: () => true,
            paperObservationFreshness: new PaperObservationFreshnessPolicy(TimeSpan.FromSeconds(5), () => Now));

        provider.TryGetExecutablePrice("AAPL", OrderSide.Buy).Should().Be(130m,
            "the risk mark has its own five-minute window");
        provider.TryGetTouchPrice("AAPL", OrderSide.Buy).Should().BeNull();
        provider.TryGetTriggerReferencePrice("AAPL", OrderSide.Buy).Should().BeNull();
    }

    [Fact]
    public void UnknownSide_CannotUseTheTradeFallback()
    {
        var trades = TradesAt(Now);
        var provider = new AggregatePortfolioExposureProvider(
            Substitute.For<IAggregatePortfolioService>().AsExposurePositionSource(), trades: trades, clock: () => Now);

        provider.TryGetLastTradePrice("AAPL").Should().Be(130m);
        provider.TryGetExecutablePrice("AAPL", (OrderSide)99).Should().BeNull();
        provider.TryGetTouchPrice("AAPL", (OrderSide)99).Should().BeNull();
        provider.TryGetTriggerReferencePrice("AAPL", (OrderSide)99).Should().BeNull();
    }

    [Fact]
    public void TriggerReference_SharesTheWindow_SoItDropsThePrintTheMatcherDrops()
    {
        var aggregate = Substitute.For<IAggregatePortfolioService>();
        aggregate.GetAggregatedPositions(null).Returns([]);

        var cache = new LiveMarketDataCache();
        cache.RecordTrade("AAPL", new Trade(
            Now.AddMinutes(-6), "AAPL", 130m, Size: 100, Aggressor: AggressorSide.Buy, SequenceNumber: 1));
        cache.RecordQuote("AAPL", new BboQuotePayload(
            Now.AddSeconds(-1), "AAPL", 90m, 100, 100m, 100, 95m, 10m, 1));

        IPortfolioExposureProvider Guard(PaperObservationFreshnessPolicy? freshness) =>
            new AggregatePortfolioExposureProvider(
                aggregate.AsExposurePositionSource(),
                clock: () => Now,
                liveFeedAccessor: () => cache,
                paperMatchingIsAuthoritative: () => true,
                paperObservationFreshness: freshness);

        Guard(null).TryGetTriggerReferencePrice("AAPL", OrderSide.Buy)
            .Should().Be(130m, "with no window the matcher still fires from the old print");
        Guard(new PaperObservationFreshnessPolicy(TimeSpan.FromSeconds(5), () => Now))
            .TryGetTriggerReferencePrice("AAPL", OrderSide.Buy)
            .Should().Be(100m, "under the window the matcher resolves the trigger from the fresh ask");
    }
}
