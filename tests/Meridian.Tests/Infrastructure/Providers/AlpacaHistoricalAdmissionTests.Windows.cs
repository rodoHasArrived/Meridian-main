using System.Net;
using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Infrastructure.Adapters.Alpaca;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed partial class AlpacaHistoricalAdmissionTests
{
    [Theory]
    [InlineData("trades", "missing", AlpacaHistoricalRejection.PartialResponse)]
    [InlineData("quotes", "missing", AlpacaHistoricalRejection.PartialResponse)]
    [InlineData("trades", "duplicate", AlpacaHistoricalRejection.MalformedEnvelope)]
    [InlineData("quotes", "duplicate", AlpacaHistoricalRejection.MalformedEnvelope)]
    [InlineData("trades", "alias", AlpacaHistoricalRejection.MalformedEnvelope)]
    [InlineData("quotes", "token", AlpacaHistoricalRejection.MalformedEnvelope)]
    [InlineData("trades", "empty-token", AlpacaHistoricalRejection.MalformedEnvelope)]
    [InlineData("quotes", "blank-token", AlpacaHistoricalRejection.MalformedEnvelope)]
    [InlineData("trades", "null-body", AlpacaHistoricalRejection.MalformedEnvelope)]
    [InlineData("quotes", "null-body", AlpacaHistoricalRejection.MalformedEnvelope)]
    public async Task KeyedPage_InvalidResponseCannotCertifyNoActivity(string dataset, string defect, AlpacaHistoricalRejection expected)
    {
        using var sut = CreateSut(new Handler(_ => defect switch
        {
            "missing" => new HttpResponseMessage(HttpStatusCode.NotFound),
            "empty-token" => Ok("""{"trades":{},"next_page_token":""}"""),
            "blank-token" => Ok("""{"quotes":{},"next_page_token":" "}"""),
            "null-body" => Ok($$"""{"{{dataset}}":null,"next_page_token":null}"""),
            "alias" => Ok($$"""{"{{dataset}}":{"SPY":[],"spy":[]},"next_page_token":null}"""),
            "token" => Ok($$"""{"{{dataset}}":{},"next_page_token":"more","next_page_token":null}"""),
            _ => Ok($$"""{"{{dataset}}":{"SPY":[{}]},"{{dataset}}":{},"next_page_token":null}""")
        }));
        Func<Task> read = dataset == "trades"
            ? () => sut.GetHistoricalTradesAsync("SPY", Start, Start.AddSeconds(1))
            : () => sut.GetHistoricalQuotesAsync("SPY", Start, Start.AddSeconds(1));

        (await read.Should().ThrowAsync<AlpacaHistoricalAdmissionException>()).Which.Rejection.Should().Be(expected);
    }

    [Theory]
    [InlineData("trades")]
    [InlineData("quotes")]
    public async Task KeyedPage_CompletedEmptyResponseCanProveNoActivity(string dataset)
    {
        using var sut = CreateSut(new Handler(_ => Ok($$"""{"{{dataset}}":{},"next_page_token":null}""")));
        var coverage = dataset == "trades"
            ? (await sut.GetHistoricalTradesAsync("SPY", Start, Start.AddSeconds(1))).Coverage
            : (await sut.GetHistoricalQuotesAsync("SPY", Start, Start.AddSeconds(1))).Coverage;

        coverage.Should().ContainSingle().Which.ProvesNoActivity.Should().BeTrue();
    }

    [Theory]
    [InlineData("trades", "2026-11-05T14:59:59.999999999Z", AlpacaHistoricalRejection.OutsideRequestedWindow)]
    [InlineData("quotes", "2026-11-05T15:00:01.000000001Z", AlpacaHistoricalRejection.OutsideRequestedWindow)]
    [InlineData("trades", "2026-11-05T15:00:01.000000001Z", AlpacaHistoricalRejection.OutsideRequestedWindow)]
    [InlineData("quotes", "2026-11-05T15:00:00", AlpacaHistoricalRejection.MissingRequiredField)]
    [InlineData("trades", "2026-11-05T15:00:00.1234567891Z", AlpacaHistoricalRejection.MissingRequiredField)]
    public async Task TickBeyondInclusiveWindowOrWithoutValidClock_RejectsContinuation(
        string dataset, string time, AlpacaHistoricalRejection expected)
    {
        using var sut = CreateSut(new Handler(request => Ok(IsContinuation(request)
            ? $$"""{"{{dataset}}":{"SPY":[{"t":"{{time}}","p":25,"s":5,"bp":24,"bs":2,"ap":26,"as":1}]},"next_page_token":null}"""
            : $$"""{"{{dataset}}":{},"next_page_token":"more"}""")));
        Func<Task> read = dataset == "trades"
            ? () => sut.GetHistoricalTradesAsync("SPY", Start, Start.AddSeconds(1))
            : () => sut.GetHistoricalQuotesAsync("SPY", Start, Start.AddSeconds(1));

        (await read.Should().ThrowAsync<AlpacaHistoricalAdmissionException>()).Which.Rejection.Should().Be(expected);
    }

    [Fact]
    public async Task TickWindow_BackwardsIsRejectedBeforeARequest()
    {
        var handler = new Handler(_ => throw new InvalidOperationException());
        using var sut = CreateSut(handler);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => sut.GetHistoricalTradesAsync("SPY", Start, Start.AddTicks(-1)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => sut.GetHistoricalQuotesAsync("SPY", Start, Start.AddTicks(-1)));
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Trades_OvernightPreservesSourceOrderAndTradingDateAtNanosecondPrecision()
    {
        const string body = """
            {"trades":{"SPY":[
              {"x":"V","z":"A","p":25,"s":1,"i":9,"t":"2026-12-06T21:00:00.999999999-05:00"},
              {"x":"V","z":"A","p":26,"s":1,"i":8,"t":"2026-12-07T02:00:00.99999991Z"},
              {"x":"V","z":"A","p":27,"s":1,"t":"2026-12-07T02:00:01Z"}]},
             "next_page_token":null}
            """;
        using var sut = CreateSut(new Handler(_ => Ok(body)));
        var end = new DateTimeOffset(2026, 12, 7, 2, 0, 1, TimeSpan.Zero);
        var rows = (await sut.GetHistoricalTradesAsync("SPY", end.AddTicks(-1), end)).Trades;

        rows.Select(t => t.Price).Should().Equal(26m, 25m, 27m);
        rows.Select(t => (int)t.NanosecondRemainder).Should().Equal(10, 99, 0);
        rows.Should().OnlyContain(t => t.Origin!.Feed == "iex" && t.Origin.TradingDate == new DateOnly(2026, 12, 7));
        rows[0].Origin!.TradeId.Should().Be("8");
        rows[0].Origin!.Tape.Should().Be("A");
        rows[2].Origin!.TradeId.Should().BeNull();
        rows[2].TradeIdSource.Should().Be(HistoricalTradeIdSource.RetrievalLocal);
        rows[2].ArrivalId.Should().NotBeNullOrEmpty();
    }

    [Theory]
    [InlineData("Q", "corrected", false)]
    [InlineData("N", "incorrect", true)]
    [InlineData(" ", "canceled", true)]
    public async Task Trades_KeepSipFacilityAndUpdateEvidence(string facility, string update, bool invalid)
    {
        var body = $$"""
            {"trades":{"SPY":[{"t":"2026-12-15T15:00:00Z","i":7,"x":"D","z":"B",
             "p":25,"s":10,"f":"{{facility}}","u":"{{update}}"}]},"next_page_token":null}
            """;
        using var sut = new AlpacaHistoricalDataProvider(keyId: "fixture", secretKey: "fixture", feed: "sip",
            httpClient: new HttpClient(new Handler(_ => Ok(body))));
        var at = new DateTimeOffset(2026, 12, 15, 15, 0, 0, TimeSpan.Zero);
        var result = await sut.GetHistoricalTradesAsync("SPY", at, at);
        var trade = result.Trades.Should().ContainSingle().Which;
        trade.Origin!.ReportingFacilityCode.Should().Be(facility);
        trade.Origin.IsOffExchange.Should().BeTrue();
        trade.ProviderUpdate.Should().Be(update);
        trade.IsInvalidated.Should().Be(invalid);
        result.Coverage!.Single().ProvesNoActivity.Should().BeFalse();
    }

    [Theory]
    [InlineData("\"u\":\"other\"")]
    [InlineData("\"u\":null")]
    [InlineData("\"f\":\"\"")]
    [InlineData("\"f\":\"QQ\"")]
    [InlineData("\"i\":1.5")]
    [InlineData("\"i\":-1")]
    public async Task Trades_RejectInvalidIdentityOrUpdate(string field)
    {
        var body = $$"""
            {"trades":{"SPY":[{"t":"2026-11-05T15:00:00Z","p":25,"s":1,{{field}}}]},"next_page_token":null}
            """;
        using var sut = CreateSut(new Handler(_ => Ok(body)));
        await Assert.ThrowsAsync<AlpacaHistoricalAdmissionException>(() =>
            sut.GetHistoricalTradesAsync("SPY", Start, Start.AddSeconds(1)));
    }

    [Theory]
    [InlineData("\"z\":\"A\"")]
    [InlineData("\"x\":\"V\"")]
    public async Task MissingVenueOrTape_EvenAnIdenticalIdCannotEstablishRedelivery(string field)
    {
        var row = $$"""{"t":"2026-11-05T15:00:00Z","p":25,"s":1,"i":7,{{field}}}""";
        using var sut = CreateSut(new Handler(_ => Ok($$"""{"trades":{"SPY":[{{row}},{{row}}]},"next_page_token":null}""")));
        var result = await sut.GetHistoricalTradesAsync("SPY", Start, Start.AddSeconds(1));
        result.Trades.Should().HaveCount(2).And.OnlyContain(t => t.TradeIdSource == HistoricalTradeIdSource.ProviderNative);
        result.Trades.Select(t => t.ArrivalId).Should().NotContainNulls().And.OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task Quotes_WithdrawalsKeepTheirOwnClockEvenWhenTheyShareATick()
    {
        const string body = """
            {"quotes":{"SPY":[
              {"bp":0,"bs":0,"ap":0,"as":0,"t":"2026-11-05T15:00:00.000000099Z"},
              {"bp":24,"bs":3,"ap":26,"as":1,"t":"2026-11-05T15:00:00.000000001Z"}]},
             "next_page_token":null}
            """;
        using var sut = CreateSut(new Handler(_ => Ok(body)));
        var rows = (await sut.GetHistoricalQuotesAsync("SPY", Start, Start.AddTicks(1))).Quotes;

        rows.Select(q => (int)q.NanosecondRemainder).Should().Equal(1, 99);
        rows.Should().OnlyContain(q => q.Feed == "iex" && q.Timestamp == Start);
        rows[0].Spread.Should().Be(2);
        rows[1].Spread.Should().BeNull();
    }

    [Theory]
    [InlineData(12, 22, "2026-12-22T05:00:00Z", "2026-12-23T04:59:59.9999999Z")]
    [InlineData(7, 2, "2026-07-02T04:00:00Z", "2026-07-03T03:59:59.9999999Z")]
    [InlineData(3, 8, "2026-03-08T05:00:00Z", "2026-03-09T03:59:59.9999999Z")]
    [InlineData(11, 1, "2026-11-01T04:00:00Z", "2026-11-02T04:59:59.9999999Z")]
    public async Task DailyBars_BothInclusiveEndpointsUseNewYorkCalendarBoundaries(int month, int day, string start, string end)
    {
        var handler = new Handler(_ => Ok(Bars(null)));
        using var sut = CreateSut(handler);
        var date = new DateOnly(2026, month, day);
        await sut.GetDailyBarsAsync("AAPL", date, date);
        await sut.GetRawAccountingCloseAsync("AAPL", date, date);
        handler.Requests.Should().HaveCount(2).And.OnlyContain(uri =>
            uri.Query.Contains($"start={start}&end={end}&", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DailyBars_UnboundedEndLeavesTheFeedCutoffToTheProvider()
    {
        var handler = new Handler(_ => Ok(Bars(null)));
        using var sut = CreateSut(handler);
        await sut.GetDailyBarsAsync("AAPL", Session, null);
        handler.Requests.Should().ContainSingle().Which.Query.Should().NotContain("end=");
    }

    private const string Measured = """{"t":"2026-11-05T05:00:00Z","o":25,"h":26,"l":24,"c":25.1,"v":1500,"n":18,"vw":25.02217}""";

    [Theory]
    [InlineData("2026-11-05T00:00:00Z")]
    [InlineData("2026-11-05T04:59:59.9999999Z")]
    [InlineData("2026-11-05T05:00:01Z")]
    [InlineData("2026-11-06T05:00:00Z")]
    public async Task DailyBars_NeitherHistoryNorAccountingCanUseAnotherStartInstant(string instant)
    {
        var bar = Measured.Replace("2026-11-05T05:00:00Z", instant, StringComparison.Ordinal);
        using var sut = CreateSut(new Handler(_ => Ok(Bars(null, bar))));
        var history = () => sut.GetDailyBarsAsync("AAPL", Session, Session);
        var accounting = () => sut.GetRawAccountingCloseAsync("AAPL", Session, Session);
        await history.Should().ThrowAsync<AlpacaHistoricalAdmissionException>();
        await accounting.Should().ThrowAsync<AlpacaHistoricalAdmissionException>();
    }

    [Theory]
    [InlineData("iex", "raw")]
    [InlineData("sip", "all")]
    public async Task DailyBars_MeasurementsSurviveBothPriceProjections(string feed, string adjustment)
    {
        var same = Measured.Replace("05:00:00Z", "00:00:00-05:00", StringComparison.Ordinal)
            .Replace("25.02217", "25.022170", StringComparison.Ordinal);
        using var http = new HttpClient(new Handler(_ => Ok(Bars(null, Measured, same))));
        using var sut = new AlpacaHistoricalDataProvider("key", "secret", feed, adjustment, httpClient: http);
        var adjusted = (await sut.GetAdjustedDailyBarsAsync("AAPL", Session, Session)).Should().ContainSingle().Subject;
        var window = (await sut.GetDailyBarsAsync("AAPL", Session, Session)).Should().ContainSingle().Subject.AggregateWindow;
        window.Should().NotBeNull().And.Be(adjusted.AggregateWindow);
        window!.StartUtc.Should().Be(Start.AddHours(-10));
        window.Feed.Should().Be(feed);
        window.TradeCount.Should().Be(18);
        window.Vwap.Should().Be(25.02217m);
        window.VolumeSession.Should().BeNull();
        window.PriceSession.Should().BeNull();
        window.VwapSession.Should().BeNull();
    }

    [Fact]
    public async Task DailyBars_PreviousShapeDoesNotCertifyMissingMeasurementsAsZero()
    {
        using var sut = CreateSut(new Handler(_ => Ok(Bars(null, Bar("2026-11-05", 25m)))));
        var window = (await sut.GetDailyBarsAsync("AAPL", Session, Session)).Single().AggregateWindow!;
        window.Feed.Should().Be("iex");
        window.TradeCount.Should().BeNull();
        window.Vwap.Should().BeNull();
    }

    [Fact]
    public async Task DailyBars_ReversedRangeAndBlankCursorCannotShowCompleteness()
    {
        var handler = new Handler(_ => Ok(Bars("", Measured)));
        using var sut = CreateSut(handler);
        var reversed = () => sut.GetDailyBarsAsync("AAPL", Session.AddDays(1), Session);
        await reversed.Should().ThrowAsync<ArgumentException>();
        handler.Requests.Should().BeEmpty();
        var act = () => sut.GetDailyBarsAsync("AAPL", Session, Session);
        await act.Should().ThrowAsync<AlpacaHistoricalAdmissionException>();
    }

    [Theory]
    [InlineData("18", "19")]
    [InlineData("25.02217", "25.02218")]
    [InlineData(",\"n\":18", "")]
    public async Task DailyBars_ChangesBeyondOhlcvConflictAcrossPages(string before, string after)
    {
        using var sut = CreateSut(new Handler(request => Ok(IsContinuation(request)
            ? Bars(null, Measured.Replace(before, after, StringComparison.Ordinal))
            : Bars("next", Measured))));
        var act = () => sut.GetDailyBarsAsync("AAPL", Session, Session);
        (await act.Should().ThrowAsync<AlpacaHistoricalAdmissionException>()).Which.Rejection
            .Should().Be(AlpacaHistoricalRejection.ConflictingObservation);
    }

    [Theory]
    [InlineData("18", "-1")]
    [InlineData("18", "1.5")]
    [InlineData("18", "2147483648")]
    [InlineData("25.02217", "-1")]
    [InlineData("25.02217", "\"25\"")]
    [InlineData("26,\"l\"", "25,\"l\"")]
    [InlineData("24,\"c\"", "25.01,\"c\"")]
    [InlineData("05:00:00Z", "05:00:00")]
    [InlineData("05:00:00Z", "05:00:00.000000001Z")]
    [InlineData("18", "null")]
    [InlineData("25.02217", "null")]
    public async Task DailyBars_CannotRepairContradictoryOrMalformedPricesAndMeasurements(string before, string after)
    {
        using var sut = CreateSut(new Handler(_ => Ok(Bars(null, Measured.Replace(before, after, StringComparison.Ordinal)))));
        var act = () => sut.GetDailyBarsAsync("AAPL", Session, Session);
        await act.Should().ThrowAsync<AlpacaHistoricalAdmissionException>();
    }
}
