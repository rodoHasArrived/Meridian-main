using System.Net;
using System.Text;
using FluentAssertions;
using Meridian.Application.ProviderRouting;
using Meridian.Contracts.Operations;
using Meridian.Core.Exceptions;
using Meridian.Infrastructure.Adapters.Alpaca;
using Meridian.Infrastructure.Adapters.AlphaVantage;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Polygon;
using Meridian.Infrastructure.Adapters.Tiingo;
using Meridian.Infrastructure.Adapters.TwelveData;
using Meridian.Infrastructure.Contracts;
using Meridian.ProviderSdk;
using Meridian.ProviderSdk.Declarative;
using Meridian.Tests.TestHelpers;
using NSubstitute;

namespace Meridian.Tests.Infrastructure.Providers;

/// <summary>
/// A vendor's refusal of historical data is kept for the connection whose key was used, apart from the
/// error the caller still sees. Each test uses its own connection label because the log is shared.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ProviderHistoricalAccessLogTests
{
    private static readonly DateOnly From = new(2024, 1, 2);
    private static readonly DateOnly To = new(2024, 1, 3);

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, HistoricalAccessRefusal.CredentialsRefused)]
    [InlineData(HttpStatusCode.PaymentRequired, HistoricalAccessRefusal.PlanLimit)]
    [InlineData(HttpStatusCode.Forbidden, HistoricalAccessRefusal.NotPermitted)]
    public async Task ARefusalAfterAnAnswer_KeepsBothTimes_AndTheErrorIsStillRaised(HttpStatusCode status, HistoricalAccessRefusal expected)
    {
        var label = Label("tiingo");
        var next = Json("[]");
        using var handler = new StubHttpMessageHandler(_ => next);
        using var http = new HttpClient(handler);
        using var provider = ProviderRuntimeProvenance.Attach(new TiingoHistoricalDataProvider("token", http), Context(label));

        await provider.GetDailyBarsAsync("AAPL", From, To);
        var answered = ProviderHistoricalAccessLog.Shared.ForConnection(label).Should().ContainSingle().Subject;
        next = Json("{}", status);
        await FluentActions.Awaiting(() => provider.GetDailyBarsAsync("AAPL", From, To)).Should().ThrowAsync<Exception>();

        answered.IsRefused.Should().BeFalse();
        var refused = ProviderHistoricalAccessLog.Shared.ForConnection(label).Should().ContainSingle().Subject;
        refused.Should().BeEquivalentTo(new { Capability = ProviderCapabilityKind.HistoricalBars, Refusal = expected, answered.AnsweredAt, IsRefused = true });

        next = Json("[]");
        await provider.GetDailyBarsAsync("AAPL", From, To);
        ProviderHistoricalAccessLog.Shared.ForConnection(label).Single().IsRefused.Should().BeFalse("the vendor answered again");
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task AnErrorThatIsNotARefusal_IsNotRecorded(HttpStatusCode status)
    {
        var label = Label("tiingo");
        using var handler = new StubHttpMessageHandler(_ => Json("{}", status));
        using var http = new HttpClient(handler);
        using var provider = ProviderRuntimeProvenance.Attach(new TiingoHistoricalDataProvider("token", http), Context(label));

        try
        {
            await provider.GetDailyBarsAsync("AAPL", From, To);
        }
        catch (InvalidOperationException)
        {
        }

        ProviderHistoricalAccessLog.Shared.ForConnection(label).Should().BeEmpty();
    }

    [Fact]
    public async Task TwelveDataRefusalInsideAnHttp200_IsARefusal_NotAnAnswer()
    {
        var label = Label("twelvedata");
        using var handler = new StubHttpMessageHandler(_ => Json("""{"code":403,"status":"error","message":"no"}"""));
        using var http = new HttpClient(handler);
        using var provider = ProviderRuntimeProvenance.Attach(
            new TwelveDataHistoricalDataProvider("key", http, rateLimiterRegistry: TwelveDataTestBudget.Create()), Context(label));

        await FluentActions.Awaiting(() => provider.GetDailyBarsAsync("AAPL", From, To)).Should().ThrowAsync<Exception>();

        ProviderHistoricalAccessLog.Shared.ForConnection(label).Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new { AnsweredAt = (DateTimeOffset?)null, Refusal = HistoricalAccessRefusal.NotPermitted, IsRefused = true });
    }

    [Theory]
    [InlineData("Thank you for using Alpha Vantage! This is a premium endpoint.", true)]
    [InlineData("Thank you for using Alpha Vantage! Our standard API rate limit is 25 requests per day. See premium plans.", false)]
    public async Task AlphaVantage_OnlyAPremiumEndpointMessageIsAPlanLimit(string message, bool refused)
    {
        var label = Label("alphavantage");
        using var handler = new StubHttpMessageHandler(_ => Json($$"""{"Information":"{{message}}"}"""));
        using var http = new HttpClient(handler);
        using var provider = ProviderRuntimeProvenance.Attach(
            new AlphaVantageHistoricalDataProvider("key", http, rateLimiterRegistry: AlphaVantageTestBudget.Create()), Context(label));

        await FluentActions.Awaiting(() => provider.GetAdjustedDailyBarsAsync("AAPL", From, To)).Should().ThrowAsync<Exception>();

        var entries = ProviderHistoricalAccessLog.Shared.ForConnection(label);
        if (refused)
            entries.Should().ContainSingle().Which.Refusal.Should().Be(HistoricalAccessRefusal.PlanLimit);
        else
            entries.Should().BeEmpty("a rate limit passes by itself and is not a lost entitlement");
    }

    [Theory]
    [InlineData("daily bars", ProviderCapabilityKind.HistoricalBars)]
    [InlineData("5m intraday bars", ProviderCapabilityKind.HistoricalBars)]
    [InlineData("history", ProviderCapabilityKind.HistoricalBars)]
    [InlineData("quotes", ProviderCapabilityKind.HistoricalQuotes)]
    [InlineData("trades", ProviderCapabilityKind.HistoricalTrades)]
    [InlineData("availability", null)]
    [InlineData("dividends", null)]
    [InlineData("company profile", null)]
    public void OnlyRequestsForBarsQuotesAndTrades_AreAttributed(string request, ProviderCapabilityKind? expected)
        => ProviderHistoricalAccessLog.CapabilityOf(request).Should().Be(expected);

    [Fact]
    public void AnAdapterWithNoConnection_IsNotRecorded_AndALateEarlierResultDoesNotReplaceALaterOne()
    {
        var log = new ProviderHistoricalAccessLog();
        var label = Label("tiingo");
        var adapter = ProviderRuntimeProvenance.Attach(new object(), Context(label));
        var at = new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.Zero);

        log.Record(new object(), "history", null, at);
        log.Record(adapter, "history", HistoricalAccessRefusal.PlanLimit, at);
        log.Record(adapter, "history", HistoricalAccessRefusal.NotPermitted, at.AddMinutes(-1));
        log.Record(adapter, "history", null, at.AddMinutes(-2));

        log.ForConnection(label).Should().ContainSingle().Which.Should().Be(new HistoricalAccessObservation(
            ProviderCapabilityKind.HistoricalBars, "history", at.AddMinutes(-2), at, HistoricalAccessRefusal.PlanLimit));
    }

    [Theory]
    [InlineData("bars", ProviderCapabilityKind.HistoricalBars)]
    [InlineData("trades", ProviderCapabilityKind.HistoricalTrades)]
    [InlineData("quotes", ProviderCapabilityKind.HistoricalQuotes)]
    public async Task AnIexAnswerDoesNotClearASipRefusal(string route, ProviderCapabilityKind capability)
    {
        var label = Label("alpaca");
        var end = new DateTimeOffset(2024, 1, 3, 15, 1, 0, TimeSpan.Zero);
        await Ask("sip", HttpStatusCode.Forbidden);
        var refusal = ProviderHistoricalAccessLog.Shared.ForConnection(label).Should().ContainSingle().Subject;
        refusal.IsRefused.Should().BeTrue();
        refusal.Refusal.Should().Be(HistoricalAccessRefusal.NotPermitted);

        await Ask("iex", HttpStatusCode.OK);
        var log = ProviderHistoricalAccessLog.Shared.ForConnection(label);
        log.Should().HaveCount(2).And.Contain(refusal);
        var report = ProviderHistoricalAccessVerdict.Describe(capability, log, DateTimeOffset.UtcNow);
        report.Entitlement.Should().Be("VendorRefusedSome");
        report.Reason.Should().Contain("IEX").And.Contain("SIP").And.NotContain("fixture-private");

        await Ask("sip", HttpStatusCode.OK);
        var recovered = ProviderHistoricalAccessLog.Shared.ForConnection(label);
        recovered.Should().HaveCount(2).And.OnlyContain(x => !x.IsRefused);
        recovered.Single(x => x.Request == refusal.Request).RefusedAt.Should().Be(refusal.RefusedAt);

        async Task Ask(string feed, HttpStatusCode status)
        {
            var empty = route == "bars"
                ? """{"symbol":"SPY","bars":[],"next_page_token":null}"""
                : $$"""{"{{route}}":{"SPY":[]},"next_page_token":null}""";
            using var handler = new StubHttpMessageHandler(request =>
            {
                request.RequestUri!.Query.Should().Contain($"feed={feed}");
                return Json(status == HttpStatusCode.OK ? empty : """{"message":"fixture-private"}""", status);
            });
            using var http = new HttpClient(handler);
            using var provider = ProviderRuntimeProvenance.Attach(
                new AlpacaHistoricalDataProvider("key", "secret", feed, httpClient: http), Context(label));
            Func<Task> read = route switch
            {
                "quotes" => () => provider.GetHistoricalQuotesAsync("SPY", end.AddMinutes(-1), end),
                "trades" => () => provider.GetHistoricalTradesAsync("SPY", end.AddMinutes(-1), end),
                _ => () => provider.GetDailyBarsAsync("SPY", From, To)
            };
            if (status == HttpStatusCode.OK)
                await read();
            else
                await read.Should().ThrowAsync<ConnectionException>();
            handler.CallCount.Should().Be(1);
        }
    }

    [Fact]
    public async Task AgedSipAndAnImplicitCutoffCannotClearARecentSipRefusal()
    {
        var label = Label("alpaca");
        var now = DateTimeOffset.UtcNow;
        var status = HttpStatusCode.Forbidden;
        using var handler = new StubHttpMessageHandler(_ =>
            Json("""{"quotes":{"SPY":[]},"next_page_token":null}""", status));
        using var http = new HttpClient(handler);
        using var provider = ProviderRuntimeProvenance.Attach(
            new AlpacaHistoricalDataProvider("key", "secret", feed: "sip", httpClient: http), Context(label));
        var cutoff = now.AddMinutes(-15);
        var older = provider.AccessRequest("quotes", cutoff, now, now);
        var recent = provider.AccessRequest("quotes", cutoff.AddTicks(1), now, now);
        provider.AccessRequest("quotes", cutoff.ToOffset(TimeSpan.FromHours(-5)), now, now).Should().Be(older);
        recent.Should().NotBe(older);
        var implicitEnd = provider.AccessRequest("daily bars", null, now, now);
        implicitEnd.Should().NotBe(provider.AccessRequest("daily bars", cutoff, now, now));
        implicitEnd.Should().NotBe(provider.AccessRequest("daily bars", now, now, now));

        await FluentActions.Awaiting(() => provider.GetHistoricalQuotesAsync("SPY", now.AddMinutes(-8), now.AddMinutes(-7)))
            .Should().ThrowAsync<ConnectionException>();
        status = HttpStatusCode.OK;
        await provider.GetHistoricalQuotesAsync("SPY", now.AddMinutes(-23), now.AddMinutes(-22));
        var log = ProviderHistoricalAccessLog.Shared.ForConnection(label);
        log.Should().HaveCount(2);
        log.Single(x => x.Request == recent).IsRefused.Should().BeTrue();
        log.Single(x => x.Request == older).AnsweredAt.Should().NotBeNull();
        handler.CallCount.Should().Be(2);
    }

    [Theory]
    [InlineData("error")]
    [InlineData("partial")]
    [InlineData("invalid-range")]
    [InlineData("page-two")]
    [InlineData("no-record")]
    public async Task AlpacaDoesNotClaimAccessFromAnUnadmittedResponse(string fault)
    {
        var label = Label("alpaca");
        var calls = 0;
        using var handler = new StubHttpMessageHandler(_ =>
        {
            calls++;
            var response = fault switch
            {
                "no-record" => Json("{}", HttpStatusCode.NotFound),
                "partial" => Json("""{"symbol":"SPY","bars":[],"next_page_token":null}""", HttpStatusCode.PartialContent),
                "invalid-range" => Json("""{"symbol":"SPY","bars":[],"next_page_token":null}"""),
                "page-two" when calls == 1 => Json("""{"symbol":"SPY","bars":[],"next_page_token":"more"}"""),
                _ => Json("""{"message":"fixture-private"}""")
            };
            if (fault == "invalid-range")
                response.Content.Headers.TryAddWithoutValidation("Content-Range", "nonsense").Should().BeTrue();
            return response;
        });
        using var http = new HttpClient(handler);
        using var provider = ProviderRuntimeProvenance.Attach(
            new AlpacaHistoricalDataProvider("key", "secret", httpClient: http), Context(label));
        if (fault == "no-record")
            (await provider.GetDailyBarsAsync("SPY", From, To)).Should().BeEmpty();
        else
            await FluentActions.Awaiting(() => provider.GetDailyBarsAsync("SPY", From, To))
                .Should().ThrowAsync<AlpacaHistoricalAdmissionException>();
        calls.Should().Be(fault == "page-two" ? 2 : 1);
        ProviderHistoricalAccessLog.Shared.ForConnection(label).Should().BeEmpty();
    }

    private const string EmptyPage =
        """{"ticker":"SPY","adjusted":true,"queryCount":0,"resultsCount":0,"status":"OK","results":[]}""";

    [Theory]
    [InlineData("bars", "206")]
    [InlineData("bars", "content-range")]
    [InlineData("trades", "206")]
    [InlineData("trades", "content-range")]
    [InlineData("bars", "invalid-range")]
    public async Task APartialPolygonDocumentIsNeitherCompleteHistoryNorAnAnswer(string route, string fault)
    {
        var label = Label("polygon");
        using var handler = new StubHttpMessageHandler(_ =>
        {
            var response = Json(EmptyPage, fault == "206" ? HttpStatusCode.PartialContent : HttpStatusCode.OK);
            if (fault != "206")
            {
                var range = fault == "content-range" ? "bytes 0-45/120" : "invalid";
                response.Content.Headers.TryAddWithoutValidation("Content-Range", range).Should().BeTrue();
            }
            return response;
        });
        using var http = new HttpClient(handler);
        using var provider = ProviderRuntimeProvenance.Attach(new PolygonHistoricalDataProvider("fixture", http), Context(label));
        var end = new DateTimeOffset(2024, 1, 3, 16, 1, 0, TimeSpan.Zero);
        Func<Task> call = route == "bars" ? () => provider.GetDailyBarsAsync("SPY", From, To)
            : () => provider.GetHistoricalTradesAsync(["SPY"], end.AddMinutes(-1), end);
        var rejection = (await call.Should().ThrowAsync<PolygonRejectedException>()).Which;
        rejection.Code.Should().Be("incomplete-http-page");
        rejection.Status.Should().Be("partial");
        handler.CallCount.Should().Be(1);
        ProviderHistoricalAccessLog.Shared.ForConnection(label).Should().BeEmpty();
    }

    [Theory]
    [InlineData("NOT_AUTHORIZED", true)]
    [InlineData("ERROR", false)]
    [InlineData("UNKNOWN", false)]
    public async Task AnHttp200PolygonErrorIsNotAnAnswer(string status, bool explicitDenial)
    {
        var label = Label("polygon");
        using var handler = new StubHttpMessageHandler(_ => Json(EmptyPage.Replace("\"OK\"", $"\"{status}\"")));
        using var http = new HttpClient(handler);
        using var provider = ProviderRuntimeProvenance.Attach(new PolygonHistoricalDataProvider("fixture", http), Context(label));
        await FluentActions.Awaiting(() => provider.GetDailyBarsAsync("SPY", From, To))
            .Should().ThrowAsync<PolygonRejectedException>();
        var entries = ProviderHistoricalAccessLog.Shared.ForConnection(label);
        if (explicitDenial)
        {
            var refused = entries.Should().ContainSingle().Subject;
            refused.Refusal.Should().Be(HistoricalAccessRefusal.NotPermitted);
            refused.AnsweredAt.Should().BeNull();
        }
        else
            entries.Should().BeEmpty();
        handler.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task PolygonDoesNotUseDailyHistoryAsEvidenceOfIntradayPermission()
    {
        var label = Label("polygon");
        await Ask(false);
        await Ask(true);
        var entries = ProviderHistoricalAccessLog.Shared.ForConnection(label);
        entries.Should().HaveCount(2);
        entries.Single(x => x.Request == "daily bars").AnsweredAt.Should().NotBeNull();
        entries.Single(x => x.Request == "intraday bars").Refusal.Should().Be(HistoricalAccessRefusal.NotPermitted);

        async Task Ask(bool daily)
        {
            using var handler = new StubHttpMessageHandler(_ => Json(EmptyPage, daily ? HttpStatusCode.OK : HttpStatusCode.Forbidden));
            using var http = new HttpClient(handler);
            using var provider = ProviderRuntimeProvenance.Attach(new PolygonHistoricalDataProvider("fixture", http), Context(label));
            if (daily)
                (await provider.GetDailyBarsAsync("SPY", From, To)).Should().BeEmpty();
            else
                await FluentActions.Awaiting(() => provider.GetIntradayBarsAsync("SPY", "1min", From, From))
                    .Should().ThrowAsync<ConnectionException>();
            handler.CallCount.Should().Be(1);
        }
    }

    [Fact]
    public async Task ASlowReceiptWriteCannotOvertakeALaterPolygonRefusal()
    {
        var label = Label("polygon");
        var at = new DateTimeOffset(2026, 12, 7, 15, 0, 0, TimeSpan.Zero);
        var clock = new AccessClock(at);
        var store = Substitute.For<IDeclarativeConnectorEvidenceStore>();
        using var ok = new StubHttpMessageHandler(_ => Json(EmptyPage));
        using var refusal = new StubHttpMessageHandler(_ => Json("{}", HttpStatusCode.Forbidden));
        using var first = new HttpClient(ok);
        using var second = new HttpClient(refusal);
        using var early = ProviderRuntimeProvenance.Attach(
            new PolygonHistoricalDataProvider("fixture", first, timeProvider: clock, evidence: store), Context(label));
        using var late = ProviderRuntimeProvenance.Attach(
            new PolygonHistoricalDataProvider("fixture", second, timeProvider: clock), Context(label));

        // Interleave the second request while the first response is being retained.
        store.AppendReceiptAsync(Arg.Any<DeclarativeAcquisitionReceipt>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                clock.UtcNow = at.AddMinutes(1);
                await FluentActions.Awaiting(() => late.GetDailyBarsAsync("SPY", From, To))
                    .Should().ThrowAsync<ConnectionException>();
                clock.UtcNow = at.AddMinutes(2);
            });
        await early.GetDailyBarsAsync("SPY", From, To);
        ok.CallCount.Should().Be(1);
        refusal.CallCount.Should().Be(1);
        clock.UtcNow.Should().Be(at.AddMinutes(2));
        var item = ProviderHistoricalAccessLog.Shared.ForConnection(label).Should().ContainSingle().Subject;
        item.AnsweredAt.Should().Be(at);
        item.RefusedAt.Should().Be(at.AddMinutes(1));
        item.IsRefused.Should().BeTrue();
    }

    [Theory]
    [InlineData("bars", ProviderCapabilityKind.HistoricalBars)]
    [InlineData("trades", ProviderCapabilityKind.HistoricalTrades)]
    public async Task ADelayedAnswerIsQualifiedInTheAccessReport(string route, ProviderCapabilityKind capability)
    {
        var label = Label("polygon");
        var at = new DateTimeOffset(2026, 12, 7, 15, 0, 0, TimeSpan.Zero);
        var clock = new AccessClock(at);
        foreach (var delayed in new[] { true, false })
        {
            using var handler = new StubHttpMessageHandler(_ => Json(delayed ? EmptyPage.Replace("OK", "DELAYED") : EmptyPage));
            using var http = new HttpClient(handler);
            using var provider = ProviderRuntimeProvenance.Attach(
                new PolygonHistoricalDataProvider("fixture", http, timeProvider: clock), Context(label));
            if (route == "trades")
                await provider.GetHistoricalTradesAsync(["SPY"], at.AddHours(-1), at.AddMinutes(-16));
            else
                await provider.GetDailyBarsAsync("SPY", From, To);
            var entries = ProviderHistoricalAccessLog.Shared.ForConnection(label);
            entries.Should().ContainSingle();
            var report = ProviderHistoricalAccessVerdict.Describe(capability, entries, clock.UtcNow);
            report.Entitlement.Should().Be("VendorAnswered");
            report.LastAnswered.Should().Be(clock.UtcNow);
            report.Reason.Contains("delayed", StringComparison.OrdinalIgnoreCase).Should().Be(delayed);
            clock.UtcNow = clock.UtcNow.AddMinutes(1);
        }
    }

    [Theory]
    [InlineData(-25)]
    [InlineData(1)]
    public void AFreshFeedCannotRefreshAnOlderOrFutureDatedAnswerForAnotherFeed(int offset)
    {
        var at = new DateTimeOffset(2026, 12, 7, 15, 0, 0, TimeSpan.Zero);
        const ProviderCapabilityKind kind = ProviderCapabilityKind.HistoricalQuotes;
        HistoricalAccessObservation[] entries =
        [
            new(kind, "IEX quotes", at.AddHours(offset), null, null),
            new(kind, "SIP quotes", null, at, HistoricalAccessRefusal.NotPermitted)
        ];
        var report = ProviderHistoricalAccessVerdict.Describe(kind, entries, at);
        report.Entitlement.Should().Be("VendorRefusedSome");
        report.Stale.Should().BeTrue();
    }

    private sealed class AccessClock(DateTimeOffset at) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = at;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    [Theory]
    [InlineData("bars", "\"code\":40310000,\"message\":\"fixture-private\"")]
    [InlineData("bars", "\"error\":\"fixture-private\"")]
    [InlineData("trades", "\"message\":\"fixture-private\"")]
    [InlineData("trades", "\"code\":40310000")]
    [InlineData("quotes", "\"error\":\"fixture-private\"")]
    [InlineData("quotes", "\"status\":\"ERROR\"")]
    public async Task AlpacaErrorFieldsInvalidateAnOtherwiseCompleteAnswer(string dataset, string error)
    {
        var label = Label("alpaca");
        var end = new DateTimeOffset(2024, 1, 3, 16, 1, 0, TimeSpan.Zero);
        var records = dataset == "bars" ? "\"symbol\":\"SPY\",\"bars\":[]" : $"\"{dataset}\":{{\"SPY\":[]}}";
        using var handler = new StubHttpMessageHandler(_ => Json($"{{{records},\"next_page_token\":null,{error}}}"));
        using var http = new HttpClient(handler);
        using var provider = ProviderRuntimeProvenance.Attach(
            new AlpacaHistoricalDataProvider("key", "secret", feed: "sip", httpClient: http), Context(label));
        Func<Task> call = dataset switch
        {
            "quotes" => () => provider.GetHistoricalQuotesAsync("SPY", end.AddMinutes(-1), end),
            "trades" => () => provider.GetHistoricalTradesAsync("SPY", end.AddMinutes(-1), end),
            _ => () => provider.GetDailyBarsAsync("SPY", From, To)
        };
        var rejection = (await call.Should().ThrowAsync<AlpacaHistoricalAdmissionException>()).Which;
        rejection.Message.Should().NotContain("fixture-private");
        handler.CallCount.Should().Be(1);
        ProviderHistoricalAccessLog.Shared.ForConnection(label).Should().BeEmpty();
    }

    [Theory]
    [InlineData("bars", "error")]
    [InlineData("trades", "error")]
    [InlineData("bars", "errors")]
    [InlineData("trades", "errors")]
    public async Task PolygonErrorFieldsCannotClearAnExplicitRefusal(string dataset, string field)
    {
        var label = Label("polygon");
        var body = EmptyPage.Insert(1, $"\"{field}\":\"fixture-private\",");
        var end = new DateTimeOffset(2024, 1, 3, 16, 1, 0, TimeSpan.Zero);
        foreach (var status in new[] { HttpStatusCode.Forbidden, HttpStatusCode.OK })
        {
            using var handler = new StubHttpMessageHandler(_ => Json(body, status));
            using var http = new HttpClient(handler);
            using var provider = ProviderRuntimeProvenance.Attach(new PolygonHistoricalDataProvider("fixture", http), Context(label));
            Func<Task> call = dataset == "bars" ? () => provider.GetDailyBarsAsync("SPY", From, To)
                : () => provider.GetHistoricalTradesAsync(["SPY"], end.AddMinutes(-1), end);
            if (status == HttpStatusCode.Forbidden)
                await call.Should().ThrowAsync<ConnectionException>();
            else
            {
                var rejection = (await call.Should().ThrowAsync<PolygonRejectedException>()).Which;
                rejection.Message.Should().NotContain("fixture-private");
            }
            handler.CallCount.Should().Be(1);
        }
        var entry = ProviderHistoricalAccessLog.Shared.ForConnection(label).Should().ContainSingle().Subject;
        entry.IsRefused.Should().BeTrue();
        entry.AnsweredAt.Should().BeNull();
    }

    [Theory]
    [InlineData("trades", true)]
    [InlineData("trades", false)]
    [InlineData("bars", true)]
    [InlineData("bars", false)]
    public async Task ARequestCrossingTheSipBoundaryCannotRecoverARecentRefusal(string route, bool beforeDispatch)
    {
        var label = Label("alpaca");
        var end = new DateTimeOffset(2026, 12, 8, 5, 0, 0, TimeSpan.Zero).AddTicks(-1);
        var day = new DateOnly(2026, 12, 7);
        var start = end.AddMinutes(15).AddSeconds(-1);
        var clock = new AccessClock(start);
        var next = start.AddSeconds(2);
        var empty = route == "trades" ? """{"trades":{"SPY":[]},"next_page_token":null}"""
            : """{"symbol":"SPY","bars":[],"next_page_token":null}""";
        await Ask(refuse: true);
        var refused = ProviderHistoricalAccessLog.Shared.ForConnection(label).Should().ContainSingle().Subject;
        refused.IsRefused.Should().BeTrue();
        refused.Request.Should().Contain("within");
        await Ask(refuse: false);
        var entries = ProviderHistoricalAccessLog.Shared.ForConnection(label);
        entries.Should().HaveCount(2).And.Contain(refused);
        var answer = entries.Single(x => !x.IsRefused);
        answer.AnsweredAt.Should().Be(next);
        answer.Request.Should().Contain(beforeDispatch ? "at least" : "crossed");

        async Task Ask(bool refuse)
        {
            using var handler = new StubHttpMessageHandler(_ =>
            {
                if (!refuse && !beforeDispatch)
                    clock.UtcNow = next;
                return refuse ? Json("{}", HttpStatusCode.Forbidden) : Json(empty);
            });
            using var http = new HttpClient(handler);
            using var provider = ProviderRuntimeProvenance.Attach(
                new AlpacaHistoricalDataProvider("key", "secret", "sip", "all", 5, 200, http, null, clock), Context(label));
            using var queue = new HistoricalBackfillRequestScope(_ =>
            {
                if (!refuse && beforeDispatch)
                    clock.UtcNow = next;
                return 0;
            }, (_, _) => Task.CompletedTask, _ => { }, _ => { }, (_, _, _) => { }, retryRateLimited: false);
            Func<Task> read = route == "trades" ? () => provider.GetHistoricalTradesAsync("SPY", end.AddMinutes(-1), end)
                : () => provider.GetDailyBarsAsync("SPY", day, day);
            if (refuse)
                await read.Should().ThrowAsync<ConnectionException>();
            else
                await read();
            handler.CallCount.Should().Be(1);
        }
    }

    [Fact]
    public async Task AThrottleCallbackCannotMoveASipRefusalAcrossTheBoundary()
    {
        var label = Label("alpaca");
        var at = new DateTimeOffset(2026, 12, 8, 15, 14, 59, TimeSpan.Zero);
        var end = at.AddSeconds(1).AddMinutes(-15);
        var clock = new AccessClock(at);
        using var handler = new StubHttpMessageHandler(_ =>
        {
            var denial = Json("{}", HttpStatusCode.Forbidden);
            denial.Headers.RetryAfter = new(TimeSpan.FromSeconds(5));
            return denial;
        });
        using var http = new HttpClient(handler);
        using var provider = ProviderRuntimeProvenance.Attach(
            new AlpacaHistoricalDataProvider("key", "secret", "sip", "all", 5, 200, http, null, clock), Context(label));
        using var scope = new HistoricalBackfillRequestScope(_ => 0, (_, _) => Task.CompletedTask, _ => { }, _ => { },
            (_, reason, _) =>
            {
                if (reason == "provider-backoff")
                    clock.UtcNow = at.AddSeconds(2);
            }, retryRateLimited: false);
        await FluentActions.Awaiting(() => provider.GetHistoricalQuotesAsync("SPY", end.AddMinutes(-1), end))
            .Should().ThrowAsync<ConnectionException>();
        clock.UtcNow.Should().Be(at.AddSeconds(2));
        handler.CallCount.Should().Be(1);
        var denied = ProviderHistoricalAccessLog.Shared.ForConnection(label).Should().ContainSingle().Subject;
        denied.RefusedAt.Should().Be(at);
        denied.Request.Should().Contain("within");
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task AResponseOverTheSizeLimitCannotRepeatTheLookupOrHideARefusal(HttpStatusCode status)
    {
        var label = Label("polygon");
        using var handler = new StubHttpMessageHandler(_ =>
        {
            var response = Json(EmptyPage, status);
            response.Content.Headers.ContentLength = 16 * 1024 * 1024 + 1;
            return response;
        });
        using var http = new HttpClient(handler);
        using var provider = ProviderRuntimeProvenance.Attach(new PolygonHistoricalDataProvider("fixture", http), Context(label));
        Func<Task> read = () => provider.GetDailyBarsAsync("SPY", From, To);
        if (status == HttpStatusCode.OK)
        {
            await read.Should().ThrowAsync<DataProviderException>();
            ProviderHistoricalAccessLog.Shared.ForConnection(label).Should().BeEmpty();
        }
        else
        {
            await read.Should().ThrowAsync<ConnectionException>();
            ProviderHistoricalAccessLog.Shared.ForConnection(label).Should().ContainSingle().Which.IsRefused.Should().BeTrue();
        }
        handler.CallCount.Should().Be(1);
    }

    private static string Label(string family) => ProviderProvenanceLabels.ConnectionId(family, "tenant-a", Guid.NewGuid().ToString("N"));

    private static ICredentialContext Context(string label)
    {
        var context = Substitute.For<ICredentialContext>();
        context.ProvenanceConnectionId.Returns(label);
        return context;
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}
