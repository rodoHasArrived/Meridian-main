using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Infrastructure.Adapters.YahooFinance;
using Xunit;

namespace Meridian.Tests.Infrastructure.Providers;

public sealed class YahooFinanceHistoricalDataProviderTests
{
    [Theory]
    [InlineData(2, 15, null, null, true)]
    [InlineData(3, 15, null, null, false)]
    [InlineData(3, 1, null, null, true)]
    [InlineData(3, 11, "Unknown/Exchange", null, true)]
    [InlineData(3, 12, null, null, false)]
    [InlineData(3, 1, "America/New_York", 0, true)]
    [InlineData(3, 5, "America/New_York", null, false)]
    [InlineData(3, 1, "Unknown/Exchange", 0, false)]
    public async Task DailyCloseUsesTheExchangeDateAtDispatch(int day, int hour, string? zone, int? offset, bool provisional)
    {
        using var http = CreateHttpClient(_ => CreateJsonResponse(
            BuildDailyResponse("ABC", [1704205800], [10], [11], [9], [10], [1], [10], exchangeTimeZone: zone, offset: offset)));
        using var provider = new YahooFinanceHistoricalDataProvider(http)
        {
            Clock = new DailyClock(new DateTimeOffset(2024, 1, day, hour, 0, 0, TimeSpan.Zero))
        };
        var result = await Meridian.Infrastructure.Adapters.Core.HistoricalAcquisitionEvidence.AcquireAsync(provider, "ABC", null, null);
        Assert.Equal(provisional, Assert.Single(result.Bars).AggregateWindow!.IsPartial);
        Assert.Equal(new DateOnly(2024, 1, 2), Assert.Single(result.Bars).SessionDate);
        Assert.Equal(provisional, result.Attestation.Completeness == Meridian.ProviderSdk.HistoricalAcquisitionCompleteness.Partial);
    }

    private sealed class DailyClock(DateTimeOffset instant) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => instant;
    }

    [Theory]
    [InlineData("ABC", "XYZ")]
    [InlineData("PCG-A", "PCG-PB")]
    [InlineData("PCG-PA", "PCG-A")]
    [InlineData("PCG-A", "XYZ-PA")]
    public async Task DailyChartCannotRelabelAnotherInstrument(string requested, string reported)
    {
        using var http = CreateHttpClient(_ => CreateJsonResponse(
            BuildDailyResponse(reported, [1704205800], [10], [11], [9], [10], [1], [10])));
        using var provider = new YahooFinanceHistoricalDataProvider(http);
        await Assert.ThrowsAsync<Meridian.Core.Exceptions.DataProviderException>(
            () => provider.GetDailyBarsAsync(requested, null, null));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("1.25")]
    public async Task DailyVolumePreservesMissingAndRejectsNegative(string raw)
    {
        var day = new DateOnly(2024, 1, 2);
        var body = BuildDailyResponse("ABC", [1704205800], [10], [11], [9], [10], [20202], [10])
            .Replace("20202", raw, StringComparison.Ordinal);
        using var http = CreateHttpClient(_ => CreateJsonResponse(body));
        using var provider = new YahooFinanceHistoricalDataProvider(http);
        var fetch = provider.GetDailyBarsAsync("ABC", day, day);
        if (raw == "-1")
            await Assert.ThrowsAsync<InvalidOperationException>(() => fetch);
        else
            Assert.Equal(raw == "null" ? (decimal?)null : raw == "1.25" ? 1.25m : 0m, Assert.Single(await fetch).TradedQuantity);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingHourlyVolumeDoesNotBecomeAPartialTotal(bool rollUp)
    {
        var day = new DateOnly(2024, 1, 2);
        var body = BuildDailyResponse("ABC", [1704205800, 1704209400, 1704213000, 1704216600],
            [10, 10, 10, 10], [11, 11, 11, 11], [9, 9, 9, 9], [10, 10, 10, 10],
            [1000, 20202, 1100, 1000], []).Replace("20202", "null", StringComparison.Ordinal);
        using var http = CreateHttpClient(_ => CreateJsonResponse(body));
        using var provider = new YahooFinanceHistoricalDataProvider(http);
        var interval = rollUp ? Meridian.Infrastructure.Adapters.Core.DataGranularity.Hour4
            : Meridian.Infrastructure.Adapters.Core.DataGranularity.Hour1;
        var bars = await provider.GetAggregateBarsAsync("ABC", interval, day, day);
        var bar = rollUp ? Assert.Single(bars) : bars[1];
        Assert.Null(bar.TradedQuantity);
        Assert.True(bar.VwapUnavailable);
        Assert.True(bar.TradeCountUnavailable);
        Assert.Equal(10m, bar.Close);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SplitAdjustedQuote_IsNeverRepresentedAsRaw(bool includesDividendAdjustment)
    {
        var session = new DateOnly(2024, 1, 2);
        using var http = CreateHttpClient(_ => CreateJsonResponse(BuildDailyResponse(
            symbol: "AAPL",
            timestamps: [new DateTimeOffset(2024, 1, 2, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds()],
            opens: [50m], highs: [55m], lows: [45m], closes: [50m], volumes: [2000L],
            adjustedCloses: includesDividendAdjustment ? [49m] : [])));
        using var provider = new YahooFinanceHistoricalDataProvider(http);

        var bar = (await provider.GetAdjustedDailyBarsAsync("AAPL", session, session)).Should().ContainSingle().Subject;

        bar.PriceBasis.Should().Be(HistoricalPriceBasis.SplitAdjusted);
        var splitAdjusted = bar.ToHistoricalBar(HistoricalPriceBasis.SplitAdjusted);
        (splitAdjusted.Open, splitAdjusted.High, splitAdjusted.Low, splitAdjusted.Close).Should().Be((50m, 55m, 45m, 50m));
        var projected = bar.ToHistoricalBar();
        projected.PriceBasis.Should().Be(includesDividendAdjustment
            ? HistoricalPriceBasis.FullyAdjusted : HistoricalPriceBasis.SplitAdjusted);
        projected.Close.Should().Be(includesDividendAdjustment ? 49m : 50m);
        var raw = () => bar.ToHistoricalBar(preferAdjusted: false);
        raw.Should().Throw<InvalidOperationException>();
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "{\"chart\":{\"result\":null,\"error\":{\"code\":\"Forbidden\"}}}")]
    [InlineData(HttpStatusCode.OK, "{\"chart\":{\"result\":[{\"timestamp\":[1704205800]}]}}")]
    [InlineData(HttpStatusCode.OK, """{"chart":{"result":[{"meta":{"symbol":"SPY"},"indicators":{"quote":[{}]}}]}}""")]
    [InlineData(HttpStatusCode.PartialContent, "{\"chart\":{\"result\":[],\"error\":null}}")]
    public async Task GetDailyBarsAsync_IncompleteChartFailsInsteadOfReturningNoData(HttpStatusCode status, string body)
    {
        using var handler = new CallbackHttpMessageHandler(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        });
        using var provider = new YahooFinanceHistoricalDataProvider(httpClient: new HttpClient(handler));

        Func<Task> fetch = () => provider.GetDailyBarsAsync("SPY", null, null);

        await fetch.Should().ThrowAsync<Meridian.Core.Exceptions.DataProviderException>();
    }

    [Fact]
    public async Task GetDailyBarsAsync_RejectsAnEntirelyUnusableQuotePage()
    {
        const string body = """
            {"chart":{"result":[{"timestamp":[1704205800],
            "indicators":{"quote":[{"open":[null],"high":[null],"low":[null],"close":[null]}]}}]}}
            """;
        using var http = CreateHttpClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        });
        using var provider = new YahooFinanceHistoricalDataProvider(http);

        Func<Task> fetch = () => provider.GetDailyBarsAsync("SPY", null, null);

        var failure = await fetch.Should().ThrowAsync<InvalidOperationException>();
        failure.Which.InnerException.Should().BeOfType<Meridian.Core.Exceptions.DataProviderException>();
    }

    [Fact]
    public async Task GetDailyBarsAsync_ExplicitlyEmptyChartReturnsNoData()
    {
        using var handler = new CallbackHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"chart":{"result":[],"error":null}}""", Encoding.UTF8, "application/json")
        });
        using var provider = new YahooFinanceHistoricalDataProvider(httpClient: new HttpClient(handler));

        (await provider.GetDailyBarsAsync("SPY", null, null)).Should().BeEmpty();
    }

    [Fact]
    public async Task IsAvailableAsync_WhenCallerCancelsMidRequest_ThrowsInsteadOfReportingUnavailable()
    {
        using var cts = new CancellationTokenSource();
        using var http = CreateHttpClient(_ =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });
        using var provider = new YahooFinanceHistoricalDataProvider(http);

        var probe = () => provider.IsAvailableAsync(cts.Token);

        await probe.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task IsAvailableAsync_WhenTheRequestFails_StillReportsUnavailable()
    {
        using var http = CreateHttpClient(_ => throw new HttpRequestException("connection refused"));
        using var provider = new YahooFinanceHistoricalDataProvider(http);

        (await provider.IsAvailableAsync(CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task GetDailyBarsAsync_PrefersAdjustedValuesAndFiltersRequestedRange()
    {
        var httpClient = CreateHttpClient(_ => CreateJsonResponse(
            BuildDailyResponse(
                symbol: "AAPL",
                timestamps:
                [
                    new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds(),
                    new DateTimeOffset(2024, 1, 2, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds()
                ],
                opens: [100m, 101m],
                highs: [110m, 111m],
                lows: [90m, 91m],
                closes: [105m, 106m],
                volumes: [1000L, 1200L],
                adjustedCloses: [95m, 96m])));

        using var provider = new YahooFinanceHistoricalDataProvider(httpClient);

        var bars = await provider.GetDailyBarsAsync(
            "AAPL",
            from: new DateOnly(2024, 1, 2),
            to: new DateOnly(2024, 1, 2));

        bars.Should().ContainSingle();
        var bar = bars[0];
        bar.Symbol.Should().Be("AAPL");
        bar.Source.Should().Be("yahoo");
        bar.SessionDate.Should().Be(new DateOnly(2024, 1, 2));
        bar.Open.Should().BeApproximately(101m * (96m / 106m), 0.0000001m);
        bar.High.Should().BeApproximately(111m * (96m / 106m), 0.0000001m);
        bar.Low.Should().BeApproximately(91m * (96m / 106m), 0.0000001m);
        bar.Close.Should().Be(96m);
        bar.Volume.Should().Be(1200L);
    }

    [Fact]
    public async Task GetAdjustedDailyBarsAsync_ParsesDividendAndSplitSignals()
    {
        var timestamp = new DateTimeOffset(2024, 2, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var httpClient = CreateHttpClient(_ => CreateJsonResponse(
            BuildDailyResponse(
                symbol: "SPY",
                timestamps: [timestamp],
                opens: [100m],
                highs: [110m],
                lows: [90m],
                closes: [100m],
                volumes: [5000L],
                adjustedCloses: [50m],
                dividends: new Dictionary<string, decimal> { [timestamp.ToString()] = 1.25m })));

        using var provider = new YahooFinanceHistoricalDataProvider(httpClient);

        var bars = await provider.GetAdjustedDailyBarsAsync(
            "SPY",
            from: new DateOnly(2024, 2, 1),
            to: new DateOnly(2024, 2, 1));

        bars.Should().ContainSingle();
        var bar = bars[0];
        bar.Symbol.Should().Be("SPY");
        bar.Source.Should().Be("yahoo");
        bar.SessionDate.Should().Be(new DateOnly(2024, 2, 1));
        bar.AdjustedClose.Should().Be(50m);
        // A 0.5 adjusted-to-close ratio without a declared split event is not split evidence.
        bar.SplitFactor.Should().BeNull();
        bar.DividendAmount.Should().Be(1.25m);
    }

    [Theory]
    [InlineData(4, 1, 4.0)]
    [InlineData(1, 8, 0.125)]
    [InlineData(3, 2, 1.5)]
    public async Task DeclaredSplitEvent_IsTheOnlySplitEvidence(int numerator, int denominator, double expected)
    {
        var barTime = new DateTimeOffset(2020, 8, 31, 13, 30, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var events = new
        {
            splits = new Dictionary<string, object>
            {
                [barTime.ToString()] = new { date = barTime, numerator, denominator, splitRatio = $"{numerator}:{denominator}" }
            }
        };
        using var http = CreateHttpClient(_ => CreateJsonResponse(BuildDailyResponse(
            "AAPL", [barTime], [127m], [131m], [126m], [129m], [225_702_700L], [126.5m],
            exchangeTimeZone: "America/New_York", eventsOverride: events)));
        using var provider = new YahooFinanceHistoricalDataProvider(http);

        var bar = (await provider.GetAdjustedDailyBarsAsync("AAPL", new DateOnly(2020, 8, 31), new DateOnly(2020, 8, 31)))
            .Should().ContainSingle().Subject;

        bar.SplitFactor.Should().Be((decimal)expected);
        bar.DividendAmount.Should().BeNull("split evidence does not imply a dividend");
        bar.PriceBasis.Should().Be(HistoricalPriceBasis.SplitAdjusted);
    }

    [Fact]
    public async Task NeutralSplitAndZeroDividendEvents_DeclareNothing()
    {
        var barTime = new DateTimeOffset(2024, 3, 1, 14, 30, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var events = new
        {
            splits = new Dictionary<string, object> { [barTime.ToString()] = new { date = barTime, numerator = 1, denominator = 1 } },
            dividends = new Dictionary<string, object> { [barTime.ToString()] = new { date = barTime, amount = 0m } },
        };
        using var http = CreateHttpClient(_ => CreateJsonResponse(BuildDailyResponse(
            "MSFT", [barTime], [100m], [101m], [99m], [100m], [10L], [99m],
            exchangeTimeZone: "America/New_York", eventsOverride: events)));
        using var provider = new YahooFinanceHistoricalDataProvider(http);

        var bar = (await provider.GetAdjustedDailyBarsAsync("MSFT", new DateOnly(2024, 3, 1), new DateOnly(2024, 3, 1)))
            .Should().ContainSingle().Subject;

        bar.SplitFactor.Should().BeNull();
        bar.DividendAmount.Should().BeNull();
    }

    [Fact]
    public async Task EventsStampedDifferentlyFromBars_AttachToTheirExchangeLocalSession()
    {
        // New York: the bar is stamped at the 09:30 open, the dividend at 08:00 local.
        var nyBar = new DateTimeOffset(2024, 2, 9, 14, 30, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var nyDividend = new DateTimeOffset(2024, 2, 9, 13, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var nyEvents = new
        {
            dividends = new Dictionary<string, object> { [nyDividend.ToString()] = new { date = nyDividend, amount = 0.24m } },
        };
        using (var http = CreateHttpClient(_ => CreateJsonResponse(BuildDailyResponse(
            "AAPL", [nyBar], [188m], [189m], [187m], [188.5m], [1000L], [188.26m],
            exchangeTimeZone: "America/New_York", eventsOverride: nyEvents))))
        using (var provider = new YahooFinanceHistoricalDataProvider(http))
        {
            var bar = (await provider.GetAdjustedDailyBarsAsync("AAPL", new DateOnly(2024, 2, 9), new DateOnly(2024, 2, 9)))
                .Should().ContainSingle().Subject;
            bar.DividendAmount.Should().Be(0.24m);
        }

        // Sydney: the session of 2024-03-05 opens on 2024-03-04 UTC, so UTC dates would misattribute it.
        var sydBar = new DateTimeOffset(2024, 3, 4, 23, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var sydPriorBar = new DateTimeOffset(2024, 3, 3, 23, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var sydSplit = new DateTimeOffset(2024, 3, 4, 22, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var sydEvents = new
        {
            splits = new Dictionary<string, object> { [sydSplit.ToString()] = new { date = sydSplit, numerator = 2, denominator = 1 } },
        };
        using (var http = CreateHttpClient(_ => CreateJsonResponse(BuildDailyResponse(
            "BHP.AX", [sydPriorBar, sydBar], [40m, 20m], [41m, 21m], [39m, 19m], [40m, 20m], [10L, 20L], [40m, 20m],
            exchangeTimeZone: "Australia/Sydney", offset: 39600, eventsOverride: sydEvents))))
        using (var provider = new YahooFinanceHistoricalDataProvider(http))
        {
            var bars = await provider.GetAdjustedDailyBarsAsync("BHP.AX", new DateOnly(2024, 3, 4), new DateOnly(2024, 3, 5));
            bars.Select(b => (b.SessionDate, b.SplitFactor)).Should().Equal(
                (new DateOnly(2024, 3, 4), (decimal?)null),
                (new DateOnly(2024, 3, 5), (decimal?)2m));
        }
    }

    [Fact]
    public async Task InvalidOrConflictingEvents_RejectTheResponse()
    {
        var barTime = new DateTimeOffset(2024, 5, 1, 13, 30, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var laterSameSession = barTime + 3600;
        var scenarios = new object[]
        {
            new { splits = new Dictionary<string, object> { [barTime.ToString()] = new { date = barTime, numerator = 2, denominator = 0 } } },
            new { dividends = new Dictionary<string, object> { [barTime.ToString()] = new { date = barTime, amount = -0.5m } } },
            new { dividends = new Dictionary<string, object> { [barTime.ToString()] = new { date = barTime } } },
            new
            {
                dividends = new Dictionary<string, object>
                {
                    [barTime.ToString()] = new { date = barTime, amount = 0.50m },
                    [laterSameSession.ToString()] = new { date = laterSameSession, amount = 0.55m },
                }
            },
        };

        foreach (var events in scenarios)
        {
            using var http = CreateHttpClient(_ => CreateJsonResponse(BuildDailyResponse(
                "IBM", [barTime], [100m], [101m], [99m], [100m], [10L], [99m],
                exchangeTimeZone: "America/New_York", eventsOverride: events)));
            using var provider = new YahooFinanceHistoricalDataProvider(http);

            var fetch = () => provider.GetAdjustedDailyBarsAsync("IBM", new DateOnly(2024, 5, 1), new DateOnly(2024, 5, 1));

            await fetch.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Yahoo Finance*");
        }
    }

    [Fact]
    public async Task IdenticalDuplicateEvents_Collapse()
    {
        var barTime = new DateTimeOffset(2024, 5, 1, 13, 30, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var events = new
        {
            dividends = new Dictionary<string, object>
            {
                [barTime.ToString()] = new { date = barTime, amount = 0.50m },
                [(barTime + 60).ToString()] = new { date = barTime + 60, amount = 0.50m },
            }
        };
        using var http = CreateHttpClient(_ => CreateJsonResponse(BuildDailyResponse(
            "IBM", [barTime], [100m], [101m], [99m], [100m], [10L], [99m],
            exchangeTimeZone: "America/New_York", eventsOverride: events)));
        using var provider = new YahooFinanceHistoricalDataProvider(http);

        var bar = (await provider.GetAdjustedDailyBarsAsync("IBM", new DateOnly(2024, 5, 1), new DateOnly(2024, 5, 1)))
            .Should().ContainSingle().Subject;

        bar.DividendAmount.Should().Be(0.50m);
    }

    [Theory]
    [InlineData("2024-01-01T23:00:00Z", "2024-01-02")]
    [InlineData("2024-07-02T00:00:00Z", "2024-07-02")]
    public async Task GetDailyBarsAsync_AustralianExactDate_FetchesAndFiltersExchangeSession(
        string sessionOpenUtc,
        string sessionDateValue)
    {
        var sessionDate = DateOnly.Parse(sessionDateValue);
        var sessionOpen = DateTimeOffset.Parse(sessionOpenUtc);
        Uri? observedUri = null;
        using var httpClient = CreateHttpClient(request =>
        {
            observedUri = request.RequestUri;
            var query = ParseQuery(request.RequestUri!);
            var period1 = long.Parse(query["period1"]);
            var period2 = long.Parse(query["period2"]);
            // Behave like the provider: timestamps outside the outgoing request
            // cannot be recovered later by the local date filter.
            var timestamps = new[] { sessionOpen.AddDays(-1), sessionOpen, sessionOpen.AddDays(1) }
                .Select(value => value.ToUnixTimeSeconds())
                .Where(value => value >= period1 && value < period2)
                .ToArray();
            return CreateJsonResponse(BuildConstantDailyResponse(timestamps, "Australia/Sydney", 36_000));
        });
        using var provider = new YahooFinanceHistoricalDataProvider(httpClient);

        var bars = await provider.GetDailyBarsAsync("BHP.AX", sessionDate, sessionDate);

        var bar = bars.Should().ContainSingle().Subject;
        bar.SessionDate.Should().Be(sessionDate);
        bar.SequenceNumber.Should().Be(sessionDate.DayNumber);
        var observedQuery = ParseQuery(observedUri!);
        long.Parse(observedQuery["period1"]).Should().Be(
            new DateTimeOffset(sessionDate.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).ToUnixTimeSeconds());
        long.Parse(observedQuery["period2"]).Should().Be(
            new DateTimeOffset(sessionDate.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).ToUnixTimeSeconds());
    }

    [Theory]
    [InlineData("2024-04-05T13:30:00Z", "2024-04-06", 36000)]
    [InlineData("2024-04-07T13:30:00Z", "2024-04-07", 39600)]
    [InlineData("2024-10-04T13:30:00Z", "2024-10-04", 39600)]
    [InlineData("2024-10-06T13:30:00Z", "2024-10-07", 36000)]
    public async Task GetAdjustedDailyBarsAsync_UsesHistoricalExchangeTimezoneRulesAcrossDst(
        string timestampUtc,
        string expectedDateValue,
        long staleCurrentOffset)
    {
        var expectedDate = DateOnly.Parse(expectedDateValue);
        using var httpClient = CreateHttpClient(_ => CreateJsonResponse(BuildConstantDailyResponse(
            [DateTimeOffset.Parse(timestampUtc).ToUnixTimeSeconds()], "Australia/Sydney", staleCurrentOffset)));
        using var provider = new YahooFinanceHistoricalDataProvider(httpClient);

        var bars = await provider.GetAdjustedDailyBarsAsync("BHP.AX", expectedDate, expectedDate);

        bars.Should().ContainSingle().Which.SessionDate.Should().Be(expectedDate);
    }

    [Theory]
    [InlineData(null, 39600L, "2024-01-02")]
    [InlineData("Unavailable/ExchangeZone", 39600L, "2024-01-02")]
    [InlineData(null, null, "2024-01-01")]
    public async Task GetAdjustedDailyBarsAsync_WhenExchangeZoneUnavailable_UsesOffsetThenUtc(
        string? exchangeTimeZone,
        long? offset,
        string expectedDateValue)
    {
        var expectedDate = DateOnly.Parse(expectedDateValue);
        using var httpClient = CreateHttpClient(_ => CreateJsonResponse(BuildConstantDailyResponse(
            [DateTimeOffset.Parse("2024-01-01T23:00:00Z").ToUnixTimeSeconds()], exchangeTimeZone, offset)));
        using var provider = new YahooFinanceHistoricalDataProvider(httpClient);

        var bars = await provider.GetAdjustedDailyBarsAsync("BHP.AX", expectedDate, expectedDate);

        bars.Should().ContainSingle().Which.SessionDate.Should().Be(expectedDate);
    }

    private static Dictionary<string, string> ParseQuery(Uri uri)
        => uri.Query.TrimStart('?').Split('&')
            .Select(part => part.Split('=', 2))
            .ToDictionary(parts => parts[0], parts => Uri.UnescapeDataString(parts[1]));

    private static string BuildConstantDailyResponse(long[] timestamps, string? exchangeTimeZone, long? offset)
        => BuildDailyResponse(
            "BHP.AX",
            timestamps,
            Enumerable.Repeat(100m, timestamps.Length).ToArray(),
            Enumerable.Repeat(110m, timestamps.Length).ToArray(),
            Enumerable.Repeat(90m, timestamps.Length).ToArray(),
            Enumerable.Repeat(100m, timestamps.Length).ToArray(),
            Enumerable.Repeat(1000L, timestamps.Length).ToArray(),
            Enumerable.Repeat(100m, timestamps.Length).ToArray(),
            exchangeTimeZone: exchangeTimeZone,
            offset: offset);

    private static HttpClient CreateHttpClient(Func<HttpRequestMessage, HttpResponseMessage> responder)
        => new(new CallbackHttpMessageHandler(responder));

    private static HttpResponseMessage CreateJsonResponse(string content, HttpStatusCode statusCode = HttpStatusCode.OK)
        => new(statusCode)
        {
            Content = new StringContent(content, Encoding.UTF8, "application/json")
        };

    private static string BuildDailyResponse(
        string symbol,
        long[] timestamps,
        decimal[] opens,
        decimal[] highs,
        decimal[] lows,
        decimal[] closes,
        long[] volumes,
        decimal[] adjustedCloses,
        IReadOnlyDictionary<string, decimal>? dividends = null,
        string? exchangeTimeZone = null,
        long? offset = null,
        object? eventsOverride = null)
    {
        var payload = new
        {
            chart = new
            {
                result = new object[]
                {
                    new
                    {
                        meta = new
                        {
                            symbol,
                            exchangeTimezoneName = exchangeTimeZone,
                            gmtoffset = offset
                        },
                        timestamp = timestamps,
                        indicators = new
                        {
                            quote = new object[]
                            {
                                new
                                {
                                    open = opens,
                                    high = highs,
                                    low = lows,
                                    close = closes,
                                    volume = volumes
                                }
                            },
                            adjclose = new object[]
                            {
                                new
                                {
                                    adjclose = adjustedCloses
                                }
                            }
                        },
                        events = eventsOverride ?? (dividends is null
                            ? null
                            : new
                            {
                                dividends = dividends.ToDictionary(
                                    pair => pair.Key,
                                    pair => new
                                    {
                                        amount = pair.Value
                                    })
                            })
                    }
                },
                error = (object?)null
            }
        };

        return JsonSerializer.Serialize(payload);
    }

    private sealed class CallbackHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
