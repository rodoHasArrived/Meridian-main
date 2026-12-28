using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.Core;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

/// <summary>
/// Response admission for Alpaca historical bars, trades and quotes. Every fixture is synthetic;
/// each defect is one Alpaca's Market Data API declares impossible (a required field missing, an
/// instrument that was not requested) and must fail the retrieval rather than shrink it silently.
/// </summary>
public sealed partial class AlpacaHistoricalAdmissionTests
{
    private static readonly DateOnly Session = new(2026, 11, 5);
    private static readonly DateTimeOffset Start = new(2026, 11, 5, 15, 0, 0, TimeSpan.Zero);

    // ---------------------------------------------------------------- daily bars

    [Theory]
    [InlineData("""{"symbol":"MSFT","bars":[BAR],"next_page_token":null}""", AlpacaHistoricalRejection.InstrumentMismatch)]
    [InlineData("""{"bars":[BAR],"next_page_token":null}""", AlpacaHistoricalRejection.MalformedEnvelope)]
    [InlineData("""{"symbol":"AAPL","bars":[BAR]}""", AlpacaHistoricalRejection.MalformedEnvelope)]
    [InlineData("""{"symbol":"AAPL","next_page_token":null}""", AlpacaHistoricalRejection.MalformedEnvelope)]
    [InlineData("""{"symbol":"AAPL","bars":{},"next_page_token":null}""", AlpacaHistoricalRejection.MalformedEnvelope)]
    [InlineData("""not json""", AlpacaHistoricalRejection.MalformedEnvelope)]
    [InlineData("""{"symbol":"AAPL","bars":[{"o":10,"h":11,"l":9,"c":10,"v":1}],"next_page_token":null}""", AlpacaHistoricalRejection.MissingRequiredField)]
    [InlineData("""{"symbol":"AAPL","bars":[{"t":"2026-11-05T05:00:00Z","o":10,"h":11,"l":9,"v":1}],"next_page_token":null}""", AlpacaHistoricalRejection.MissingRequiredField)]
    [InlineData("""{"symbol":"AAPL","bars":[{"t":"2026-11-05T05:00:00Z","o":10,"h":11,"l":9,"c":10}],"next_page_token":null}""", AlpacaHistoricalRejection.MissingRequiredField)]
    [InlineData("""{"symbol":"AAPL","bars":[{"t":"2026-11-05T05:00:00Z","o":10,"h":11,"l":9,"c":"10","v":1}],"next_page_token":null}""", AlpacaHistoricalRejection.MissingRequiredField)]
    [InlineData("""{"symbol":"AAPL","bars":[{"t":"2026-11-05T05:00:00Z","o":10,"h":11,"l":0,"c":10,"v":1}],"next_page_token":null}""", AlpacaHistoricalRejection.InvalidObservation)]
    [InlineData("""{"symbol":"AAPL","bars":[{"t":"2026-11-05T05:00:00Z","o":10,"h":11,"l":9,"c":10,"v":-1}],"next_page_token":null}""", AlpacaHistoricalRejection.InvalidObservation)]
    [InlineData("""{"symbol":"AAPL","bars":[{"t":"2026-11-06T05:00:00Z","o":10,"h":11,"l":9,"c":10,"v":1}],"next_page_token":null}""", AlpacaHistoricalRejection.OutsideRequestedWindow)]
    public async Task DailyBars_DefectiveResponse_IsRefusedWithItsReason(string body, AlpacaHistoricalRejection expected)
    {
        using var sut = CreateSut(new Handler(_ => Ok(body.Replace("BAR", Bar("2026-11-05", 10m), StringComparison.Ordinal))));

        var act = () => sut.GetAdjustedDailyBarsAsync("AAPL", Session, Session);

        (await act.Should().ThrowAsync<AlpacaHistoricalAdmissionException>()).Which.Rejection.Should().Be(expected);
    }

    [Fact]
    public async Task DailyBars_MalformedPageAfterAGoodPage_ReturnsNothing()
    {
        var handler = new Handler(request => Ok(IsContinuation(request)
            ? """{"symbol":"AAPL","bars":[{"t":"2026-11-05T05:00:00Z","o":10,"h":11,"l":9}],"next_page_token":null}"""
            : Bars(token: "next", Bar("2026-11-04", 10m))));
        using var sut = CreateSut(handler);

        var act = () => sut.GetAdjustedDailyBarsAsync("AAPL", Session.AddDays(-1), Session);

        (await act.Should().ThrowAsync<AlpacaHistoricalAdmissionException>()).Which.Rejection
            .Should().Be(AlpacaHistoricalRejection.MissingRequiredField, "a good first page must not be published as the whole history");
        handler.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task DailyBars_ResponseForAnotherInstrumentOnALaterPage_IsRefused()
    {
        using var sut = CreateSut(new Handler(request => Ok(IsContinuation(request)
            ? Bars(token: null, Bar("2026-11-05", 10m)).Replace("AAPL", "AAPLW", StringComparison.Ordinal)
            : Bars(token: "next", Bar("2026-11-04", 10m)))));

        var act = () => sut.GetAdjustedDailyBarsAsync("AAPL", Session.AddDays(-1), Session);

        (await act.Should().ThrowAsync<AlpacaHistoricalAdmissionException>()).Which.Rejection
            .Should().Be(AlpacaHistoricalRejection.InstrumentMismatch);
    }

    [Fact]
    public async Task DailyBars_SameSessionTwiceAcrossPages_IsKeptOnceWhenIdenticalAndRefusedWhenDifferent()
    {
        using var identical = CreateSut(new Handler(request => Ok(IsContinuation(request)
            ? Bars(token: null, Bar("2026-11-05", 10m))
            : Bars(token: "next", Bar("2026-11-05", 10m)))));
        using var conflicting = CreateSut(new Handler(request => Ok(IsContinuation(request)
            ? Bars(token: null, Bar("2026-11-05", 11m))
            : Bars(token: "next", Bar("2026-11-05", 10m)))));

        (await identical.GetAdjustedDailyBarsAsync("AAPL", Session, Session)).Should().ContainSingle();
        var act = () => conflicting.GetAdjustedDailyBarsAsync("AAPL", Session, Session);
        (await act.Should().ThrowAsync<AlpacaHistoricalAdmissionException>()).Which.Rejection
            .Should().Be(AlpacaHistoricalRejection.ConflictingObservation);
    }

    [Fact]
    public async Task DailyBars_ZeroVolumeAndNullBars_AreLegitimateObservations()
    {
        using var sut = CreateSut(new Handler(request => Ok(IsContinuation(request)
            ? """{"symbol":"AAPL","bars":null,"next_page_token":null}"""
            : Bars(token: "next", """{"t":"2026-11-05T05:00:00Z","o":10,"h":10,"l":10,"c":10,"v":0}"""))));

        var bar = (await sut.GetAdjustedDailyBarsAsync("AAPL", Session, Session)).Should().ContainSingle().Subject;

        bar.Volume.Should().Be(0, "a session with no volume is an observation, not a missing field");
        bar.Symbol.Should().Be("AAPL");
    }

    [Fact]
    public async Task DailyBars_NotFoundOnTheFirstPage_IsNoDataButOnAContinuationIsIncomplete()
    {
        using var none = CreateSut(new Handler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
        using var broken = CreateSut(new Handler(request => IsContinuation(request)
            ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : Ok(Bars(token: "next", Bar("2026-11-04", 10m)))));

        (await none.GetAdjustedDailyBarsAsync("AAPL", Session, Session)).Should().BeEmpty();
        var act = () => broken.GetAdjustedDailyBarsAsync("AAPL", Session.AddDays(-1), Session);
        (await act.Should().ThrowAsync<AlpacaHistoricalAdmissionException>()).Which.Rejection
            .Should().Be(AlpacaHistoricalRejection.IncompletePagination);
    }

    [Fact]
    public async Task DailyBars_PartialContent_IsRefused()
    {
        using var sut = CreateSut(new Handler(_ => Ok(Bars(token: null, Bar("2026-11-05", 10m)), HttpStatusCode.PartialContent)));

        var act = () => sut.GetAdjustedDailyBarsAsync("AAPL", Session, Session);

        (await act.Should().ThrowAsync<AlpacaHistoricalAdmissionException>()).Which.Rejection
            .Should().Be(AlpacaHistoricalRejection.PartialResponse);
    }

    [Fact]
    public async Task DailyBars_EndlessDistinctCursors_StopAtThePageCeiling()
    {
        var page = 0;
        var handler = new Handler(_ => Ok(Bars(token: $"cursor-{++page}")));
        using var sut = CreateSut(handler);

        var act = () => sut.GetAdjustedDailyBarsAsync("AAPL", Session, Session);

        (await act.Should().ThrowAsync<AlpacaHistoricalAdmissionException>()).Which.Rejection
            .Should().Be(AlpacaHistoricalRejection.IncompletePagination);
        handler.Requests.Should().HaveCount(AlpacaHistoricalDataProvider.MaxDailyBarPages);
    }

    [Fact]
    public async Task DailyBars_CancellationBetweenPages_Propagates()
    {
        using var cancellation = new CancellationTokenSource();
        var handler = new Handler(_ =>
        {
            cancellation.Cancel();
            return Ok(Bars(token: "next", Bar("2026-11-05", 10m)));
        });
        using var sut = CreateSut(handler);

        var act = () => sut.GetAdjustedDailyBarsAsync("AAPL", Session, Session, cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        handler.Requests.Should().ContainSingle("no further page is requested once the caller has cancelled");
    }

    // ---------------------------------------------------------------- trades

    [Theory]
    [InlineData("""{"i":1,"p":10,"s":5,"x":"V"}""", AlpacaHistoricalRejection.MissingRequiredField)]
    [InlineData("""{"i":1,"t":"2026-11-05T15:00:00Z","s":5,"x":"V"}""", AlpacaHistoricalRejection.MissingRequiredField)]
    [InlineData("""{"i":1,"t":"2026-11-05T15:00:00Z","p":10,"x":"V"}""", AlpacaHistoricalRejection.MissingRequiredField)]
    [InlineData("""{"i":1,"t":"not-a-time","p":10,"s":5}""", AlpacaHistoricalRejection.MissingRequiredField)]
    [InlineData("""{"i":1,"t":"2026-11-05T15:00:00Z","p":0,"s":5}""", AlpacaHistoricalRejection.InvalidObservation)]
    [InlineData("""{"i":1,"t":"2026-11-05T15:00:00Z","p":10,"s":0}""", AlpacaHistoricalRejection.InvalidObservation)]
    [InlineData("""{"i":{},"t":"2026-11-05T15:00:00Z","p":10,"s":5}""", AlpacaHistoricalRejection.MissingRequiredField)]
    public async Task Trades_DefectiveObservation_IsRefusedNotSkippedOrZeroed(string trade, AlpacaHistoricalRejection expected)
    {
        using var sut = CreateSut(new Handler(_ => Ok($$"""{"trades":{"SPY":[{{trade}}]},"next_page_token":null}""")));

        var act = () => sut.GetHistoricalTradesAsync("SPY", Start, Start.AddMinutes(1));

        (await act.Should().ThrowAsync<AlpacaHistoricalAdmissionException>()).Which.Rejection.Should().Be(expected);
    }

    [Theory]
    [InlineData("""{"trades":{"SPY":[]}}""", AlpacaHistoricalRejection.MalformedEnvelope)]
    [InlineData("""{"next_page_token":null}""", AlpacaHistoricalRejection.MalformedEnvelope)]
    [InlineData("""{"trades":{"QQQ":[]},"next_page_token":null}""", AlpacaHistoricalRejection.InstrumentMismatch)]
    [InlineData("""{"trades":{"SPY":{}},"next_page_token":null}""", AlpacaHistoricalRejection.MalformedEnvelope)]
    public async Task Trades_DefectiveEnvelope_IsRefused(string body, AlpacaHistoricalRejection expected)
    {
        using var sut = CreateSut(new Handler(_ => Ok(body)));

        var act = () => sut.GetHistoricalTradesAsync("SPY", Start, Start.AddMinutes(1));

        (await act.Should().ThrowAsync<AlpacaHistoricalAdmissionException>()).Which.Rejection.Should().Be(expected);
    }

    [Fact]
    public async Task Trades_MissingNativeId_IsMarkedRetrievalLocalAndCannotEqualANativeId()
    {
        const string body = """
            {"trades":{"SPY":[
              {"i":1,"p":10,"s":100,"t":"2026-11-05T15:00:00.1Z","x":"V"},
              {"p":10,"s":250,"t":"2026-11-05T15:00:00.2Z","x":"V"},
              {"i":"","p":10,"s":300,"t":"2026-11-05T15:00:00.3Z","x":"V"}]},
             "next_page_token":null}
            """;
        using var sut = CreateSut(new Handler(_ => Ok(body)));

        var trades = (await sut.GetHistoricalTradesAsync("SPY", Start, Start.AddMinutes(1))).Trades;

        trades.Select(t => t.TradeIdSource).Should().Equal(
            HistoricalTradeIdSource.ProviderNative, HistoricalTradeIdSource.RetrievalLocal, HistoricalTradeIdSource.RetrievalLocal);
        trades[0].TradeId.Should().Be("1");
        trades.Skip(1).Should().OnlyContain(t => t.TradeId.StartsWith("retrieval-local:", StringComparison.Ordinal),
            "a placeholder must never look like Alpaca's numeric identifier, which here is also 1");
    }

    [Fact]
    public async Task Trades_PlaceholdersFromTwoRetrievals_AreNotEvidenceOfTheSameTransaction()
    {
        using var first = CreateSut(new Handler(_ => Ok("""{"trades":{"SPY":[{"p":10,"s":100,"t":"2026-11-05T15:00:00Z"}]},"next_page_token":null}""")));
        using var second = CreateSut(new Handler(_ => Ok("""{"trades":{"SPY":[{"p":10,"s":250,"t":"2026-11-05T15:00:00Z"}]},"next_page_token":null}""")));

        var a = (await first.GetHistoricalTradesAsync("SPY", Start, Start.AddMinutes(1))).Trades.Single();
        var b = (await second.GetHistoricalTradesAsync("SPY", Start, Start.AddMinutes(1))).Trades.Single();

        a.TradeId.Should().Be(b.TradeId, "each retrieval numbers its own placeholders from zero");
        new[] { a, b }.Should().OnlyContain(t => t.TradeIdSource == HistoricalTradeIdSource.RetrievalLocal,
            "so a consumer can tell the shared value is not a transaction identity");
    }

    [Fact]
    public async Task Trades_EmptyPageWithAContinuationToken_KeepsPaging()
    {
        var handler = new Handler(request => Ok(IsContinuation(request)
            ? """{"trades":{"SPY":[{"i":7,"p":10,"s":5,"t":"2026-11-05T15:00:30Z"}]},"next_page_token":null}"""
            : """{"trades":{},"next_page_token":"next"}"""));
        using var sut = CreateSut(handler);

        var result = await sut.GetHistoricalTradesAsync("SPY", Start, Start.AddMinutes(1));

        result.Trades.Should().ContainSingle().Which.TradeId.Should().Be("7");
        handler.Requests.Should().HaveCount(2, "an empty page is not the end of the window while a token remains");
        result.Coverage.Should().ContainSingle().Which.Status.Should().Be(HistoricalInstrumentCoverageStatus.Complete);
    }

    [Fact]
    public async Task Trades_MalformedContinuationPage_DiscardsEarlierPages()
    {
        using var sut = CreateSut(new Handler(request => Ok(IsContinuation(request)
            ? """{"trades":{"SPY":[{"i":8,"s":5,"t":"2026-11-05T15:00:30Z"}]},"next_page_token":null}"""
            : """{"trades":{"SPY":[{"i":7,"p":10,"s":5,"t":"2026-11-05T15:00:00Z"}]},"next_page_token":"next"}""")));

        var act = () => sut.GetHistoricalTradesAsync("SPY", Start, Start.AddMinutes(1));

        await act.Should().ThrowAsync<AlpacaHistoricalAdmissionException>();
    }

    // ---------------------------------------------------------------- quotes

    [Theory]
    [InlineData("ap")]
    [InlineData("as")]
    [InlineData("bp")]
    [InlineData("bs")]
    [InlineData("t")]
    public async Task Quotes_MissingRequiredField_IsRefusedNotReadAsZero(string field)
    {
        var fields = new Dictionary<string, string>
        {
            ["ap"] = "10.02",
            ["as"] = "3",
            ["bp"] = "10.01",
            ["bs"] = "4",
            ["t"] = "\"2026-11-05T15:00:00Z\""
        };
        fields.Remove(field);
        var quote = "{" + string.Join(",", fields.Select(kv => $"\"{kv.Key}\":{kv.Value}")) + "}";
        using var sut = CreateSut(new Handler(_ => Ok($$"""{"quotes":{"SPY":[{{quote}}]},"next_page_token":null}""")));

        var act = () => sut.GetHistoricalQuotesAsync("SPY", Start, Start.AddMinutes(1));

        (await act.Should().ThrowAsync<AlpacaHistoricalAdmissionException>()).Which.Rejection
            .Should().Be(AlpacaHistoricalRejection.MissingRequiredField);
    }

    [Fact]
    public async Task Quotes_EmptyBidSide_IsKeptAsAZeroObservation()
    {
        using var sut = CreateSut(new Handler(_ => Ok(
            """{"quotes":{"SPY":[{"ap":10.02,"as":3,"ax":"V","bp":0,"bs":0,"bx":"","t":"2026-11-05T15:00:00Z"}]},"next_page_token":null}""")));

        var quote = (await sut.GetHistoricalQuotesAsync("SPY", Start, Start.AddMinutes(1))).Quotes.Should().ContainSingle().Subject;

        quote.BidPrice.Should().Be(0m);
        quote.BidSize.Should().Be(0);
        quote.AskSize.Should().Be(3);
        quote.Spread.Should().BeNull();
        quote.MidPrice.Should().BeNull();
        quote.SpreadBps.Should().BeNull();
        quote.SizeUnit.Should().Be(QuoteSizeUnit.Shares);
    }

    [Theory]
    [InlineData("2025-11-03T04:59:59.999999999Z", QuoteSizeUnit.RoundLots)]
    [InlineData("2025-11-03T05:00:00Z", QuoteSizeUnit.Shares)]
    public async Task Quotes_RestSizeBasisUsesTheEasternEffectiveDateWithoutRescaling(string time, QuoteSizeUnit unit)
    {
        using var sut = CreateSut(new Handler(_ => Ok(
            $$"""{"quotes":{"SPY":[{"ap":25.20,"as":3,"ax":"V","bp":24.80,"bs":7,"bx":"N","t":"{{time}}"}]},"next_page_token":null}""")));
        var at = DateTimeOffset.Parse(time, CultureInfo.InvariantCulture);
        var quote = (await sut.GetHistoricalQuotesAsync("SPY", at.AddMinutes(-1), at.AddMinutes(1))).Quotes.Single();
        quote.SizeUnit.Should().Be(unit);
        quote.BidSize.Should().Be(7);
        quote.AskSize.Should().Be(3);
        quote.Spread.Should().Be(0.40m);
        quote.MidPrice.Should().Be(25m);
        quote.SpreadBps.Should().Be(160m);
    }

    // ---------------------------------------------------------------- multi-symbol coverage

    [Fact]
    public async Task MultiSymbol_BoundedRetrieval_DoesNotProveUnreachedInstrumentsInactive()
    {
        // Served in symbol order with the page limit spanning the whole request: the limit is
        // spent on AAPL and part of MSFT, and TSLA is never reached.
        var handler = new Handler(_ => Ok("""
            {"trades":{
              "AAPL":[{"i":1,"p":10,"s":1,"t":"2026-11-05T15:00:00Z"},{"i":2,"p":10,"s":1,"t":"2026-11-05T15:00:01Z"}],
              "MSFT":[{"i":3,"p":20,"s":1,"t":"2026-11-05T15:00:00.5Z"}]},
             "next_page_token":"more"}
            """));
        using var sut = CreateSut(handler);

        var result = await sut.GetHistoricalTradesAsync(new[] { "AAPL", "msft", "TSLA" }, Start, Start.AddMinutes(1), limit: 3);

        result.HasMore.Should().BeTrue();
        result.Coverage.Should().BeEquivalentTo(new[]
        {
            new HistoricalInstrumentCoverage("AAPL", 2, HistoricalInstrumentCoverageStatus.Truncated),
            new HistoricalInstrumentCoverage("MSFT", 1, HistoricalInstrumentCoverageStatus.Truncated),
            new HistoricalInstrumentCoverage("TSLA", 0, HistoricalInstrumentCoverageStatus.Truncated)
        });
        result.Coverage!.Should().OnlyContain(c => !c.ProvesNoActivity, "TSLA was never examined");
        handler.Requests.Should().ContainSingle().Which.Query.Should().Contain("symbols=AAPL%2CMSFT%2CTSLA");
    }

    [Fact]
    public async Task MultiSymbol_CompleteRetrievalAcrossPages_ProvesAnAbsentInstrumentInactive()
    {
        var handler = new Handler(request => Ok(IsContinuation(request)
            ? """{"quotes":{"MSFT":[{"ap":21,"as":1,"bp":20,"bs":1,"t":"2026-11-05T15:00:02Z"}]},"next_page_token":null}"""
            : """{"quotes":{"AAPL":[{"ap":11,"as":1,"bp":10,"bs":1,"t":"2026-11-05T15:00:01Z"}]},"next_page_token":"next"}"""));
        using var sut = CreateSut(handler);

        var result = await sut.GetHistoricalQuotesAsync(new[] { "AAPL", "MSFT", "TSLA" }, Start, Start.AddMinutes(1));

        result.Quotes.Select(q => q.Symbol).Should().Equal("AAPL", "MSFT");
        result.Coverage.Should().OnlyContain(c => c.Status == HistoricalInstrumentCoverageStatus.Complete);
        result.Coverage!.Single(c => c.Symbol == "TSLA").ProvesNoActivity.Should().BeTrue();
        handler.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task MultiSymbol_CancellationBetweenPages_Propagates()
    {
        using var cancellation = new CancellationTokenSource();
        var handler = new Handler(_ =>
        {
            cancellation.Cancel();
            return Ok("""{"trades":{"SPY":[{"i":1,"p":10,"s":1,"t":"2026-11-05T15:00:00Z"}]},"next_page_token":"next"}""");
        });
        using var sut = CreateSut(handler);

        var act = () => sut.GetHistoricalTradesAsync(new[] { "SPY", "QQQ" }, Start, Start.AddMinutes(1), ct: cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        handler.Requests.Should().ContainSingle();
    }

    // ---------------------------------------------------------------- retained trades

    [Fact]
    public void HistoricalTrade_RetainedBeforeTheIdSourceExisted_ReadsAsUnspecified()
    {
        const string legacy = """
            {"Symbol":"SPY","Timestamp":"2026-11-05T15:00:00+00:00","Exchange":"V","Price":10,"Size":5,
             "TradeId":"0","Source":"alpaca","SequenceNumber":0}
            """;

        var trade = JsonSerializer.Deserialize<HistoricalTrade>(legacy)!;
        var roundTripped = JsonSerializer.Deserialize<HistoricalTrade>(JsonSerializer.Serialize(new HistoricalTrade(
            "SPY", Start, "V", 10m, 5, "retrieval-local:0", TradeIdSource: HistoricalTradeIdSource.RetrievalLocal)))!;

        trade.TradeIdSource.Should().Be(HistoricalTradeIdSource.Unspecified,
            "an older record may hold a placeholder and must not be promoted to a native identity");
        roundTripped.TradeIdSource.Should().Be(HistoricalTradeIdSource.RetrievalLocal);
    }

    // ---------------------------------------------------------------- helpers

    private static string Bar(string session, decimal close)
        => $$"""{"t":"{{session}}T05:00:00Z","o":{{Num(close)}},"h":{{Num(close)}},"l":{{Num(close)}},"c":{{Num(close)}},"v":100}""";

    private static string Num(decimal value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Bars(string? token, params string[] bars)
        => $$"""{"symbol":"AAPL","bars":[{{string.Join(",", bars)}}],"next_page_token":{{(token is null ? "null" : $"\"{token}\"")}}}""";

    private static bool IsContinuation(HttpRequestMessage request)
        => request.RequestUri!.Query.Contains("page_token=", StringComparison.Ordinal);

    private static HttpResponseMessage Ok(string body, HttpStatusCode status = HttpStatusCode.OK) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private static AlpacaHistoricalDataProvider CreateSut(Handler handler) =>
        new(keyId: "synthetic-key", secretKey: "synthetic-secret", rateLimitPerMinute: 60_000, httpClient: new HttpClient(handler));

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(respond(request));
        }
    }
}
