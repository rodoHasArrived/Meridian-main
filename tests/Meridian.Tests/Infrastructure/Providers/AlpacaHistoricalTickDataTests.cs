using System.Globalization;
using System.Net;
using System.Text;
using System.Web;
using FluentAssertions;
using Meridian.Application.Pipeline;
using Meridian.Contracts.Domain.Enums;
using Meridian.Domain.Events;
using Meridian.Infrastructure.Adapters.Alpaca;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

/// <summary>
/// Historical quotes, trades and auctions as the real Market Data API returns them. The
/// single-symbol routes answer with a bare array, trade ids are numbers, and auctions exist only
/// on SIP; each of those made a one-symbol request fail before these fixtures existed.
/// </summary>
public sealed class AlpacaHistoricalTickDataTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 6, 15, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task GetHistoricalQuotesAsync_OneSymbol_UsesTheKeyedRouteAndReadsTheQuotes()
    {
        var handler = new RecordingHandler(_ =>
            """
            {"next_page_token":null,"quotes":{"SPY":[
              {"ap":740.87,"as":40,"ax":"V","bp":740.53,"bs":80,"bx":"V","c":["R"],"t":"2026-11-06T15:00:00.010137513Z","z":"B"}]}}
            """);
        using var sut = CreateSut(handler);

        var result = await sut.GetHistoricalQuotesAsync("SPY", Start, Start.AddMinutes(1));

        var quote = result.Quotes.Should().ContainSingle().Subject;
        quote.Symbol.Should().Be("SPY");
        quote.BidPrice.Should().Be(740.53m);
        quote.AskPrice.Should().Be(740.87m);
        quote.BidSize.Should().Be(80);
        result.HasMore.Should().BeFalse();
        var request = handler.Requests.Should().ContainSingle().Subject;
        request.AbsolutePath.Should().Be("/v2/stocks/quotes", "the single-symbol route returns an array the keyed model cannot read");
        request.Query.Should().Contain("symbols=SPY");
    }

    [Fact]
    public async Task GetHistoricalTradesAsync_NumericTradeId_IsKeptAsTheTradeIdentity()
    {
        var handler = new RecordingHandler(_ =>
            """
            {"next_page_token":null,"trades":{"SPY":[
              {"c":[" ","F","I"],"i":52983563378034,"p":740.77,"s":12,"t":"2026-11-06T15:00:00.024615058Z","x":"V","z":"B"},
              {"c":[" ","I"],"i":"text-id","p":740.69,"s":6,"t":"2026-11-06T15:00:00.039374223Z","x":"V","z":"B"}]}}
            """);
        using var sut = CreateSut(handler);

        var result = await sut.GetHistoricalTradesAsync("SPY", Start, Start.AddMinutes(1));

        result.Trades.Select(trade => trade.TradeId).Should().Equal("52983563378034", "text-id");
        result.Trades[0].Price.Should().Be(740.77m);
        result.Trades[0].Size.Should().Be(12);
        handler.Requests.Should().ContainSingle().Which.AbsolutePath.Should().Be("/v2/stocks/trades");
    }

    [Fact]
    public async Task GetHistoricalTradesAsync_Limit_StopsPagingAndReportsThatMoreRemains()
    {
        var handler = new RecordingHandler(_ =>
            """
            {"next_page_token":"more","trades":{"SPY":[
              {"i":1,"p":740.77,"s":12,"t":"2026-11-06T15:00:00.1Z","x":"V","z":"B"},
              {"i":2,"p":740.69,"s":6,"t":"2026-11-06T15:00:00.2Z","x":"V","z":"B"}]}}
            """);
        using var sut = CreateSut(handler);

        var result = await sut.GetHistoricalTradesAsync("SPY", Start, Start.AddMinutes(1), limit: 2);

        result.Trades.Should().HaveCount(2);
        result.HasMore.Should().BeTrue("the remaining page token says the window holds more");
        handler.Requests.Should().ContainSingle("a limit bounds the result instead of paging through the whole window")
            .Which.Query.Should().Contain("limit=2");
    }

    [Fact]
    public async Task GetHistoricalTradesAsync_LimitAcrossPages_AsksOnlyForTheRemainderOnLaterPages()
    {
        // A limit above Alpaca's page maximum: 10,000 on the first page, then only the 5,000 left.
        static string Page(int first, int count, string? next) =>
            "{\"next_page_token\":" + (next is null ? "null" : $"\"{next}\"") + ",\"trades\":{\"SPY\":["
            + string.Join(",", Enumerable.Range(first, count).Select(id =>
                $"{{\"i\":{id},\"p\":1,\"s\":1,\"t\":\"{new DateTime(2026, 11, 6, 15, 0, 0, DateTimeKind.Utc).AddTicks(id):O}\"}}"))
            + "]}}";
        var handler = new RecordingHandler(request => request.RequestUri!.Query.Contains("page_token=second", StringComparison.Ordinal)
            ? Page(10_000, 5_000, "third")
            : Page(0, 10_000, "second"));
        using var sut = CreateSut(handler);

        var result = await sut.GetHistoricalTradesAsync("SPY", Start, Start.AddMinutes(1), limit: 15_000);

        result.Trades.Should().HaveCount(15_000);
        result.Trades.Select(trade => trade.TradeId).Should().OnlyHaveUniqueItems();
        result.NextPageToken.Should().Be("third", "the token must continue exactly where the returned trades end");
        handler.Requests.Select(request => request.Query).Should().SatisfyRespectively(
            first => first.Should().Contain("limit=10000"),
            second => second.Should().Contain("limit=5000", "a full second page would fetch trades only to discard them"));
    }

    [Fact]
    public async Task GetHistoricalQuotesAsync_NoLimit_FollowsEveryPage()
    {
        var handler = new RecordingHandler(request => request.RequestUri!.Query.Contains("page_token=more", StringComparison.Ordinal)
            ? """{"next_page_token":null,"quotes":{"SPY":[{"ap":2,"as":1,"ax":"V","bp":1,"bs":1,"bx":"V","t":"2026-11-06T15:00:01Z"}]}}"""
            : """{"next_page_token":"more","quotes":{"SPY":[{"ap":2,"as":1,"ax":"V","bp":1,"bs":1,"bx":"V","t":"2026-11-06T15:00:00Z"}]}}""");
        using var sut = CreateSut(handler);

        var result = await sut.GetHistoricalQuotesAsync("SPY", Start, Start.AddMinutes(1));

        result.Quotes.Should().HaveCount(2);
        result.HasMore.Should().BeFalse();
        handler.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task GetHistoricalAuctionsAsync_SendsNoFeedAndReadsTheSessionDateAsACalendarDate()
    {
        var handler = new RecordingHandler(_ =>
            """
            {"auctions":{"SPY":[{"d":"2026-11-05",
              "o":[{"c":"O","p":765.54,"s":172727,"t":"2026-11-05T14:30:00.468654359Z","x":"P"}],
              "c":[{"c":"6","p":733,"s":2650711,"t":"2026-11-05T21:00:00.201925033Z","x":"P"}]}]},
             "next_page_token":null}
            """);
        using var sut = CreateSut(handler, feed: "iex");

        var result = await sut.GetHistoricalAuctionsAsync("SPY", new DateOnly(2026, 11, 5), new DateOnly(2026, 11, 5));

        var auction = result.Auctions.Should().ContainSingle().Subject;
        auction.SessionDate.Should().Be(new DateOnly(2026, 11, 5));
        auction.OpeningAuctions.Should().ContainSingle().Which.Price.Should().Be(765.54m);
        auction.ClosingAuctions.Should().ContainSingle().Which.Size.Should().Be(2650711);
        var request = handler.Requests.Should().ContainSingle().Subject;
        request.AbsolutePath.Should().Be("/v2/stocks/auctions");
        request.Query.Should().NotContain("feed=", "Alpaca rejects an auctions request that names any feed but SIP");
    }

    [Fact]
    public async Task GetHistoricalTradesAsync_WindowWithAnOffset_IsSentAsTheSameInstantInUtc()
    {
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath.EndsWith("/quotes", StringComparison.Ordinal)
            ? """{"next_page_token":null,"quotes":{}}"""
            : """{"next_page_token":null,"trades":{}}""");
        using var sut = CreateSut(handler);
        var tenAmNewYork = new DateTimeOffset(2026, 11, 6, 10, 0, 0, TimeSpan.FromHours(-5));

        await sut.GetHistoricalTradesAsync("SPY", tenAmNewYork, tenAmNewYork.AddMinutes(1));
        await sut.GetHistoricalQuotesAsync("SPY", tenAmNewYork, tenAmNewYork.AddMinutes(1));

        handler.Requests.Should().HaveCount(2).And.OnlyContain(request =>
            request.Query.Contains("start=2026-11-06T15:00:00Z", StringComparison.Ordinal)
            && request.Query.Contains("end=2026-11-06T15:01:00Z", StringComparison.Ordinal),
            "the local clock time must not be sent with a UTC designator");
    }

    [Theory]
    [InlineData("trades")]
    [InlineData("quotes")]
    public async Task TickWindow_InsideOneSecond_PreservesBothUtcBoundsOnEveryPage(string dataset)
    {
        var from = Start.AddTicks(1_000_001).ToOffset(TimeSpan.FromHours(-5));
        var to = from.AddMilliseconds(7);
        var handler = new RecordingHandler(request =>
        {
            var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
            var start = DateTimeOffset.Parse(query["start"]!, CultureInfo.InvariantCulture);
            var end = DateTimeOffset.Parse(query["end"]!, CultureInfo.InvariantCulture);
            var observation = Start.AddMilliseconds(103);
            if (observation < start || observation > end)
                return $$"""{"{{dataset}}":{},"next_page_token":null}""";
            if (query["page_token"] is null)
                return $$"""{"{{dataset}}":{},"next_page_token":"more"}""";

            return dataset == "trades"
                ? """{"trades":{"SPY":[{"i":7,"p":25,"s":1,"t":"2026-11-06T15:00:00.103Z"}]},"next_page_token":null}"""
                : """{"quotes":{"SPY":[{"bp":24,"bs":2,"ap":26,"as":1,"t":"2026-11-06T15:00:00.103Z"}]},"next_page_token":null}""";
        });
        using var sut = CreateSut(handler);

        var coverage = dataset == "trades"
            ? (await sut.GetHistoricalTradesAsync("SPY", from, to)).Coverage
            : (await sut.GetHistoricalQuotesAsync("SPY", from, to)).Coverage;

        var instrument = coverage.Should().ContainSingle().Subject;
        instrument.ProvesNoActivity.Should().BeFalse("a rounded window could falsely certify an empty market");
        instrument.ObservationCount.Should().Be(1);
        handler.Requests.Should().HaveCount(2).And.OnlyContain(request =>
            request.Query.Contains("start=2026-11-06T15:00:00.1000001Z", StringComparison.Ordinal)
            && request.Query.Contains("end=2026-11-06T15:00:00.1070001Z", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GetHistoricalAuctionsAsync_EndDate_IsSentAsRequestedBecauseItIsInclusive()
    {
        var handler = new RecordingHandler(_ => """{"auctions":{},"next_page_token":null}""");
        using var sut = CreateSut(handler);

        await sut.GetHistoricalAuctionsAsync("SPY", new DateOnly(2026, 11, 5), new DateOnly(2026, 11, 6));

        handler.Requests.Should().ContainSingle().Which.Query.Should()
            .Contain("start=2026-11-05").And.Contain("end=2026-11-06",
                "asking for the following day reaches into data some plans may not query");
    }

    [Theory]
    [InlineData("trades")]
    [InlineData("quotes")]
    public async Task SeparateRequests_RowNumbersNeitherSuppressOtherTicksNorDefeatOverlapDetection(string dataset)
    {
        string Row(int second) => dataset == "trades"
            ? $$"""{"i":{{second}},"p":25,"s":10,"x":"V","z":"A","t":"2026-11-06T15:00:0{{second}}Z"}"""
            : $$"""{"ap":26,"as":1,"bp":24,"bs":2,"ax":"V","bx":"V","z":"A","t":"2026-11-06T15:00:0{{second}}Z"}""";

        async Task<MarketEvent> ReadLast(string feed, params int[] seconds)
        {
            var rows = string.Join(",", seconds.Select(Row));
            var body = $$"""{"{{dataset}}":{"SPY":[{{rows}}]},"next_page_token":null}""";
            using var sut = CreateSut(new RecordingHandler(_ => body), feed);
            if (dataset == "trades")
            {
                var trade = (await sut.GetHistoricalTradesAsync("SPY", Start, Start.AddMinutes(1))).Trades.Last();
                return new(trade.Timestamp, trade.Symbol, MarketEventType.HistoricalTrade, trade, trade.SequenceNumber, sut.Name);
            }
            var quote = (await sut.GetHistoricalQuotesAsync("SPY", Start, Start.AddMinutes(1))).Quotes.Last();
            return new(quote.Timestamp, quote.Symbol, MarketEventType.HistoricalQuote, quote, quote.SequenceNumber, sut.Name);
        }

        var first = await ReadLast("iex", 1, 2);
        var next = await ReadLast("iex", 3, 4);
        var overlapping = await ReadLast("iex", 2);
        var consolidated = await ReadLast("sip", 1, 2);
        first.Sequence.Should().Be(next.Sequence).And.NotBe(overlapping.Sequence);
        var root = Directory.CreateTempSubdirectory();
        try
        {
            await using (var ledger = new PersistentDedupLedger(root.FullName))
            {
                await ledger.InitializeAsync();
                var claim = await ledger.TryReserveAsync(first, DedupLookupScope.LiveIngress);
                claim.Status.Should().Be(DedupReservationStatus.Reserved);
                await ledger.CommitDurableAsync([claim.Reservation]);
            }
            await using var restored = new PersistentDedupLedger(root.FullName);
            await restored.InitializeAsync();
            (await restored.TryReserveAsync(next, DedupLookupScope.WalRecovery)).Status.Should().Be(DedupReservationStatus.Reserved);
            (await restored.TryReserveAsync(overlapping, DedupLookupScope.WalRecovery)).Status.Should().Be(DedupReservationStatus.Duplicate);
            (await restored.TryReserveAsync(consolidated, DedupLookupScope.WalRecovery)).Status.Should().Be(DedupReservationStatus.Reserved);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static AlpacaHistoricalDataProvider CreateSut(HttpMessageHandler handler, string feed = "iex") =>
        new(keyId: "test-key", secretKey: "test-secret", feed: feed, httpClient: new HttpClient(handler));

    private sealed class RecordingHandler(Func<HttpRequestMessage, string> respond) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(respond(request), Encoding.UTF8, "application/json")
            });
        }
    }
}
