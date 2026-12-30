using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Exceptions;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.Core.SymbolResolution;
using Meridian.Infrastructure.Adapters.Polygon;
using NSubstitute;
using Meridian.ProviderSdk;
using Meridian.ProviderSdk.Declarative;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed class PolygonHistoricalPaginationTests
{
    private static readonly DateOnly From = new(2026, 1, 2);
    private static readonly DateOnly To = new(2026, 1, 5);
    private const string NextPage = "?cursor=second";
    private const string ApiKey = "test+key&value";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SplitAdjustedResponse_CannotBeConvertedToRawOrDividendAdjustedPrices(bool intraday)
    {
        using var handler = new SequenceHandler(null, Page(
            [new { o = 50, h = 55, l = 45, c = 50, v = 2000, t = Timestamp(1) }], adjusted: true));
        using var http = new HttpClient(handler);
        using var provider = new PolygonHistoricalDataProvider(ApiKey, http);

        var bars = intraday
            ? await provider.GetIntradayBarsAsync("AAPL", "1min", From, From)
            : await provider.GetAdjustedDailyBarsAsync("AAPL", From, From);

        var bar = bars.Should().ContainSingle().Subject;
        bar.PriceBasis.Should().Be(HistoricalPriceBasis.SplitAdjusted);
        bar.AdjustedPriceBasis.Should().Be(HistoricalPriceBasis.SplitAdjusted);
        bar.ToHistoricalBar().Close.Should().Be(50m);
        bar.ToHistoricalBar(HistoricalPriceBasis.SplitAdjusted).PriceBasis.Should().Be(HistoricalPriceBasis.SplitAdjusted);
        var raw = () => bar.ToHistoricalBar(preferAdjusted: false);
        raw.Should().Throw<InvalidOperationException>();
        var fullyAdjusted = () => bar.ToHistoricalBar(HistoricalPriceBasis.FullyAdjusted);
        fullyAdjusted.Should().Throw<InvalidOperationException>();
        handler.Requests.Single().Query.Should().Contain("adjusted=true");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContradictoryAdjustmentOnContinuation_RefusesTheWholeHistory(bool intraday)
    {
        var clock = new AdvancingClock();
        using var handler = new SequenceHandler(clock,
            Page([Aggregate(Timestamp(1))], NextPage, adjusted: true),
            Page([Aggregate(Timestamp(2))], adjusted: false));
        using var http = new HttpClient(handler);
        using var provider = new PolygonHistoricalDataProvider(ApiKey, http, timeProvider: clock);

        Func<Task> fetch = intraday
            ? async () => { await provider.GetIntradayBarsAsync("AAPL", "1min", From, To); }
        : async () => { await provider.GetAdjustedDailyBarsAsync("AAPL", From, To); };

        await fetch.Should().ThrowAsync<DataProviderException>().WithMessage("*unadjusted*adjusted request*");
        handler.Requests.Should().HaveCount(2);
    }

    [Theory]
    [InlineData("daily")]
    [InlineData("intraday")]
    [InlineData("splits")]
    [InlineData("dividends")]
    public async Task OverlappingPages_ReturnEveryDistinctResultInOrder(string kind)
    {
        var clock = new AdvancingClock();
        using var handler = new SequenceHandler(clock,
            Page([Row(kind, 2), Row(kind, 1)], NextPage),
            Page([Row(kind, 2), Row(kind, 3)]));
        using var http = new HttpClient(handler);
        using var provider = new PolygonHistoricalDataProvider(ApiKey, http, timeProvider: clock);

        var identities = await FetchIdentitiesAsync(provider, kind);

        identities.Should().Equal(1L, 2L, 3L);
        handler.Requests.Should().HaveCount(2);
        handler.Requests.Should().AllSatisfy(uri =>
            uri.Query.Should().Contain("apiKey=test%2Bkey%26value"));
        handler.Requests[1].Query.Should().Contain("cursor=second");
        provider.GetRateLimitInfo().RequestsMade.Should().Be(2, "each page consumes a request slot");
    }

    [Fact]
    public async Task IntradayPages_PreserveDifferentBarsWithinOneSessionAndFilterRequestedDates()
    {
        var clock = new AdvancingClock();
        var first = Timestamp(1);
        using var handler = new SequenceHandler(clock,
            Page([Aggregate(first - 86_400_000), Aggregate(first + 60_000)], NextPage),
            Page([Aggregate(first + 60_000), Aggregate(first), Aggregate(first + 120_000), Aggregate(Timestamp(5))]));
        using var http = new HttpClient(handler);
        using var provider = new PolygonHistoricalDataProvider(ApiKey, http, timeProvider: clock);

        var bars = await provider.GetIntradayBarsAsync("AAPL", "1min", From, From);

        bars.Select(bar => bar.SequenceNumber).Should().Equal(first, first + 60_000, first + 120_000);
        bars.Should().OnlyContain(bar => bar.SessionDate == From);
    }

    [Theory]
    [InlineData("splits")]
    [InlineData("dividends")]
    public async Task CorporateActions_DeduplicateByProviderIdAndPreserveDistinctEqualValuedActions(string kind)
    {
        object Action(string id, int value) => kind == "splits"
            ? new { id, execution_date = "2026-01-02", split_from = 1, split_to = value }
            : new { id, ex_dividend_date = "2026-01-02", cash_amount = value, currency = "USD" };
        var clock = new AdvancingClock();
        using var handler = new SequenceHandler(clock,
            Page([Action("first-action", 2)], NextPage),
            Page([Action("first-action", 3), Action("second-action", 2)]));
        using var http = new HttpClient(handler);
        using var provider = new PolygonHistoricalDataProvider(ApiKey, http, timeProvider: clock);

        if (kind == "splits")
        {
            var actions = await provider.GetSplitsAsync("AAPL");
            actions.Select(action => action.SplitTo).Should().Equal(2m, 2m);
        }
        else
        {
            var actions = await provider.GetDividendsAsync("AAPL");
            actions.Select(action => action.Amount).Should().Equal(2m, 2m);
        }
    }

    [Theory]
    [InlineData("daily")]
    [InlineData("intraday")]
    [InlineData("splits")]
    [InlineData("dividends")]
    public async Task EmptyIntermediatePage_StillFollowsContinuation(string kind)
    {
        var clock = new AdvancingClock();
        using var handler = new SequenceHandler(clock, Page([], NextPage), Page([Row(kind, 1)]));
        using var http = new HttpClient(handler);
        using var provider = new PolygonHistoricalDataProvider(ApiKey, http, timeProvider: clock);

        (await FetchIdentitiesAsync(provider, kind)).Should().Equal(1L);
        handler.Requests.Should().HaveCount(2);
    }

    [Theory]
    [InlineData("daily")]
    [InlineData("intraday")]
    [InlineData("splits")]
    [InlineData("dividends")]
    public async Task RepeatedCursor_FailsWithoutFetchingItAgainOrReturningPartialData(string kind)
    {
        var clock = new AdvancingClock();
        using var handler = new SequenceHandler(clock,
            Page([Row(kind, 1)], NextPage + "&limit=2"),
            Page([Row(kind, 2)], "?apiKey=stale&limit=2&cursor=second"));
        using var http = new HttpClient(handler);
        using var provider = new PolygonHistoricalDataProvider(ApiKey, http, timeProvider: clock);

        Func<Task> act = () => FetchIdentitiesAsync(provider, kind);

        await act.Should().ThrowAsync<DataProviderException>().WithMessage("*repeated*cursor*incomplete*");
        handler.Requests.Should().HaveCount(2);
    }

    [Theory]
    [InlineData("daily")]
    [InlineData("intraday")]
    [InlineData("splits")]
    [InlineData("dividends")]
    public async Task CancellationWhileWaitingForNextPage_PropagatesWithoutSendingIt(string kind)
    {
        using var cancellation = new CancellationTokenSource();
        using var handler = new SequenceHandler(null, Page([Row(kind, 1)], NextPage))
        {
            OnRequest = () => cancellation.CancelAfter(TimeSpan.FromMilliseconds(50))
        };
        using var http = new HttpClient(handler);
        using var provider = new PolygonHistoricalDataProvider(ApiKey, http);

        Func<Task> act = () => FetchIdentitiesAsync(provider, kind, cancellation.Token).WaitAsync(TimeSpan.FromSeconds(5));

        await act.Should().ThrowAsync<OperationCanceledException>();
        handler.Requests.Should().ContainSingle();
    }

    [Theory]
    [InlineData("daily", HttpStatusCode.InternalServerError)]
    [InlineData("intraday", HttpStatusCode.NotFound)]
    [InlineData("splits", HttpStatusCode.Unauthorized)]
    [InlineData("dividends", HttpStatusCode.TooManyRequests)]
    public async Task SecondPageHttpFailure_PropagatesTypedFailure(string kind, HttpStatusCode status)
    {
        var clock = new AdvancingClock();
        var expectedAttempts = status == HttpStatusCode.InternalServerError ? 5 : 2;
        var responses = new[] { Page([Row(kind, 1)], NextPage) }
            .Concat(Enumerable.Range(1, expectedAttempts - 1).Select(_ => Response("{}", status)))
            .ToArray();
        using var handler = new SequenceHandler(clock, responses);
        using var http = new HttpClient(handler);
        using var provider = new PolygonHistoricalDataProvider(ApiKey, http, timeProvider: clock);

        Func<Task> act = () => FetchIdentitiesAsync(provider, kind);

        if (status == HttpStatusCode.Unauthorized)
            await act.Should().ThrowAsync<ConnectionException>();
        else if (status == HttpStatusCode.TooManyRequests)
            await act.Should().ThrowAsync<RateLimitException>();
        else
            await act.Should().ThrowAsync<DataProviderException>();
        handler.Requests.Should().HaveCount(expectedAttempts,
            "a retryable continuation failure gets four attempts after the successful first page");
        handler.Requests.Skip(1).Should().AllSatisfy(uri => uri.Query.Should().Contain("cursor=second"));
    }

    [Theory]
    [InlineData("daily", "{\"status\":\"ERROR\",\"error\":\"request failed\"}")]
    [InlineData("intraday", "{\"status\":\"OK\",\"resultsCount\":4}")]
    [InlineData("splits", "{\"status\":\"OK\"}")]
    [InlineData("dividends", "{}")]
    public async Task SecondPageWithoutSuccessfulCoverageEvidence_Throws(string kind, string json)
    {
        var clock = new AdvancingClock();
        using var handler = new SequenceHandler(clock, Page([Row(kind, 1)], NextPage), Response(json));
        using var http = new HttpClient(handler);
        using var provider = new PolygonHistoricalDataProvider(ApiKey, http, timeProvider: clock);

        Func<Task> act = () => FetchIdentitiesAsync(provider, kind);

        await act.Should().ThrowAsync<DataProviderException>();
    }

    [Theory]
    [InlineData("https://untrusted.example/page?cursor=second")]
    [InlineData("http://api.polygon.io/page?cursor=second")]
    public async Task UntrustedContinuation_FailsBeforeSendingCredentials(string continuation)
    {
        var clock = new AdvancingClock();
        using var handler = new SequenceHandler(clock, Page([Row("daily", 1)], continuation));
        using var http = new HttpClient(handler);
        using var provider = new PolygonHistoricalDataProvider(ApiKey, http, timeProvider: clock);

        Func<Task> act = () => provider.GetAdjustedDailyBarsAsync("AAPL", From, To);

        await act.Should().ThrowAsync<InvalidOperationException>();
        handler.Requests.Should().ContainSingle();
    }

    [Theory]
    [InlineData("7min")]
    [InlineData("1day")]
    [InlineData("15seconds")]
    [InlineData("")]
    public async Task UnsupportedInterval_DoesNotRequestDailyData(string interval)
    {
        using var handler = new SequenceHandler(null);
        using var http = new HttpClient(handler);
        using var provider = new PolygonHistoricalDataProvider(ApiKey, http);
        Func<Task> fetch = () => provider.GetIntradayBarsAsync("AAPL", interval, From, To);
        await fetch.Should().ThrowAsync<ArgumentException>();
        handler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("2026-03-06T05:00:00Z", "2026-03-06")]
    [InlineData("2026-03-09T04:00:00Z", "2026-03-09")]
    [InlineData("2026-12-04T05:00:00Z", "2026-12-04")]
    [InlineData("2026-12-07T02:00:00Z", "2026-12-07")]
    [InlineData("2027-03-15T01:00:00Z", "2027-03-15")]
    public async Task DailyWindows_UseEasternRulesAtSessionDate(string utc, string day)
    {
        var start = DateTimeOffset.Parse(utc, System.Globalization.CultureInfo.InvariantCulture);
        var date = DateOnly.Parse(day, System.Globalization.CultureInfo.InvariantCulture);
        using var handler = new SequenceHandler(null, Page([Aggregate(start.ToUnixTimeMilliseconds())]));
        using var http = new HttpClient(handler);
        using var provider = new PolygonHistoricalDataProvider(ApiKey, http);
        var bars = await provider.GetAdjustedDailyBarsAsync("AAPL", date, date);
        handler.Requests.Single().AbsolutePath.Should().EndWith($"/{day}/{day}");
        bars.Single().SessionDate.Should().Be(date);
        bars.Single().AggregateWindow!.StartUtc.Should().Be(start);
    }

    [Theory]
    [InlineData("2026-12-07T02:00:00Z", "2026-12-07", "overnight")]
    [InlineData("2026-12-08T00:30:00Z", "2026-12-07", "after-hours")]
    [InlineData("2026-03-06T14:30:00Z", "2026-03-06", "regular")]
    [InlineData("2026-03-09T13:30:00Z", "2026-03-09", "regular")]
    public async Task IntradayWindow_PreservesGranularityAndSession(string utc, string day, string session)
    {
        var instant = DateTimeOffset.Parse(utc, System.Globalization.CultureInfo.InvariantCulture);
        var date = DateOnly.Parse(day, System.Globalization.CultureInfo.InvariantCulture);
        using var handler = new SequenceHandler(null, Response(JsonSerializer.Serialize(new
        {
            ticker = "AAPL",
            status = "DELAYED",
            adjusted = true,
            queryCount = 5,
            resultsCount = 1,
            results = new[] { Aggregate(instant.ToUnixTimeMilliseconds()) }
        })));
        using var http = new HttpClient(handler);
        using var provider = new PolygonHistoricalDataProvider(ApiKey, http);
        var result = await provider.AcquireIntradayBarsAsync("AAPL", "5m", date, date);
        result.Bars.Single().AggregateWindow.Should().Be(new HistoricalAggregateWindow(
            instant, "5m", TimeSpan.FromMinutes(5), session, true));
        result.Attestation.AggregatePages!.Single().Window.Should().Be("5/minute");
        result.Attestation.AggregatePages!.Single().QueryCount.Should().Be(5);
        result.Attestation.Evidence.Should().Be(HistoricalEvidenceRetention.NotRetained);
    }

    [Theory]
    [InlineData("")]
    [InlineData(", \"v\":null")]
    [InlineData(", \"v\":-1")]
    [InlineData(", \"v\":0.125")]
    [InlineData(", \"v\":1e-40")]
    [InlineData(", \"v\":9223372036854775808")]
    public async Task UnrepresentableVolume_RefusesAcquisition(string volume)
    {
        var row = $$"""{"o":24,"h":26,"l":23,"c":25,"t":{{Timestamp(1)}}{{volume}}}""";
        using var handler = new SequenceHandler(null, Page([JsonSerializer.Deserialize<object>(row)!]));
        using var http = new HttpClient(handler);
        using var provider = new PolygonHistoricalDataProvider(ApiKey, http);
        Func<Task> fetch = () => provider.GetDailyBarsAsync("AAPL", From, To);
        await fetch.Should().ThrowAsync<DataProviderException>();
    }

    [Fact]
    public async Task DatedTickerChange_UsesBothNativeWindowsAndPreservesExplicitZero()
    {
        var clock = new AdvancingClock();
        using var handler = new SequenceHandler(clock,
            Response(JsonSerializer.Serialize(new
            {
                ticker = "OLD",
                status = "OK",
                adjusted = true,
                resultsCount = 1,
                queryCount = 1,
                results = new[] { new { o = 24, h = 26, l = 23, c = 25, v = 0.00m, t = Timestamp(1) } }
            })), Page([Aggregate(Timestamp(2))]));
        using var http = new HttpClient(handler);
        using var provider = new PolygonHistoricalDataProvider(ApiKey, http, timeProvider: clock, windowSource: new Windows(From));
        var resolver = Substitute.For<ISymbolResolver>();
        resolver.MapSymbolAsync("AAPL", "input", "polygon", Arg.Any<CancellationToken>()).Returns("CURRENT");
        using var composite = new CompositeHistoricalDataProvider([provider], resolver, ownsProviders: false);
        HistoricalAcquisitionAttestation? evidence = null;
        var bars = await composite.GetDailyBarsAsync("AAPL", From, To, null, default,
            observeAcquisition: value => evidence = value);
        bars.Should().HaveCount(2).And.OnlyContain(b => b.Symbol == "AAPL");
        bars.First().Volume.Should().Be(0);
        evidence!.AggregatePages!.Select(p => p.NativeTicker).Should().Equal("OLD", "AAPL");
        handler.Requests[0].AbsolutePath.Should().Contain("/OLD/range/1/day/2026-01-02/2026-01-02");
    }

    [Fact]
    public async Task IntradayTickerChange_IncludesEachPriorEveningAndExcludesNextSession()
    {
        var first = new DateOnly(2026, 12, 7);
        var second = first.AddDays(1);
        var clock = new AdvancingClock();
        using var handler = new EasternDateHandler(clock);
        using var http = new HttpClient(handler);
        using var provider = new PolygonHistoricalDataProvider(ApiKey, http, timeProvider: clock, windowSource: new Windows(first));

        var result = await provider.AcquireIntradayBarsAsync("AAPL", "5m", first, second);

        handler.Paths.Should().Equal(
            "/v2/aggs/ticker/OLD/range/5/minute/2026-12-07/2026-12-07",
            "/v2/aggs/ticker/AAPL/range/5/minute/2026-12-08/2026-12-08");
        result.Bars.Select(b => b.SessionDate).Should().Equal(first, second);
        result.Bars.Select(b => b.AggregateWindow!.StartUtc).Should().Equal(
            new DateTimeOffset(2026, 12, 7, 2, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 8, 2, 0, 0, TimeSpan.Zero));
        result.Attestation.AggregatePages!.Select(p => p.From).Should().Equal(first, second);
        result.Attestation.Completeness.Should().Be(HistoricalAcquisitionCompleteness.Complete);
    }

    private sealed class EasternDateHandler(AdvancingClock clock) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = request.RequestUri!.AbsolutePath;
            Paths.Add(path);
            var parts = path.Split('/');
            var from = DateOnly.ParseExact(parts[^2], "yyyy-MM-dd", CultureInfo.InvariantCulture);
            var to = DateOnly.ParseExact(parts[^1], "yyyy-MM-dd", CultureInfo.InvariantCulture);
            // Each requested trade date starts on the previous evening at 21:00 EST.
            var results = Enumerable.Range(0, to.DayNumber - from.DayNumber + 1)
                .Select(i => new DateTimeOffset(from.AddDays(i - 1).ToDateTime(new TimeOnly(21, 0)), TimeSpan.FromHours(-5)))
                .Select(t => Aggregate(t.ToUnixTimeMilliseconds())).ToArray();
            clock.Advance();
            return Task.FromResult(Page(results, ticker: parts[4]));
        }
    }

    private sealed class Windows(DateOnly lastOldSession) : IDeclarativeInstrumentWindowSource
    {
        public string Name => "security-master";
        public Task<IReadOnlyList<DeclarativeInstrumentWindow>> GetWindowsAsync(
            string canonicalSymbol, IReadOnlyCollection<string> providerKeys, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<DeclarativeInstrumentWindow>>(
                [new("AAPL", "OLD", null, lastOldSession), new("AAPL", "AAPL", lastOldSession.AddDays(1), null)]);
    }

    [Theory]
    [InlineData("wrong-ticker")]
    [InlineData("conflicting-close")]
    [InlineData("wrong-window")]
    [InlineData("budget")]
    public async Task IntradayContinuation_RefusesIncompleteOrConflictingObservations(string fault)
    {
        var clock = new AdvancingClock();
        var next = fault switch
        {
            "wrong-window" => "https://api.polygon.io/v2/aggs/ticker/AAPL/range/1/day/2026-01-02/2026-01-05?cursor=2",
            "budget" => "?cursor=" + new string('x', 8192),
            _ => NextPage
        };
        using var handler = new SequenceHandler(clock, Page([Aggregate(Timestamp(1))], next),
            Response(JsonSerializer.Serialize(new
            {
                ticker = fault == "wrong-ticker" ? "MSFT" : "AAPL",
                adjusted = true,
                status = "OK",
                queryCount = 1,
                resultsCount = 1,
                results = new[] { new { o = 100, h = 105, l = 95, c = 101, v = 1000, t = Timestamp(1) } }
            })));
        using var http = new HttpClient(handler);
        using var provider = new PolygonHistoricalDataProvider(ApiKey, http, timeProvider: clock);
        Func<Task> fetch = () => provider.GetIntradayBarsAsync("AAPL", "1m", From, To);
        await fetch.Should().ThrowAsync<DataProviderException>();
        handler.Requests.Should().HaveCount(fault is "budget" or "wrong-window" ? 1 : 2);
    }

    [Fact]
    public async Task EndlessFreshCursors_StopAtPageBudgetWithoutAdmittingPrefix()
    {
        var clock = new AdvancingClock();
        var pages = Enumerable.Range(1, 64).Select(i => Page([Aggregate(Timestamp(1))], $"?cursor={i}")).ToArray();
        using var handler = new SequenceHandler(clock, pages);
        using var http = new HttpClient(handler);
        using var provider = new PolygonHistoricalDataProvider(ApiKey, http, timeProvider: clock);
        Func<Task> fetch = () => provider.GetDailyBarsAsync("AAPL", From, To).WaitAsync(TimeSpan.FromSeconds(5));
        await fetch.Should().ThrowAsync<DataProviderException>().WithMessage("*pagination-budget*");
        handler.Requests.Should().HaveCount(64);
    }

    [Theory]
    [InlineData("2026-12-07T05:00:00Z")]
    [InlineData("2026-12-04T02:00:00Z")]
    public async Task DailyTimestampFromWrongConvention_IsNotAnEmptySession(string utc)
    {
        var timestamp = DateTimeOffset.Parse(utc, System.Globalization.CultureInfo.InvariantCulture);
        using var handler = new SequenceHandler(null, Page([Aggregate(timestamp.ToUnixTimeMilliseconds())]));
        using var http = new HttpClient(handler);
        using var provider = new PolygonHistoricalDataProvider(ApiKey, http);
        Func<Task> fetch = () => provider.GetDailyBarsAsync("AAPL", new(2026, 12, 3), new(2026, 12, 8));
        await fetch.Should().ThrowAsync<DataProviderException>().WithMessage("*invalid-window-start*");
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("{")]
    [InlineData("""{"ticker":"AAPL","adjusted":true,"queryCount":0,"status":"OK","results":[]}""")]
    [InlineData("""{"ticker":"AAPL","adjusted":true,"resultsCount":0,"status":"OK"}""")]
    [InlineData("""{"ticker":"AAPL","adjusted":true,"resultsCount":0,"queryCount":50000,"status":"OK"}""")]
    [InlineData("""{"ticker":"AAPL","adjusted":true,"resultsCount":0,"queryCount":0,"status":"ERROR"}""")]
    public async Task UnprovenEmptyResponse_DoesNotCertifyAbsence(string json)
    {
        using var handler = new SequenceHandler(null, Response(json));
        using var http = new HttpClient(handler);
        using var provider = new PolygonHistoricalDataProvider(ApiKey, http);
        Func<Task> fetch = () => provider.GetDailyBarsAsync("AAPL", From, To);
        await fetch.Should().ThrowAsync<DataProviderException>();
    }

    private static async Task<IReadOnlyList<long>> FetchIdentitiesAsync(
        PolygonHistoricalDataProvider provider, string kind, CancellationToken ct = default)
        => kind switch
        {
            "daily" => (await provider.GetAdjustedDailyBarsAsync("AAPL", From, To, ct))
                .Select(bar => (long)(bar.SessionDate.DayNumber - From.DayNumber + 1)).ToList(),
            "intraday" => (await provider.GetIntradayBarsAsync("AAPL", "1min", From, To, ct))
                .Select(bar => (bar.SequenceNumber - Timestamp(1)) / 86_400_000 + 1).ToList(),
            "splits" => (await provider.GetSplitsAsync("AAPL", ct))
                .Select(split => (long)(split.ExDate.DayNumber - From.DayNumber + 1)).ToList(),
            "dividends" => (await provider.GetDividendsAsync("AAPL", ct))
                .Select(dividend => (long)(dividend.ExDate.DayNumber - From.DayNumber + 1)).ToList(),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

    private static object Row(string kind, int day)
        => kind switch
        {
            "daily" or "intraday" => Aggregate(Timestamp(day)),
            "splits" => new { execution_date = From.AddDays(day - 1).ToString("yyyy-MM-dd"), split_from = 1, split_to = day + 1 },
            "dividends" => new { ex_dividend_date = From.AddDays(day - 1).ToString("yyyy-MM-dd"), cash_amount = day, currency = "USD" },
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

    private static object Aggregate(long timestamp) => new { o = 100, h = 105, l = 95, c = 102, v = 1000, t = timestamp };

    [Theory]
    [InlineData("2026-12-04T05:00:00Z", false)]
    [InlineData("2026-12-07T02:00:00Z", true)]
    public async Task DailyBars_RetainBothMeasurementsAcrossTradingDateTransition(string utc, bool overnight)
    {
        var start = DateTimeOffset.Parse(utc, CultureInfo.InvariantCulture);
        var date = DateOnly.FromDateTime(start.UtcDateTime);
        var row = new { o = 25, h = 26, l = 24, c = 25.1m, v = 1500, t = start.ToUnixTimeMilliseconds(), vw = 25.02217m, n = 18 };
        using var http = new HttpClient(new SequenceHandler(null, Page([row])));
        using var provider = new PolygonHistoricalDataProvider(ApiKey, http);
        var window = (await provider.GetDailyBarsAsync("AAPL", date, date)).Single().AggregateWindow!;
        window.Vwap.Should().Be(25.02217m);
        window.TradeCount.Should().Be(18);
        window.VolumeSession.Should().Be(overnight ? "full" : null);
        window.VwapSession.Should().Be(overnight ? "regular" : null);
    }

    private static long Timestamp(int day)
        => new DateTimeOffset(From.AddDays(day - 1).ToDateTime(new TimeOnly(5, 0)), TimeSpan.Zero).ToUnixTimeMilliseconds();

    private static HttpResponseMessage Page(object[] results, string? next = null, bool? adjusted = true, string ticker = "AAPL")
        => Response(JsonSerializer.Serialize(new { ticker, status = "OK", queryCount = results.Length, resultsCount = results.Length, results, next_url = next, adjusted }));

    private static HttpResponseMessage Response(string json, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class AdvancingClock : TimeProvider
    {
        private DateTimeOffset _utcNow = new(2026, 1, 6, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance() => _utcNow += TimeSpan.FromSeconds(13);
    }

    private sealed class SequenceHandler(AdvancingClock? clock, params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];
        public Action? OnRequest { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request.RequestUri!);
            OnRequest?.Invoke();
            clock?.Advance();
            return Task.FromResult(responses[Requests.Count - 1]);
        }
    }
}
