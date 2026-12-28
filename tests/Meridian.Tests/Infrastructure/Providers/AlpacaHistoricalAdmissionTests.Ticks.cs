using System.Net;
using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Infrastructure.Adapters.Alpaca;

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
}
