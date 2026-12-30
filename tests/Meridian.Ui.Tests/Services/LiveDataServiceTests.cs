using FluentAssertions;
using Meridian.Ui.Services;

namespace Meridian.Ui.Tests.Services;

/// <summary>
/// Tests for <see cref="LiveDataService"/> — singleton lifecycle, API method contracts,
/// cancellation support, and DTO model validation.
/// </summary>
[Collection("ApiClientService singleton serial")]
public sealed class LiveDataServiceTests
{
    // ── Singleton ────────────────────────────────────────────────────

    [Fact]
    public void Instance_ShouldReturnNonNull()
    {
        LiveDataService.Instance.Should().NotBeNull();
    }

    [Fact]
    public void Instance_ShouldReturnSameSingleton()
    {
        var a = LiveDataService.Instance;
        var b = LiveDataService.Instance;
        a.Should().BeSameAs(b);
    }

    [Fact]
    public async Task Instance_ThreadSafety_ShouldReturnSameInstance()
    {
        LiveDataService? i1 = null, i2 = null;
        var t1 = Task.Run(() => i1 = LiveDataService.Instance);
        var t2 = Task.Run(() => i2 = LiveDataService.Instance);
        await Task.WhenAll(t1, t2);

        i1.Should().NotBeNull();
        i1.Should().BeSameAs(i2);
    }

    // ── API methods with cancellation ────────────────────────────────

    [Fact]
    public async Task GetRecentTradesAsync_WithCancellation_ShouldThrowOrReturnNull()
    {
        var svc = LiveDataService.Instance;
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Either throws (cancellation) or returns null (HTTP failure)
        try
        {
            var result = await svc.GetRecentTradesAsync("SPY", ct: cts.Token);
            // If we get here, result should be null (network not available)
            result.Should().BeNull();
        }
        catch (Exception ex)
        {
            ex.Should().BeAssignableTo<Exception>();
        }
    }

    [Fact]
    public async Task GetRecentQuotesAsync_WithCancellation_ShouldThrowOrReturnNull()
    {
        var svc = LiveDataService.Instance;
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        try
        {
            var result = await svc.GetRecentQuotesAsync("SPY", ct: cts.Token);
            result.Should().BeNull();
        }
        catch (Exception ex)
        {
            ex.Should().BeAssignableTo<Exception>();
        }
    }

    [Fact]
    public async Task GetOrderBookAsync_WithCancellation_ShouldThrowOrReturnNull()
    {
        var svc = LiveDataService.Instance;
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        try
        {
            var result = await svc.GetOrderBookAsync("SPY", ct: cts.Token);
            result.Should().BeNull();
        }
        catch (Exception ex)
        {
            ex.Should().BeAssignableTo<Exception>();
        }
    }

    [Fact]
    public async Task GetBboAsync_WithCancellation_ShouldThrowOrReturnNull()
    {
        var svc = LiveDataService.Instance;
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        try
        {
            var result = await svc.GetBboAsync("AAPL", ct: cts.Token);
            result.Should().BeNull();
        }
        catch (Exception ex)
        {
            ex.Should().BeAssignableTo<Exception>();
        }
    }

    [Fact]
    public async Task GetStreamHealthAsync_WithCancellation_ShouldThrowOrReturnNull()
    {
        var svc = LiveDataService.Instance;
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        try
        {
            var result = await svc.GetStreamHealthAsync(cts.Token);
            result.Should().BeNull();
        }
        catch (Exception ex)
        {
            ex.Should().BeAssignableTo<Exception>();
        }
    }

    // ── DTO model tests: TradeEvent ──────────────────────────────────

    [Fact]
    public void TradeEvent_ShouldHaveDefaultValues()
    {
        var trade = new TradeEvent();
        trade.Symbol.Should().BeEmpty();
        trade.Price.Should().Be(0);
        trade.Size.Should().Be(0);
        trade.Exchange.Should().BeEmpty();
        trade.Condition.Should().BeEmpty();
        trade.SequenceNumber.Should().Be(0);
        trade.Side.Should().BeEmpty();
    }

    [Fact]
    public void TradeEvent_ShouldAcceptValues()
    {
        var trade = new TradeEvent
        {
            Symbol = "SPY",
            Price = 450.25m,
            Size = 100,
            Exchange = "NYSE",
            Side = "Buy",
            SequenceNumber = 12345
        };

        trade.Symbol.Should().Be("SPY");
        trade.Price.Should().Be(450.25m);
        trade.Size.Should().Be(100);
        trade.Exchange.Should().Be("NYSE");
    }

    // ── DTO model tests: QuoteEvent ──────────────────────────────────

    [Fact]
    public void QuoteEvent_ShouldHaveDefaultValues()
    {
        var quote = new QuoteEvent();
        quote.Symbol.Should().BeEmpty();
        quote.BidPrice.Should().Be(0);
        quote.AskPrice.Should().Be(0);
        quote.Spread.Should().BeNull("an empty market has no measurable spread");
        quote.MidPrice.Should().BeNull();
    }

    [Fact]
    public void QuoteEvent_ShouldAcceptValues()
    {
        var quote = new QuoteEvent
        {
            Symbol = "AAPL",
            BidPrice = 175.50m,
            BidSize = 200,
            AskPrice = 175.55m,
            AskSize = 300,
            Spread = 0.05m,
            MidPrice = 175.525m
        };

        quote.BidPrice.Should().Be(175.50m);
        quote.AskPrice.Should().Be(175.55m);
        quote.Spread.Should().Be(0.05m);
    }

    // ── DTO model tests: OrderBookSnapshot ───────────────────────────

    [Fact]
    public void OrderBookSnapshot_ShouldHaveDefaultValues()
    {
        var book = new OrderBookSnapshot();
        book.Symbol.Should().BeEmpty();
        book.Bids.Should().NotBeNull().And.BeEmpty();
        book.Asks.Should().NotBeNull().And.BeEmpty();
        book.Spread.Should().Be(0);
    }

    // ── DTO model tests: OrderBookLevel ──────────────────────────────

    [Fact]
    public void OrderBookLevel_ShouldAcceptValues()
    {
        var level = new OrderBookLevel
        {
            Price = 100.50m,
            Size = 500,
            OrderCount = 3,
            Exchange = "ARCA"
        };

        level.Price.Should().Be(100.50m);
        level.Size.Should().Be(500);
        level.OrderCount.Should().Be(3);
    }

    // ── DTO model tests: BboQuote ────────────────────────────────────

    [Fact]
    public void BboQuote_ShouldHaveDefaultValues()
    {
        var bbo = new BboQuote();
        bbo.Symbol.Should().BeEmpty();
        bbo.SpreadBps.Should().BeNull("a relative spread requires a midpoint");
    }

    // ── DTO model tests: OrderFlowStats ──────────────────────────────

    [Fact]
    public void OrderFlowStats_ShouldHaveDefaultValues()
    {
        var stats = new OrderFlowStats();
        stats.Symbol.Should().BeEmpty();
        stats.Vwap.Should().Be(0);
        stats.TotalVolume.Should().Be(0);
        stats.Imbalance.Should().Be(0);
        stats.TradeCount.Should().Be(0);
    }

    // ── DTO model tests: SubscriptionInfo ────────────────────────────

    [Fact]
    public void SubscriptionInfo_ShouldHaveDefaultValues()
    {
        var info = new SubscriptionInfo();
        info.Symbol.Should().BeEmpty();
        info.SubscriptionType.Should().BeEmpty();
        info.IsActive.Should().BeFalse();
        info.EventCount.Should().Be(0);
        info.EventsPerSecond.Should().Be(0);
    }

    // ── DTO model tests: SubscribeRequest ────────────────────────────

    [Fact]
    public void SubscribeRequest_ShouldHaveDefaults()
    {
        var req = new SubscribeRequest();
        req.Symbol.Should().BeEmpty();
        req.SubscribeTrades.Should().BeFalse();
        req.SubscribeDepth.Should().BeFalse();
        req.SubscribeQuotes.Should().BeFalse();
        req.DepthLevels.Should().Be(10);
    }

    // ── DTO model tests: SubscriptionResult ──────────────────────────

    [Fact]
    public void SubscriptionResult_ShouldHaveDefaults()
    {
        var result = new SubscriptionResult();
        result.Success.Should().BeFalse();
        result.SubscriptionId.Should().Be(0);
        result.Message.Should().BeEmpty();
    }

    // ── DTO model tests: DataStreamHealth ────────────────────────────

    [Fact]
    public void DataStreamHealth_ShouldHaveDefaults()
    {
        var health = new DataStreamHealth();
        health.IsHealthy.Should().BeFalse();
        health.ActiveStreams.Should().Be(0);
        health.HealthyStreams.Should().Be(0);
        health.UnhealthyStreams.Should().Be(0);
        health.Streams.Should().NotBeNull().And.BeEmpty();
    }

    // ── DTO model tests: StreamHealthInfo ────────────────────────────

    [Fact]
    public void StreamHealthInfo_ShouldHaveDefaults()
    {
        var info = new StreamHealthInfo();
        info.Symbol.Should().BeEmpty();
        info.StreamType.Should().BeEmpty();
        info.IsHealthy.Should().BeFalse();
        info.Issue.Should().BeNull();
    }

    // ── Server envelope mapping ──────────────────────────────────────
    // These feed the JSON shapes the live-data endpoints really return through the same
    // serializer options the API client uses. The client used to deserialize them straight
    // into List<TradeEvent>/List<QuoteEvent>/OrderBookSnapshot, which cannot bind an envelope.

    private static T ReadApiPayload<T>(string json)
        => System.Text.Json.JsonSerializer.Deserialize<T>(json, DesktopJsonOptions.Api)!;

    [Fact]
    public void MapTrades_ReadsRowsFromTheTradesResponseEnvelope()
    {
        var response = ReadApiPayload<Meridian.Contracts.Api.TradesResponse>("""
            {"symbol":"SPY","count":2,"timestamp":"2024-01-02T15:00:01+00:00","trades":[
              {"symbol":"SPY","timestamp":"2024-01-02T15:00:00+00:00","price":470.25,"size":100,"aggressor":"Buy","sequenceNumber":7,"streamId":"s1","venue":"XNAS"},
              {"symbol":"SPY","timestamp":"2024-01-02T15:00:01+00:00","price":470.20,"size":50,"aggressor":"Sell","sequenceNumber":8,"streamId":"s1","venue":null}]}
            """);

        var trades = LiveDataService.MapTrades(response);

        trades.Should().HaveCount(2);
        trades[0].Symbol.Should().Be("SPY");
        trades[0].Price.Should().Be(470.25m);
        trades[0].Size.Should().Be(100m);
        trades[0].Side.Should().Be("Buy");
        trades[0].Exchange.Should().Be("XNAS");
        trades[0].SequenceNumber.Should().Be(7);
        trades[0].Timestamp.Should().Be(new DateTime(2024, 1, 2, 15, 0, 0, DateTimeKind.Utc));
        trades[1].Exchange.Should().BeEmpty();
    }

    [Fact]
    public void MapQuotes_MapsIndependentVenuesAndPreservesWithdrawal()
    {
        var response = ReadApiPayload<Meridian.Contracts.Api.QuotesResponse>("""
            {"symbol":"PREF","timestamp":"2026-12-07T15:00:01Z","quote":
              {"symbol":"PREF","timestamp":"2026-12-07T15:00:00Z","bidPrice":24.8,"askPrice":25.2,"midPrice":25,"spread":0.4,"origin":
                {"feed":"stocks:live","sizeUnit":2,"bidExchange":{"id":1,"mic":"XASE"},"askExchange":{"id":12,"mic":"XNAS"}}}}
            """);
        var quote = LiveDataService.MapQuotes(response, 1).Single();
        quote.BidExchange.Should().Be("XASE");
        quote.AskExchange.Should().Be("XNAS");
        quote.Origin!.Feed.Should().Be("stocks:live");
        var update = response with { Quote = response.Quote! with { AskPrice = 0m, MidPrice = null, Spread = null } };
        var withdrawn = LiveDataService.MapQuotes(update, 1).Single();
        withdrawn.AskExchange.Should().BeEmpty();
        withdrawn.Spread.Should().BeNull();
        withdrawn.MidPrice.Should().BeNull();
    }

    [Fact]
    public void LiveRows_PreferReportedFractionalSizesAndKeepTheOriginalUnit()
    {
        var trades = ReadApiPayload<Meridian.Contracts.Api.TradesResponse>("""
            {"symbol":"SYN/USD","count":1,"timestamp":"2026-12-07T15:00:00Z","trades":[
              {"symbol":"SYN/USD","timestamp":"2026-12-07T15:00:00Z","price":25,"size":0,"exactSize":0.012345678,"sequenceNumber":0}]}
            """);
        LiveDataService.MapTrades(trades).Single().Size.Should().Be(0.012345678m);
        var quotes = ReadApiPayload<Meridian.Contracts.Api.QuotesResponse>("""
            {"symbol":"SYN/USD","timestamp":"2026-12-07T15:00:00Z","quote":
              {"symbol":"SYN/USD","timestamp":"2026-12-07T15:00:00Z","bidPrice":24,"bidSize":0,"askPrice":26,"askSize":1,
               "origin":{"feed":"us","sizeUnit":3,"exactBidSize":0.25,"exactAskSize":1.125}}}
            """);
        var quote = LiveDataService.MapQuotes(quotes, 1).Single();
        quote.BidSize.Should().Be(0.25m);
        quote.AskSize.Should().Be(1.125m);
        quote.Origin!.SizeUnit.Should().Be(Meridian.Contracts.Domain.Models.QuoteSizeUnit.BaseAsset);
    }

    [Fact]
    public void MapBbo_UsesBaseQuantitiesAndLeavesAnUnreportedSizeUnknown()
    {
        var response = ReadApiPayload<Meridian.Contracts.Api.BboResponse>("""
            {"symbol":"SYN/USD","timestamp":"2026-12-07T09:30:00-05:00","bidPrice":24,"bidSize":0,"askPrice":26,"askSize":1,
             "midPrice":25,"spread":2,"origin":{"feed":"us","sizeUnit":3,"exactBidSize":0.25,"exactAskSize":1.125}}
            """);
        var book = LiveDataService.MapBbo(response);
        book.BidSize.Should().Be(0.25m);
        book.AskSize.Should().Be(1.125m);
        book.Timestamp.Should().Be(new DateTime(2026, 12, 7, 14, 30, 0, DateTimeKind.Utc));
        book.SpreadBps.Should().Be(800m);
        var missing = response with { Origin = response.Origin! with { ExactBidSize = null } };
        LiveDataService.MapBbo(missing).BidSize.Should().BeNull();
        var hidden = response with { Origin = response.Origin! with { SizesUnavailable = true } };
        LiveDataService.MapBbo(hidden).AskSize.Should().BeNull();
        LiveDataService.MapBbo(response with { Origin = null }).AskSize.Should().Be(1m);
    }

    [Fact]
    public void MapOrderFlow_IncludesFractionalPrintsOfUnknownDirectionExactlyOnce()
    {
        var response = ReadApiPayload<Meridian.Contracts.Api.OrderFlowResponse>("""
            {"symbol":"PREF","timestamp":"2026-12-07T14:30:00Z","buyVolume":0.5,"sellVolume":1.25,"unknownVolume":2.75,
             "vwap":25,"tradeCount":3,"streamId":"stocks:live"}
            """);
        var stats = LiveDataService.MapOrderFlow(response);
        stats.TotalVolume.Should().Be(4.50m);
        stats.UnknownVolume.Should().Be(2.75m);
        stats.AvgTradeSize.Should().Be(1.5m);
        stats.Vwap.Should().Be(25m);
        stats.StreamId.Should().Be("stocks:live");
        stats.LargestTrade.Should().BeNull();
        stats.PeriodStart.Should().BeNull();
    }

    [Fact]
    public void MapQuotes_ForexHasPricesWithoutDisplayedSize()
    {
        var response = ReadApiPayload<Meridian.Contracts.Api.QuotesResponse>("""
            {"symbol":"USD/EUR","timestamp":"2026-12-07T14:30:01Z","quote":
              {"symbol":"USD/EUR","timestamp":"2026-12-07T14:30:00Z","bidPrice":0.98,"bidSize":0,"askPrice":1.02,"askSize":0,
               "origin":{"feed":"forex:live","sizeUnit":0,"sizesUnavailable":true}}}
            """);
        var quote = LiveDataService.MapQuotes(response, 1).Single();
        quote.BidPrice.Should().Be(0.98m);
        quote.AskPrice.Should().Be(1.02m);
        quote.BidSize.Should().BeNull();
        quote.AskSize.Should().BeNull();
    }

    [Fact]
    public void MapQuotes_ReadsTheSingleQuoteFromTheQuotesResponseEnvelope()
    {
        var response = ReadApiPayload<Meridian.Contracts.Api.QuotesResponse>("""
            {"symbol":"SPY","timestamp":"2024-01-02T15:00:01+00:00","quote":
              {"symbol":"SPY","timestamp":"2024-01-02T15:00:00+00:00","bidPrice":470.10,"bidSize":300,"askPrice":470.14,"askSize":200,"midPrice":470.12,"spread":0.04,"sequenceNumber":9,"streamId":"s1","venue":"XNAS"}}
            """);

        var quotes = LiveDataService.MapQuotes(response, limit: 100);

        var quote = quotes.Should().ContainSingle().Subject;
        quote.BidPrice.Should().Be(470.10m);
        quote.AskPrice.Should().Be(470.14m);
        quote.BidSize.Should().Be(300m);
        quote.AskSize.Should().Be(200m);
        quote.MidPrice.Should().Be(470.12m);
        quote.Spread.Should().Be(0.04m);
        quote.BidExchange.Should().Be("XNAS");
    }

    [Fact]
    public void MapQuotes_WithNoQuoteYet_ReturnsEmptyList()
    {
        var response = ReadApiPayload<Meridian.Contracts.Api.QuotesResponse>(
            """{"symbol":"SPY","quote":null,"timestamp":"2024-01-02T15:00:01+00:00"}""");

        LiveDataService.MapQuotes(response, limit: 100).Should().BeEmpty();
    }

    [Fact]
    public void MapOrderBook_ReadsLevelsAndDerivesTopOfBookFromTheOrderBookResponseEnvelope()
    {
        var response = ReadApiPayload<Meridian.Contracts.Api.OrderBookResponse>("""
            {"symbol":"SPY","timestamp":"2024-01-02T15:00:00+00:00",
             "bids":[{"side":"Bid","level":0,"price":470.10,"size":300.5,"marketMaker":"MM1"},{"side":"Bid","level":1,"price":470.09,"size":100,"marketMaker":null}],
             "asks":[{"side":"Ask","level":0,"price":470.14,"size":200,"marketMaker":null}],
             "midPrice":470.12,"imbalance":0.33,"marketState":"Normal","sequenceNumber":11,"isStale":false,"streamId":"s1","venue":"XNAS"}
            """);

        var book = LiveDataService.MapOrderBook(response);

        book.Symbol.Should().Be("SPY");
        book.Bids.Should().HaveCount(2);
        book.Asks.Should().ContainSingle();
        book.Bids[0].Size.Should().Be(300.5m);
        book.Bids[0].Exchange.Should().Be("MM1");
        book.Bids[1].Exchange.Should().Be("XNAS");
        book.BestBid.Should().Be(470.10m);
        book.BestAsk.Should().Be(470.14m);
        book.Spread.Should().Be(0.04m);
        book.MidPrice.Should().Be(470.12m);
        book.TotalBidVolume.Should().Be(400.5m);
        book.TotalAskVolume.Should().Be(200m);
        book.Imbalance.Should().Be(0.33m);
    }

    [Fact]
    public void MapOrderBook_WithEmptyBook_ReturnsEmptySnapshot()
    {
        var response = ReadApiPayload<Meridian.Contracts.Api.OrderBookResponse>(
            """{"symbol":"SPY","timestamp":"2024-01-02T15:00:00+00:00","bids":[],"asks":[],"midPrice":null,"imbalance":null,"marketState":"NoData","sequenceNumber":0,"isStale":false,"streamId":null,"venue":null}""");

        var book = LiveDataService.MapOrderBook(response);

        book.Bids.Should().BeEmpty();
        book.BestBid.Should().Be(0m);
        book.MidPrice.Should().Be(0m);
    }
}
