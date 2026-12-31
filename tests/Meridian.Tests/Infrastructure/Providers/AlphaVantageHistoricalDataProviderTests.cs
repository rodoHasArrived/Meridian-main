using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Exceptions;
using Meridian.Infrastructure.Adapters.AlphaVantage;
using Meridian.Tests.TestHelpers;

namespace Meridian.Tests.Infrastructure.Providers;

/// <summary>
/// Provider-specific Alpha Vantage tests for the intraday acquisition path and rate-limit failure mode.
/// </summary>
[Trait("Category", "Unit")]
public sealed class AlphaVantageHistoricalDataProviderTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("0")]
    [InlineData("1.2")]
    [InlineData("bad")]
    [InlineData("-1")]
    public async Task DailyVolumeDistinguishesMissingZeroAndInvalid(string? volume)
    {
        var fields = new Dictionary<string, string>
        {
            ["1. open"] = "10",
            ["2. high"] = "12",
            ["3. low"] = "9",
            ["4. close"] = "11",
            ["5. adjusted close"] = "10",
            ["7. dividend amount"] = "0",
            ["8. split coefficient"] = "1"
        };
        if (volume is not null)
            fields["6. volume"] = volume;
        var body = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["Meta Data"] = new Dictionary<string, string> { ["2. Symbol"] = "ABC", ["4. Output Size"] = "Full size" },
            ["Time Series (Daily)"] = new Dictionary<string, object> { ["2024-01-02"] = fields }
        });
        using var handler = new StubHttpMessageHandler(_ => JsonResponse(body));
        using var client = new HttpClient(handler);
        using var provider = new AlphaVantageHistoricalDataProvider(ApiKey, client, rateLimiterRegistry: AlphaVantageTestBudget.Create());
        var day = new DateOnly(2024, 1, 2);
        var fetch = provider.GetAdjustedDailyBarsAsync("ABC", day, day);
        if (volume is not (null or "0"))
        {
            await Assert.ThrowsAsync<DataProviderException>(() => fetch);
            return;
        }

        var row = Assert.Single(await fetch);
        decimal? expected = volume is null ? null : 0m;
        Assert.Equal(expected, row.ToHistoricalBar().TradedQuantity);
        Assert.Equal(expected, row.ToHistoricalBar(false).TradedQuantity);
    }

    private const string ApiKey = "test-alpha-vantage-key";

    private static readonly string IntradayResponse = """
        {
          "Meta Data": {
            "1. Information": "Intraday (5min) open, high, low, close prices and volume",
            "2. Symbol": "AAPL",
            "4. Interval": "5min",
            "5. Output Size": "Full size",
            "6. Time Zone": "US/Eastern"
          },
          "Time Series (5min)": {
            "2024-01-02 09:40:00": {
              "1. open": "186.2500",
              "2. high": "186.9000",
              "3. low": "186.1000",
              "4. close": "186.7500",
              "5. volume": "1289000"
            },
            "2024-01-02 09:35:00": {
              "1. open": "185.1000",
              "2. high": "186.3000",
              "3. low": "184.9500",
              "4. close": "186.2500",
              "5. volume": "1420000"
            },
            "2024-01-02 09:30:00": {
              "1. open": "184.5000",
              "2. high": "185.4000",
              "3. low": "184.2000",
              "4. close": "185.1000",
              "5. volume": "2150000"
            },
            "2024-01-02 09:25:00": {
              "1. open": "183.9000",
              "2. high": "184.0000",
              "3. low": "183.8000",
              "4. close": "183.9500",
              "5. volume": "0"
            }
          }
        }
        """;

    private static readonly string EmptyIntradayResponse = """
        {
          "Meta Data": {
            "1. Information": "Intraday (5min) open, high, low, close prices and volume",
            "2. Symbol": "AAPL",
            "4. Interval": "5min",
            "5. Output Size": "Full size",
            "6. Time Zone": "US/Eastern"
          }
        }
        """;

    private static readonly string RateLimitResponse = """
        {
          "Information": "Thank you for using Alpha Vantage! Our standard API call frequency is 5 calls per minute and 100 calls per day."
        }
        """;

    [Theory]
    [InlineData("25", "4", "0", "20", "30", "15")]
    [InlineData("1000", "0.1", "0", "800", "1200", "600")]
    [InlineData("99", "1", "1", "79.2", "118.8", "59.4")]
    [InlineData("100", "4", "0", "80", "120", "60")]
    [InlineData("99.995", "1", "0.005", "79.996", "119.994", "59.997")]
    public async Task GetAdjustedDailyBarsAsync_SeparatesPriceAdjustmentFromSplitEvent(
        string adjustedClose,
        string splitCoefficient,
        string dividend,
        string adjustedOpen,
        string adjustedHigh,
        string adjustedLow)
    {
        var response = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["Meta Data"] = new Dictionary<string, string> { ["2. Symbol"] = "AAPL", ["4. Output Size"] = "Full size" },
            ["Time Series (Daily)"] = new Dictionary<string, object>
            {
                ["2024-01-02"] = new Dictionary<string, string>
                {
                    ["1. open"] = "80",
                    ["2. high"] = "120",
                    ["3. low"] = "60",
                    ["4. close"] = "100",
                    ["5. adjusted close"] = adjustedClose,
                    ["6. volume"] = "1000",
                    ["7. dividend amount"] = dividend,
                    ["8. split coefficient"] = splitCoefficient
                }
            }
        });
        using var handler = new StubHttpMessageHandler(_ => JsonResponse(response));
        using var httpClient = new HttpClient(handler);
        using var provider = new AlphaVantageHistoricalDataProvider(ApiKey, httpClient, rateLimiterRegistry: AlphaVantageTestBudget.Create());

        var bars = await provider.GetAdjustedDailyBarsAsync("AAPL", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 2));

        var bar = bars.Should().ContainSingle().Subject;
        bar.Open.Should().Be(80m);
        bar.High.Should().Be(120m);
        bar.Low.Should().Be(60m);
        bar.Close.Should().Be(100m);
        bar.PriceBasis.Should().Be(HistoricalPriceBasis.Raw);
        bar.ToHistoricalBar(preferAdjusted: false).Close.Should().Be(100m);
        bar.AdjustedOpen.Should().Be(decimal.Parse(adjustedOpen, CultureInfo.InvariantCulture));
        bar.AdjustedHigh.Should().Be(decimal.Parse(adjustedHigh, CultureInfo.InvariantCulture));
        bar.AdjustedLow.Should().Be(decimal.Parse(adjustedLow, CultureInfo.InvariantCulture));
        bar.AdjustedClose.Should().Be(decimal.Parse(adjustedClose, CultureInfo.InvariantCulture));
        var expectedSplit = decimal.Parse(splitCoefficient, CultureInfo.InvariantCulture);
        bar.SplitFactor.Should().Be(expectedSplit == 1m ? null : expectedSplit);
        var expectedDividend = decimal.Parse(dividend, CultureInfo.InvariantCulture);
        bar.DividendAmount.Should().Be(expectedDividend == 0m ? null : expectedDividend);

        var historicalBar = bar.ToHistoricalBar(preferAdjusted: true);
        historicalBar.PriceBasis.Should().Be(HistoricalPriceBasis.FullyAdjusted);
        historicalBar.Open.Should().Be(bar.AdjustedOpen);
        historicalBar.High.Should().Be(bar.AdjustedHigh);
        historicalBar.Low.Should().Be(bar.AdjustedLow);
        historicalBar.Close.Should().Be(bar.AdjustedClose);
        historicalBar.Volume.Should().Be(1000);
    }

    [Fact]
    public async Task GetIntradayBarsAsync_NormalSessionOpen_ParsesFiltersAndRequestShape()
    {
        HttpRequestMessage? observedRequest = null;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var handler = new StubHttpMessageHandler(request =>
        {
            observedRequest = request;
            return JsonResponse(IntradayResponse);
        });
        using var httpClient = new HttpClient(handler);
        using var provider = new AlphaVantageHistoricalDataProvider(ApiKey, httpClient, rateLimiterRegistry: AlphaVantageTestBudget.Create());
        var from = new DateTimeOffset(2024, 1, 2, 14, 35, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2024, 1, 2, 14, 40, 0, TimeSpan.Zero);

        var bars = await provider.GetIntradayBarsAsync("aapl", "5 minute", from, to, cts.Token);

        bars.Should().HaveCount(2);
        bars.Should().BeInAscendingOrder(b => b.Timestamp);
        bars.Select(b => b.Interval).Should().OnlyContain(interval => interval == "5min");
        bars.Select(b => b.Symbol).Should().OnlyContain(symbol => symbol == "AAPL");
        bars.Select(b => b.Source).Should().OnlyContain(source => source == "alphavantage");
        bars[0].Timestamp.Should().Be(from);
        bars[0].Open.Should().Be(185.1000m);
        bars[0].High.Should().Be(186.3000m);
        bars[0].Low.Should().Be(184.9500m);
        bars[0].Close.Should().Be(186.2500m);
        bars[0].Volume.Should().Be(1_420_000);

        observedRequest.Should().NotBeNull();
        observedRequest!.RequestUri.Should().NotBeNull();
        observedRequest.RequestUri!.AbsoluteUri.Should().StartWith("https://www.alphavantage.co/query?");
        observedRequest.RequestUri.GetComponents(UriComponents.Query, UriFormat.Unescaped)
            .Should().Contain("function=TIME_SERIES_INTRADAY")
            .And.Contain("symbol=AAPL")
            .And.Contain("interval=5min")
            .And.Contain("outputsize=full")
            .And.Contain("adjusted=true")
            .And.Contain("extended_hours=true")
            .And.Contain($"apikey={ApiKey}");
    }

    [Fact]
    public async Task GetIntradayBarsAsync_WhenBodyOmitsIntervalSeries_RejectsMalformedResponse()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var handler = new StubHttpMessageHandler(_ => JsonResponse(EmptyIntradayResponse));
        using var httpClient = new HttpClient(handler);
        using var provider = new AlphaVantageHistoricalDataProvider(ApiKey, httpClient, rateLimiterRegistry: AlphaVantageTestBudget.Create());

        Func<Task> act = () => provider.GetIntradayBarsAsync("AAPL", "5min", null, null, cts.Token);

        await act.Should().ThrowAsync<DataProviderException>().WithMessage("*interval series*");
    }

    [Fact]
    public async Task GetIntradayBarsAsync_WhenBodyContainsRateLimitMessage_ThrowsRateLimitException()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var handler = new StubHttpMessageHandler(_ => JsonResponse(RateLimitResponse));
        using var httpClient = new HttpClient(handler);
        using var provider = new AlphaVantageHistoricalDataProvider(ApiKey, httpClient, rateLimiterRegistry: AlphaVantageTestBudget.Create());

        Func<Task> act = () => provider.GetIntradayBarsAsync("AAPL", "5min", null, null, cts.Token);

        await act.Should().ThrowAsync<RateLimitException>()
            .WithMessage("*rate limit*");
    }

    [Fact]
    public async Task GetIntradayBarsAsync_WithUnsupportedInterval_ThrowsBeforeHttpCall()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var handler = new StubHttpMessageHandler(_ =>
            throw new InvalidOperationException("Unsupported intervals should fail before HTTP."));
        using var httpClient = new HttpClient(handler);
        using var provider = new AlphaVantageHistoricalDataProvider(ApiKey, httpClient, rateLimiterRegistry: AlphaVantageTestBudget.Create());

        Func<Task> act = () => provider.GetIntradayBarsAsync("AAPL", "2min", null, null, cts.Token);

        await act.Should().ThrowAsync<ArgumentException>()
            .WithParameterName("interval")
            .WithMessage("*Unsupported interval*");
        handler.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task IsAvailableAsync_WhenGlobalQuoteRespondsWithoutRateLimit_ReturnsTrue()
    {
        HttpRequestMessage? observedRequest = null;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var handler = new StubHttpMessageHandler(request =>
        {
            observedRequest = request;
            return JsonResponse("""{ "Global Quote": { "01. symbol": "AAPL" } }""");
        });
        using var httpClient = new HttpClient(handler);
        using var provider = new AlphaVantageHistoricalDataProvider(ApiKey, httpClient, rateLimiterRegistry: AlphaVantageTestBudget.Create());

        var available = await provider.IsAvailableAsync(cts.Token);

        available.Should().BeTrue();
        observedRequest.Should().NotBeNull();
        observedRequest!.RequestUri.Should().NotBeNull();
        observedRequest.RequestUri!.GetComponents(UriComponents.Query, UriFormat.Unescaped)
            .Should().Contain("function=GLOBAL_QUOTE")
            .And.Contain("symbol=AAPL")
            .And.Contain($"apikey={ApiKey}");
    }

    [Fact]
    public async Task IsAvailableAsync_WhenGlobalQuoteIsRateLimited_ReturnsFalse()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var handler = new StubHttpMessageHandler(_ => JsonResponse(RateLimitResponse));
        using var httpClient = new HttpClient(handler);
        using var provider = new AlphaVantageHistoricalDataProvider(ApiKey, httpClient, rateLimiterRegistry: AlphaVantageTestBudget.Create());

        var available = await provider.IsAvailableAsync(cts.Token);

        available.Should().BeFalse();
    }

    [Fact]
    public async Task AcquireIntradayAsync_RequestsEachEasternMonthAndRetainsPolicyAndUtcEvidence()
    {
        var queries = new List<string>();
        using var handler = new StubHttpMessageHandler(request =>
        {
            queries.Add(request.RequestUri!.Query);
            return JsonResponse(IntradayResponse.Replace("09:25", "09:45").Replace("2024-01", $"2024-0{queries.Count}"));
        });
        using var client = new HttpClient(handler);
        using var provider = new AlphaVantageHistoricalDataProvider(ApiKey, client, rateLimiterRegistry: AlphaVantageTestBudget.Create());
        var policy = new AlphaVantageIntradayPolicy(HistoricalPriceBasis.Raw, ExtendedHours: false);

        var result = await provider.AcquireIntradayAsync("aapl", "5m",
            new DateTimeOffset(2024, 1, 2, 14, 30, 0, TimeSpan.Zero),
            new DateTimeOffset(2024, 7, 1, 3, 59, 0, TimeSpan.Zero), policy);

        result.Policy.Should().Be(policy);
        result.Windows.Select(w => w.Month).Should().Equal("2024-01", "2024-02", "2024-03", "2024-04", "2024-05", "2024-06");
        queries.Should().HaveCount(6);
        for (var i = 0; i < queries.Count; i++)
            queries[i].Should().Contain($"month=2024-0{i + 1}").And.Contain("adjusted=false").And.Contain("extended_hours=false");

        result.Windows[0].Received.Should().Be(4);
        result.Windows[0].InRange.Should().Be(4);
        result.Windows[0].FirstUtc.Should().Be(new DateTimeOffset(2024, 1, 2, 14, 30, 0, TimeSpan.Zero));
        result.Bars.Should().HaveCount(24).And.BeInAscendingOrder(b => b.Timestamp);
        result.Bars[^4].Timestamp.Should().Be(new DateTimeOffset(2024, 6, 2, 13, 30, 0, TimeSpan.Zero));
        result.Bars.Should().OnlyContain(b => b.Timestamp.Offset == TimeSpan.Zero);
        result.Bars[^1].Volume.Should().Be(0);
    }

    [Theory]
    [InlineData("AAPL", "MSFT")]
    [InlineData("Full size", "Compact")]
    [InlineData("4. Interval", "absent")]
    [InlineData("US/Eastern", "UTC")]
    [InlineData("6. Time Zone", "absent")]
    [InlineData("2024-01-02 09:30:00", "2024-03-10 02:30:00")]
    [InlineData("2024-01-02 09:30:00", "2024-11-03 01:30:00")]
    [InlineData("2024-01-02 09:30:00", "2024-01-02 09:35:00")]
    [InlineData("184.5000", "0")]
    [InlineData("184.5000", "999")]
    [InlineData("2150000", "1.5")]
    [InlineData("2150000", "-1")]
    [InlineData("2150000", "9223372036854775808")]
    [InlineData("5. volume", "absent")]
    public async Task GetIntradayBarsAsync_RejectsUnreliableWindows(string before, string after)
    {
        using var handler = new StubHttpMessageHandler(_ => JsonResponse(IntradayResponse.Replace(before, after)));
        using var client = new HttpClient(handler);
        using var provider = new AlphaVantageHistoricalDataProvider(ApiKey, client, rateLimiterRegistry: AlphaVantageTestBudget.Create());

        Func<Task> act = () => provider.GetIntradayBarsAsync("AAPL", "5min", null, null);

        await act.Should().ThrowAsync<DataProviderException>();
    }

    [Fact]
    public async Task AcquireIntradayAsync_RegularSessionRejectsPremarketData()
    {
        using var handler = new StubHttpMessageHandler(_ => JsonResponse(IntradayResponse));
        using var client = new HttpClient(handler);
        using var provider = new AlphaVantageHistoricalDataProvider(ApiKey, client, rateLimiterRegistry: AlphaVantageTestBudget.Create());

        Func<Task> act = () => provider.AcquireIntradayAsync("AAPL", "5min", null, null, new(ExtendedHours: false));

        await act.Should().ThrowAsync<DataProviderException>().WithMessage("*regular session*");
    }

    [Fact]
    public async Task AcquireIntradayAsync_EmptyRollingSeriesIsExplicitNoData()
    {
        using var handler = new StubHttpMessageHandler(request =>
        {
            request.RequestUri!.Query.Should().NotContain("month=");
            return JsonResponse(EmptyIntradayResponse.TrimEnd().TrimEnd('}') + ", \"Time Series (5min)\": {}}");
        });
        using var client = new HttpClient(handler);
        using var provider = new AlphaVantageHistoricalDataProvider(ApiKey, client, rateLimiterRegistry: AlphaVantageTestBudget.Create());

        var result = await provider.AcquireIntradayAsync("AAPL", "5min", null, null, new());

        result.Bars.Should().BeEmpty();
        result.Windows.Should().ContainSingle().Which.Received.Should().Be(0);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{")]
    [InlineData("{\"Error Message\":\"test-alpha-vantage-key\"}")]
    [InlineData("{\"Information\":\"premium endpoint\"}")]
    public async Task GetIntradayBarsAsync_SecondMonthFailureRejectsWholeAcquisition(string? failure)
    {
        using var handler = new StubHttpMessageHandler(request =>
            JsonResponse(request.RequestUri!.Query.Contains("month=2024-01") ? IntradayResponse : failure ?? IntradayResponse));
        using var client = new HttpClient(handler);
        using var provider = new AlphaVantageHistoricalDataProvider(ApiKey, client, rateLimiterRegistry: AlphaVantageTestBudget.Create());
        var start = new DateTimeOffset(2024, 1, 1, 5, 0, 0, TimeSpan.Zero);

        Func<Task> act = () => provider.GetIntradayBarsAsync("AAPL", "5min", start, start.AddMonths(2));

        var error = (await act.Should().ThrowAsync<DataProviderException>()).Which;
        error.ToString().Should().NotContain(ApiKey);
        error.Data["FailedWindow"].Should().Be("2024-02");
        error.Data["ValidatedWindows"].Should().BeOfType<AlphaVantageWindowEvidence[]>().Which.Should().ContainSingle();
        handler.CallCount.Should().Be(2);
    }

    [Fact]
    public async Task GetIntradayBarsAsync_RejectsInvalidBoundsAndCancellationBeforeHttp()
    {
        using var handler = new StubHttpMessageHandler(_ => throw new InvalidOperationException());
        using var client = new HttpClient(handler);
        using var provider = new AlphaVantageHistoricalDataProvider(ApiKey, client, rateLimiterRegistry: AlphaVantageTestBudget.Create());
        var start = new DateTimeOffset(2024, 1, 1, 5, 0, 0, TimeSpan.Zero);

        foreach (var end in new DateTimeOffset?[] { null, start.AddSeconds(-1), start.AddYears(1) })
        {
            Func<Task> act = () => provider.GetIntradayBarsAsync("AAPL", "5min", start, end);
            await act.Should().ThrowAsync<ArgumentException>();
        }

        Func<Task> cancel = () => provider.GetIntradayBarsAsync("AAPL", "5min", start, start, new CancellationToken(true));
        await cancel.Should().ThrowAsync<OperationCanceledException>();
        handler.CallCount.Should().Be(0);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.PartialContent)]
    public async Task GetIntradayBarsAsync_RejectsHttpErrorsWithoutEchoingPayload(HttpStatusCode status)
    {
        using var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent(ApiKey)
        });
        using var client = new HttpClient(handler);
        using var provider = new AlphaVantageHistoricalDataProvider(ApiKey, client, rateLimiterRegistry: AlphaVantageTestBudget.Create());

        Func<Task> act = () => provider.GetIntradayBarsAsync("AAPL", "5min", null, null);

        var error = (await act.Should().ThrowAsync<DataProviderException>()).Which;
        error.ToString().Should().NotContain(ApiKey);
    }

    private static HttpResponseMessage JsonResponse(string json)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }
}
