using System.Net;
using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Config;
using Meridian.Core.Exceptions;
using Meridian.Infrastructure.Adapters.Alpaca;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed class AlpacaHistoricalDataProviderTests
{
    [Theory]
    [InlineData("raw", HistoricalPriceBasis.Raw)]
    [InlineData("split", HistoricalPriceBasis.SplitAdjusted)]
    [InlineData("dividend", HistoricalPriceBasis.DividendAdjusted)]
    [InlineData("all", HistoricalPriceBasis.FullyAdjusted)]
    [InlineData("split,dividend", HistoricalPriceBasis.FullyAdjusted)]
    [InlineData(" DIVIDEND , SPLIT ", HistoricalPriceBasis.FullyAdjusted)]
    [InlineData("split,dividend,spin-off", HistoricalPriceBasis.FullyAdjusted)]
    [InlineData("spin-off", HistoricalPriceBasis.Unknown)]
    [InlineData("split,spin-off", HistoricalPriceBasis.Unknown)]
    [InlineData("dividend,spin-off", HistoricalPriceBasis.Unknown)]
    public async Task GetAdjustedDailyBarsAsync_DeclaresRequestedBasisWithoutInventingRawPrices(
        string adjustment, HistoricalPriceBasis expectedBasis)
    {
        Uri? requestedUri = null;
        using var handler = new StubHttpMessageHandler(request =>
        {
            requestedUri = request.RequestUri;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"symbol":"AAPL","bars":[{"t":"2024-01-03T00:00:00Z","o":50,"h":55,"l":45,"c":50,"v":2000}],"next_page_token":null}""")
            };
        });
        using var http = new HttpClient(handler);
        using var provider = new AlpacaHistoricalDataProvider("test-key", "test-secret", adjustment: adjustment, httpClient: http);
        var session = new DateOnly(2024, 1, 3);

        var bar = (await provider.GetAdjustedDailyBarsAsync("AAPL", session, session)).Should().ContainSingle().Subject;

        bar.PriceBasis.Should().Be(expectedBasis);
        var projected = bar.ToHistoricalBar();
        projected.PriceBasis.Should().Be(expectedBasis);
        projected.Close.Should().Be(50m);
        requestedUri!.GetComponents(UriComponents.Query, UriFormat.Unescaped).Should().Contain(
            "adjustment=" + string.Join(',', adjustment.ToLowerInvariant().Split(',', StringSplitOptions.TrimEntries)));
        if (expectedBasis == HistoricalPriceBasis.Raw)
        {
            bar.ToHistoricalBar(preferAdjusted: false).PriceBasis.Should().Be(HistoricalPriceBasis.Raw);
            bar.AdjustedClose.Should().BeNull();
        }
        else
        {
            var raw = () => bar.ToHistoricalBar(preferAdjusted: false);
            raw.Should().Throw<InvalidOperationException>();
        }
    }

    [Theory]
    [InlineData("bars")]
    [InlineData("quotes")]
    [InlineData("trades")]
    [InlineData("auctions")]
    public async Task HistoricalPagination_RepeatedTokenFailsWithoutMakingAThirdRequest(string kind)
    {
        var body = kind == "bars"
            ? """{"symbol":"AAPL","bars":[{"t":"2024-01-03T00:00:00Z","o":10,"h":11,"l":9,"c":10,"v":100}],"next_page_token":"repeat"}"""
            : $$"""{"{{kind}}":{"AAPL":[]},"next_page_token":"repeat"}""";
        using var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        using var client = new HttpClient(handler);
        using var sut = new AlpacaHistoricalDataProvider("synthetic-key", "synthetic-secret", httpClient: client);
        var date = new DateOnly(2024, 1, 3);
        var start = new DateTimeOffset(2024, 1, 3, 0, 0, 0, TimeSpan.Zero);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        Func<Task> fetch = kind switch
        {
            "bars" => async () => { await sut.GetAdjustedDailyBarsAsync("AAPL", date, date, deadline.Token); }
            ,
            "quotes" => async () => { await sut.GetHistoricalQuotesAsync(new[] { "AAPL" }, start, start.AddDays(1), ct: deadline.Token); }
            ,
            "trades" => async () => { await sut.GetHistoricalTradesAsync(new[] { "AAPL" }, start, start.AddDays(1), ct: deadline.Token); }
            ,
            _ => async () => { await sut.GetHistoricalAuctionsAsync(new[] { "AAPL" }, date, date, deadline.Token); }
        };

        Func<Task> boundedFetch = () => fetch().WaitAsync(TimeSpan.FromSeconds(5));
        await boundedFetch.Should().ThrowAsync<InvalidOperationException>().WithMessage("*repeated*cursor*");
        handler.RequestCount.Should().Be(2);
    }

    [Theory]
    [InlineData("iex")]
    [InlineData("sip")]
    [InlineData("delayed_sip")]
    [InlineData("boats")]
    [InlineData("overnight")]
    [InlineData("otc")]
    public void Constructor_SharedStockFeed_PreservesStartupCompatibility(string feed)
    {
        var act = () => new AlpacaHistoricalDataProvider(
            keyId: "test-key",
            secretKey: "test-secret",
            feed: feed,
            httpClient: new HttpClient());

        act.Should().NotThrow();
    }

    [Theory]
    [InlineData("delayed_sip")]
    [InlineData("overnight")]
    public async Task StreamOnlyNames_DoNotRequestHistoryOrSubstituteAnotherFeed(string feed)
    {
        using var handler = new StubHttpMessageHandler(_ => throw new InvalidOperationException("Unexpected request"));
        using var http = new HttpClient(handler);
        using var provider = new AlpacaHistoricalDataProvider("fixture-key", "fixture-secret", feed, httpClient: http);
        var from = new DateTimeOffset(2026, 12, 7, 2, 30, 0, TimeSpan.Zero);
        var session = DateOnly.FromDateTime(from.UtcDateTime);

        provider.HistoricalFeed.Should().Be(feed);
        provider.Capabilities.Trades.Should().BeFalse();
        provider.Capabilities.Quotes.Should().BeFalse();
        provider.Capabilities.Auctions.Should().BeTrue("Alpaca auctions do not use a feed parameter");
        (await provider.IsAvailableAsync()).Should().BeFalse();
        Func<Task>[] requests =
        [
            () => provider.GetDailyBarsAsync("SPY", session, session),
            () => provider.GetRawAccountingCloseAsync("SPY", session, session),
            () => provider.GetHistoricalQuotesAsync("SPY", from, from.AddMinutes(1)),
            () => provider.GetHistoricalTradesAsync("SPY", from, from.AddMinutes(1))
        ];
        foreach (var request in requests)
            await request.Should().ThrowAsync<ConfigurationException>().WithMessage($"*{feed}*");
        handler.RequestCount.Should().Be(0);
    }

    [Theory]
    [InlineData("iex")]
    [InlineData("sip")]
    [InlineData("boats")]
    [InlineData("otc")]
    public async Task HistoricalStockSources_AreProbedUnderTheirOwnFeed(string feed)
    {
        Uri? requested = null;
        using var handler = new StubHttpMessageHandler(request =>
        {
            requested = request.RequestUri;
            return new HttpResponseMessage(HttpStatusCode.Forbidden);
        });
        using var http = new HttpClient(handler);
        using var provider = new AlpacaHistoricalDataProvider("fixture-key", "fixture-secret", feed, httpClient: http);
        (await provider.IsAvailableAsync()).Should().BeFalse();
        handler.RequestCount.Should().Be(1);
        System.Web.HttpUtility.ParseQueryString(requested!.Query)["feed"].Should().Be(feed);
    }

    [Theory]
    [InlineData(null, null, "delayed_sip", "delayed_sip", false)]
    [InlineData("overnight", null, "iex", "overnight", false)]
    [InlineData(null, "sip", "delayed_sip", "sip", true)]
    [InlineData("overnight", "boats", "iex", "boats", true)]
    [InlineData("delayed_sip", "sip", "iex", "sip", true)]
    [InlineData("sip", "iex", "iex", "sip", true)]
    [InlineData(null, null, null, "iex", true)]
    public void HistoricalFeedResolution_PreservesLegacyOverridesAndExplicitHistory(
        string? module, string? history, string? stream, string expected, bool supported)
    {
        var feed = AlpacaBackfillConfig.ResolveFeed(module, history, stream);
        feed.Should().Be(expected);
        AlpacaBackfillConfig.SupportsRange(feed).Should().Be(supported);
    }

    [Fact]
    public void Constructor_ExposesFullCapabilitySurface()
    {
        var sut = new AlpacaHistoricalDataProvider(
            keyId: "test-key",
            secretKey: "test-secret",
            httpClient: new HttpClient());

        sut.Capabilities.Should().Be(Meridian.Infrastructure.Adapters.Core.HistoricalDataCapabilities.FullFeatured);
        sut.SupportsAdjustedPrices.Should().BeTrue();
        sut.SupportsIntraday.Should().BeTrue();
        sut.SupportsQuotes.Should().BeTrue();
        sut.SupportsTrades.Should().BeTrue();
        sut.SupportsAuctions.Should().BeTrue();
    }

    [Fact]
    public async Task GetAdjustedDailyBarsAsync_TracksRequestCountDeterministically()
    {
        using var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"symbol\":\"AAPL\",\"bars\":[{\"t\":\"2024-01-03T00:00:00Z\",\"o\":10,\"h\":11,\"l\":9,\"c\":10.5,\"v\":1000}],\"next_page_token\":null}")
        });
        using var httpClient = new HttpClient(handler);
        var sut = new AlpacaHistoricalDataProvider(
            keyId: "test-key",
            secretKey: "test-secret",
            rateLimitPerMinute: 3,
            httpClient: httpClient);

        var bars = await sut.GetAdjustedDailyBarsAsync("AAPL", new DateOnly(2024, 1, 3), new DateOnly(2024, 1, 3));

        bars.Should().HaveCount(1);
        sut.GetRateLimitInfo().RequestsMade.Should().Be(1);
        handler.RequestCount.Should().Be(1);
    }

    [Fact]
    public async Task IsAvailableAsync_ReturnsFalseOnDegradedResponse()
    {
        using var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests));
        using var httpClient = new HttpClient(handler);
        var sut = new AlpacaHistoricalDataProvider(
            keyId: "test-key",
            secretKey: "test-secret",
            httpClient: httpClient);

        var available = await sut.IsAvailableAsync();

        available.Should().BeFalse();
        sut.GetRateLimitInfo().RequestsMade.Should().Be(1);
    }

    [Theory]
    [InlineData("spin-off")]
    [InlineData("split,spin-off")]
    [InlineData("split,dividend,spin-off")]
    public void Constructor_DocumentedAdjustment_DoesNotThrow(string adjustment)
    {
        var act = () => new AlpacaHistoricalDataProvider(
            keyId: "test-key",
            secretKey: "test-secret",
            adjustment: adjustment,
            httpClient: new HttpClient());

        act.Should().NotThrow();
    }

    [Theory]
    [InlineData("raw,split")]
    [InlineData("all,spin-off")]
    [InlineData("split,unknown")]
    public void Constructor_InvalidAdjustment_ThrowsArgumentException(string adjustment)
    {
        var act = () => new AlpacaHistoricalDataProvider(
            keyId: "test-key",
            secretKey: "test-secret",
            adjustment: adjustment,
            httpClient: new HttpClient());

        act.Should().Throw<ArgumentException>();
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responseFactory;

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responseFactory)
        {
            _responseFactory = responseFactory;
        }

        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            return Task.FromResult(_responseFactory(request));
        }
    }
}
