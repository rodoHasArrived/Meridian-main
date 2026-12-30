using System.Net;
using System.Net.Http.Headers;
using System.Text;
using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Exceptions;
using Meridian.Infrastructure.Adapters.Tiingo;
using Meridian.Tests.TestHelpers;

namespace Meridian.Tests.Infrastructure.Providers;

/// <summary>
/// Provider-specific Tiingo tests for EOD adjusted bars, token routing, and rate-limit handling.
/// </summary>
[Trait("Category", "Unit")]
public sealed class TiingoHistoricalDataProviderTests
{
    private const string ApiToken = "test-tiingo-token";

    [Fact]
    public async Task CashDividendHistory_PreservesSeparateRawAndAdjustedCandles()
    {
        const string response = """
            [
              {"date":"2024-01-02T00:00:00Z","open":100,"high":110,"low":90,"close":100,"volume":1000,
               "adjOpen":99,"adjHigh":108.9,"adjLow":89.1,"adjClose":99,"adjVolume":1000,"splitFactor":1,"divCash":0},
              {"date":"2024-01-03T00:00:00Z","open":99,"high":100,"low":98,"close":99,"volume":1000,
               "adjOpen":99,"adjHigh":100,"adjLow":98,"adjClose":99,"adjVolume":1000,"splitFactor":1,"divCash":1}
            ]
            """;
        using var handler = new StubHttpMessageHandler(_ => JsonResponse(response));
        using var http = new HttpClient(handler);
        using var provider = new TiingoHistoricalDataProvider(ApiToken, http);

        var bars = await provider.GetAdjustedDailyBarsAsync("AAPL", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 3));

        bars.Should().HaveCount(2);
        var raw = bars[0].ToHistoricalBar(preferAdjusted: false);
        raw.PriceBasis.Should().Be(HistoricalPriceBasis.Raw);
        (raw.Open, raw.High, raw.Low, raw.Close).Should().Be((100m, 110m, 90m, 100m));
        var adjusted = bars[0].ToHistoricalBar(HistoricalPriceBasis.FullyAdjusted);
        adjusted.PriceBasis.Should().Be(HistoricalPriceBasis.FullyAdjusted);
        (adjusted.Open, adjusted.High, adjusted.Low, adjusted.Close).Should().Be((99m, 108.9m, 89.1m, 99m));
        var splitOnly = () => bars[0].ToHistoricalBar(HistoricalPriceBasis.SplitAdjusted);
        splitOnly.Should().Throw<InvalidOperationException>();
        // Equal prices after the ex-date do not erase the distinction between declared bases.
        bars[1].ToHistoricalBar(false).PriceBasis.Should().Be(HistoricalPriceBasis.Raw);
        bars[1].ToHistoricalBar().PriceBasis.Should().Be(HistoricalPriceBasis.FullyAdjusted);
        // A 0.99 adjusted-to-raw ratio is dividend adjustment, not a reverse split.
        bars.Should().OnlyContain(bar => bar.SplitFactor == null);
        bars[0].DividendAmount.Should().BeNull();
        bars[1].DividendAmount.Should().Be(1m);
    }

    [Fact]
    public async Task FractionalVolume_IsKeptExactlyBesideTheWholeShareField()
    {
        // DL-23: an odd volume before a 3-for-2 split adjusts to a fraction.
        const string response = """
            [{"date":"2024-01-02T00:00:00Z","open":150,"high":153,"low":147,"close":150,"volume":1001,
              "adjOpen":100,"adjHigh":102,"adjLow":98,"adjClose":100,"adjVolume":1501.5,"splitFactor":1,"divCash":0},
             {"date":"2024-01-03T00:00:00Z","open":150,"high":153,"low":147,"close":150,"volume":1000.0,
              "adjOpen":100,"adjHigh":102,"adjLow":98,"adjClose":100,"adjVolume":1500.0,"splitFactor":1,"divCash":0}]
            """;
        using var handler = new StubHttpMessageHandler(_ => JsonResponse(response));
        using var http = new HttpClient(handler);
        using var provider = new TiingoHistoricalDataProvider(ApiToken, http);

        var bars = await provider.GetAdjustedDailyBarsAsync("NVDA", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 3));

        bars.Select(bar => (bar.Volume, bar.ExactVolume)).Should().Equal((1001L, null), (1000L, null));
        bars.Select(bar => (bar.AdjustedVolume, bar.ExactAdjustedVolume)).Should().Equal((1501L, 1501.5m), (1500L, null));
        bars[0].ToHistoricalBar().Quantity.Should().Be(1501.5m);
        bars[0].ToHistoricalBar(preferAdjusted: false).Quantity.Should().Be(1001m);
    }

    [Fact]
    public async Task DeclaredSplit_IsPreservedEvenWhenAdjustedRatioDiffers()
    {
        // Split and dividend history combined: adjusted/raw is 0.49, the declared split is 2.
        const string response = """
            [{"date":"2024-06-10T00:00:00.000Z","open":200,"high":204,"low":198,"close":200,"volume":5000,
              "adjOpen":98,"adjHigh":99.96,"adjLow":97.02,"adjClose":98,"adjVolume":10000,"splitFactor":2,"divCash":0.5}]
            """;
        using var handler = new StubHttpMessageHandler(_ => JsonResponse(response));
        using var http = new HttpClient(handler);
        using var provider = new TiingoHistoricalDataProvider(ApiToken, http);

        var bar = (await provider.GetAdjustedDailyBarsAsync("NVDA", new DateOnly(2024, 6, 10), new DateOnly(2024, 6, 10)))
            .Should().ContainSingle().Subject;

        bar.SplitFactor.Should().Be(2m);
        bar.DividendAmount.Should().Be(0.5m);
    }

    [Fact]
    public async Task NeutralAndMissingCorporateActionFields_DeclareNothing()
    {
        const string response = """
            [{"date":"2024-01-02T00:00:00Z","open":100,"high":101,"low":99,"close":100,"volume":10,
              "adjOpen":90,"adjHigh":90.9,"adjLow":89.1,"adjClose":90,"adjVolume":10,"splitFactor":1,"divCash":0},
             {"date":"2024-01-03T00:00:00Z","open":100,"high":101,"low":99,"close":100,"volume":0,
              "adjOpen":90,"adjHigh":90.9,"adjLow":89.1,"adjClose":90}]
            """;
        using var handler = new StubHttpMessageHandler(_ => JsonResponse(response));
        using var http = new HttpClient(handler);
        using var provider = new TiingoHistoricalDataProvider(ApiToken, http);

        var bars = await provider.GetAdjustedDailyBarsAsync("XOM", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 3));

        bars.Should().HaveCount(2);
        bars.Should().OnlyContain(bar => bar.SplitFactor == null && bar.DividendAmount == null);
        bars[1].Volume.Should().Be(0, "a reported zero volume is an observation, unlike a missing one");
    }

    [Theory]
    [InlineData("""{"date":"2024-13-02T00:00:00Z","open":1,"high":1,"low":1,"close":1,"volume":1}""", "malformed session date")]
    [InlineData("""{"date":"2024-01","open":1,"high":1,"low":1,"close":1,"volume":1}""", "malformed session date")]
    [InlineData("""{"date":"2024-01-0299","open":1,"high":1,"low":1,"close":1,"volume":1}""", "malformed session date")]
    [InlineData("""{"open":1,"high":1,"low":1,"close":1,"volume":1}""", "missing session date")]
    [InlineData("""{"date":"2024-01-02T00:00:00Z","open":1,"high":1,"low":1,"close":1}""", "missing volume")]
    [InlineData("""{"date":"2024-01-02T00:00:00Z","open":1,"high":1,"low":1,"close":1,"volume":1,"divCash":-0.1}""", "invalid dividend")]
    [InlineData("""{"date":"2024-01-02T00:00:00Z","open":1,"high":1,"low":1,"close":1,"volume":1,"splitFactor":0}""", "invalid split")]
    [InlineData("""{"date":"2024-01-02T00:00:00Z","open":1,"high":1,"low":1,"close":1,"volume":1,"splitFactor":-2}""", "invalid split")]
    public async Task MalformedObservation_RejectsTheResponse(string record, string because)
    {
        using var handler = new StubHttpMessageHandler(_ => JsonResponse($"[{record}]"));
        using var http = new HttpClient(handler);
        using var provider = new TiingoHistoricalDataProvider(ApiToken, http);

        var fetch = () => provider.GetAdjustedDailyBarsAsync("AAPL", new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 31));

        (await fetch.Should().ThrowAsync<DataProviderException>(because)).Which.Provider.Should().Be("tiingo");
    }

    [Fact]
    public async Task DuplicateSession_IdenticalCollapses_ConflictingRejects()
    {
        const string row = """{"date":"2024-01-02T00:00:00Z","open":10,"high":11,"low":9,"close":10,"volume":100,"divCash":0.2,"splitFactor":1}""";
        const string disagreeing = """{"date":"2024-01-02T00:00:00.000Z","open":10,"high":11,"low":9,"close":10,"volume":100,"divCash":0.25,"splitFactor":1}""";

        using (var handler = new StubHttpMessageHandler(_ => JsonResponse($"[{row},{row}]")))
        using (var http = new HttpClient(handler))
        using (var provider = new TiingoHistoricalDataProvider(ApiToken, http))
        {
            var bars = await provider.GetAdjustedDailyBarsAsync("KO", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 2));
            bars.Should().ContainSingle().Which.DividendAmount.Should().Be(0.2m);
        }

        using (var handler = new StubHttpMessageHandler(_ => JsonResponse($"[{row},{disagreeing}]")))
        using (var http = new HttpClient(handler))
        using (var provider = new TiingoHistoricalDataProvider(ApiToken, http))
        {
            var fetch = () => provider.GetAdjustedDailyBarsAsync("KO", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 2));
            await fetch.Should().ThrowAsync<DataProviderException>().WithMessage("*conflicting observations*2024-01-02*");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IncompleteHttpResponse_IsRejected(bool usePartialContentStatus)
    {
        using var handler = new StubHttpMessageHandler(_ =>
        {
            var response = JsonResponse("""[{"date":"2024-01-02T00:00:00Z","open":1,"high":1,"low":1,"close":1,"volume":1}]""");
            if (usePartialContentStatus)
                response.StatusCode = HttpStatusCode.PartialContent;
            else
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 99, 1000);
            return response;
        });
        using var http = new HttpClient(handler);
        using var provider = new TiingoHistoricalDataProvider(ApiToken, http);

        var fetch = () => provider.GetAdjustedDailyBarsAsync("AAPL", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 2));

        await fetch.Should().ThrowAsync<DataProviderException>().WithMessage("*incomplete HTTP response*");
    }

    [Fact]
    public async Task CancelledFetch_PropagatesCancellation()
    {
        using var cts = new CancellationTokenSource();
        using var handler = new StubHttpMessageHandler(_ =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });
        using var http = new HttpClient(handler);
        using var provider = new TiingoHistoricalDataProvider(ApiToken, http);

        var fetch = () => provider.GetAdjustedDailyBarsAsync("AAPL", null, null, cts.Token);

        await fetch.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task IncompleteAdjustedCandle_RefusesToBorrowRawHigh()
    {
        const string response = """
            [{"date":"2024-01-02T00:00:00Z","open":100,"high":110,"low":90,"close":100,"volume":1000,
              "adjOpen":50,"adjLow":45,"adjClose":50,"adjVolume":2000}]
            """;
        using var handler = new StubHttpMessageHandler(_ => JsonResponse(response));
        using var http = new HttpClient(handler);
        using var provider = new TiingoHistoricalDataProvider(ApiToken, http);

        var fetch = () => provider.GetDailyBarsAsync("AAPL", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 2));

        await fetch.Should().ThrowAsync<InvalidOperationException>().WithMessage("*incomplete adjusted OHLC*");
    }

    private static readonly string TiingoEodResponse = """
        [
          {
            "date": "2024-01-03T00:00:00.000Z",
            "close": 374.5000,
            "high": 376.2500,
            "low": 371.1000,
            "open": 372.8000,
            "volume": 2180000,
            "adjClose": 187.2500,
            "adjHigh": 188.1250,
            "adjLow": 185.5500,
            "adjOpen": 186.4000,
            "adjVolume": 4360000,
            "divCash": 0.2400,
            "splitFactor": 2.0000
          },
          {
            "date": "2024-01-02T00:00:00.000Z",
            "close": 369.6000,
            "high": 372.0000,
            "low": 367.8000,
            "open": 370.1000,
            "volume": 1930000,
            "adjClose": 184.8000,
            "adjHigh": 186.0000,
            "adjLow": 183.9000,
            "adjOpen": 185.0500,
            "adjVolume": 3860000,
            "divCash": 0.0000,
            "splitFactor": 2.0000
          },
          {
            "date": "2024-01-01T00:00:00.000Z",
            "close": 368.0000,
            "high": 369.0000,
            "low": 367.0000,
            "open": 0.0000,
            "volume": 900000,
            "adjClose": 184.0000,
            "adjHigh": 184.5000,
            "adjLow": 183.5000,
            "adjOpen": 0.0000,
            "adjVolume": 1800000,
            "divCash": 0.0000,
            "splitFactor": 2.0000
          }
        ]
        """;

    [Fact]
    public async Task GetAdjustedDailyBarsAsync_AdjustedEodPayload_MapsCorporateActionsAndRequestShape()
    {
        HttpRequestMessage? observedRequest = null;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var handler = new StubHttpMessageHandler(request =>
        {
            observedRequest = request;
            return JsonResponse(TiingoEodResponse);
        });
        using var httpClient = new HttpClient(handler);
        using var provider = new TiingoHistoricalDataProvider(ApiToken, httpClient);
        var from = new DateOnly(2024, 1, 2);
        var to = new DateOnly(2024, 1, 3);

        var bars = await provider.GetAdjustedDailyBarsAsync("brk.b", from, to, cts.Token);

        bars.Should().HaveCount(2);
        bars.Should().BeInAscendingOrder(b => b.SessionDate);
        bars.Select(b => b.Symbol).Should().OnlyContain(symbol => symbol == "BRK.B");

        var dividendAndSplitBar = bars.Single(b => b.SessionDate == new DateOnly(2024, 1, 3));
        dividendAndSplitBar.Open.Should().Be(372.8000m);
        dividendAndSplitBar.AdjustedOpen.Should().Be(186.4000m);
        dividendAndSplitBar.AdjustedClose.Should().Be(187.2500m);
        dividendAndSplitBar.AdjustedVolume.Should().Be(4_360_000);
        dividendAndSplitBar.DividendAmount.Should().Be(0.2400m);
        dividendAndSplitBar.SplitFactor.Should().Be(2.0000m);
        dividendAndSplitBar.Source.Should().Be("tiingo");

        observedRequest.Should().NotBeNull();
        observedRequest!.RequestUri.Should().NotBeNull();
        observedRequest.RequestUri!.AbsolutePath.Should().Be("/tiingo/daily/BRK-B/prices");
        observedRequest.RequestUri.GetComponents(UriComponents.Query, UriFormat.Unescaped)
            .Should().Contain("startDate=2024-01-02")
            .And.Contain("endDate=2024-01-03")
            .And.Contain($"token={ApiToken}");
        observedRequest.Headers.Authorization.Should().NotBeNull();
        observedRequest.Headers.Authorization!.Scheme.Should().Be("Token");
        observedRequest.Headers.Authorization.Parameter.Should().Be(ApiToken);
    }

    [Fact]
    public async Task GetDailyBarsAsync_AdjustedEodPayload_PrefersAdjustedPricesForDownstreamBackfill()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var handler = new StubHttpMessageHandler(_ => JsonResponse(TiingoEodResponse));
        using var httpClient = new HttpClient(handler);
        using var provider = new TiingoHistoricalDataProvider(ApiToken, httpClient);

        var bars = await provider.GetDailyBarsAsync(
            "BRK.B",
            new DateOnly(2024, 1, 3),
            new DateOnly(2024, 1, 3),
            cts.Token);

        bars.Should().ContainSingle();
        var bar = bars[0];
        bar.Open.Should().Be(186.4000m);
        bar.High.Should().Be(188.1250m);
        bar.Low.Should().Be(185.5500m);
        bar.Close.Should().Be(187.2500m);
        bar.Volume.Should().Be(4_360_000);
        bars.Should().OnlyContain(b => b.PriceBasis == provider.DeclaredDailyPriceBasis,
            "source resolution relies on the declared daily basis before any request is sent");
    }

    [Fact]
    public async Task GetAdjustedDailyBarsAsync_WhenTiingoRateLimits_ThrowsAndRecordsRetryAfter()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var handler = new StubHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage((HttpStatusCode)429)
            {
                Content = new StringContent("rate limit", Encoding.UTF8, "text/plain")
            };
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(45));
            return response;
        });
        using var httpClient = new HttpClient(handler);
        using var provider = new TiingoHistoricalDataProvider(ApiToken, httpClient);

        Func<Task> act = () => provider.GetAdjustedDailyBarsAsync("AAPL", null, null, cts.Token);

        var exception = await act.Should().ThrowAsync<RateLimitException>();
        exception.Which.Provider.Should().Be("tiingo");
        exception.Which.Symbol.Should().Be("AAPL");
        exception.Which.RetryAfter.Should().Be(TimeSpan.FromSeconds(45));
        provider.GetRateLimitInfo().IsLimited.Should().BeTrue();
    }

    [Fact]
    public async Task IsAvailableAsync_WhenTokenMissing_ReturnsFalseWithoutHttpCall()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var handler = new StubHttpMessageHandler(_ =>
            throw new InvalidOperationException("Missing token health check should not call Tiingo."));
        using var httpClient = new HttpClient(handler);
        using var provider = new TiingoHistoricalDataProvider(string.Empty, httpClient);

        var available = await provider.IsAvailableAsync(cts.Token);

        available.Should().BeFalse();
        handler.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task IsAvailableAsync_WithToken_UsesMetadataEndpointAndAuthorizationHeader()
    {
        HttpRequestMessage? observedRequest = null;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var handler = new StubHttpMessageHandler(request =>
        {
            observedRequest = request;
            return JsonResponse("""{ "ticker": "AAPL", "name": "Apple Inc" }""");
        });
        using var httpClient = new HttpClient(handler);
        using var provider = new TiingoHistoricalDataProvider(ApiToken, httpClient);

        var available = await provider.IsAvailableAsync(cts.Token);

        available.Should().BeTrue();
        observedRequest.Should().NotBeNull();
        observedRequest!.RequestUri.Should().NotBeNull();
        observedRequest.RequestUri!.AbsolutePath.Should().Be("/tiingo/daily/AAPL");
        observedRequest.RequestUri.GetComponents(UriComponents.Query, UriFormat.Unescaped)
            .Should().Contain($"token={ApiToken}");
        observedRequest.Headers.Authorization.Should().NotBeNull();
        observedRequest.Headers.Authorization!.Scheme.Should().Be("Token");
        observedRequest.Headers.Authorization.Parameter.Should().Be(ApiToken);
    }

    private static HttpResponseMessage JsonResponse(string json)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }
}
