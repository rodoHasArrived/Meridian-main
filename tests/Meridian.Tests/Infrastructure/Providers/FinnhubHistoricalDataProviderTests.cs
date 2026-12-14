using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Exceptions;
using Meridian.Infrastructure.Adapters.Finnhub;
using Meridian.Tests.TestHelpers;

namespace Meridian.Tests.Infrastructure.Providers;

/// <summary>
/// Provider-specific Finnhub tests for stock/candle request shape, parsing, intraday normalization, and rate-limit handling.
/// </summary>
[Trait("Category", "Unit")]
public sealed class FinnhubHistoricalDataProviderTests
{
    private const string ApiKey = "test-finnhub-key";

    [Fact]
    public async Task GetDailyBarsAsync_CandlePayload_MapsFiltersAndRequestShape()
    {
        HttpRequestMessage? observedRequest = null;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var handler = new StubHttpMessageHandler(request =>
        {
            observedRequest = request;
            return JsonResponse(CandlePayload(
                (UnixSeconds(2024, 1, 1), 188.00m, 189.50m, 187.25m, 188.75m, 990_000m),
                (UnixSeconds(2024, 1, 2), 189.00m, 190.00m, 188.75m, 189.50m, 1_000_000m),
                (UnixSeconds(2024, 1, 3), 191.00m, 192.00m, 190.50m, 191.25m, 1_100_000m),
                (UnixSeconds(2024, 1, 5), 193.50m, 194.00m, 192.50m, 193.00m, 1_300_000m)));
        });
        using var httpClient = new HttpClient(handler);
        using var provider = new FinnhubHistoricalDataProvider(ApiKey, httpClient);
        var from = new DateOnly(2024, 1, 2);
        var to = new DateOnly(2024, 1, 4);

        var bars = await provider.GetDailyBarsAsync("msft", from, to, cts.Token);

        bars.Should().HaveCount(2);
        bars.Should().BeInAscendingOrder(bar => bar.SessionDate);
        bars.Select(bar => bar.Symbol).Should().OnlyContain(symbol => symbol == "MSFT");
        bars.Select(bar => bar.Source).Should().OnlyContain(source => source == "finnhub");
        bars.Should().OnlyContain(bar => bar.PriceBasis == HistoricalPriceBasis.SplitAdjusted && bar.IsAdjusted == true);

        bars[0].SessionDate.Should().Be(from);
        bars[0].Open.Should().Be(189.00m);
        bars[0].High.Should().Be(190.00m);
        bars[0].Low.Should().Be(188.75m);
        bars[0].Close.Should().Be(189.50m);
        bars[0].Volume.Should().Be(1_000_000);
        bars[0].SequenceNumber.Should().Be(from.DayNumber);

        bars[1].SessionDate.Should().Be(new DateOnly(2024, 1, 3));
        bars[1].Open.Should().Be(191.00m);
        bars[1].High.Should().Be(192.00m);
        bars[1].Low.Should().Be(190.50m);
        bars[1].Close.Should().Be(191.25m);
        bars[1].Volume.Should().Be(1_100_000);

        observedRequest.Should().NotBeNull();
        observedRequest!.Method.Should().Be(HttpMethod.Get);
        observedRequest.RequestUri.Should().NotBeNull();
        observedRequest.RequestUri!.AbsolutePath.Should().Be("/api/v1/stock/candle");
        observedRequest.RequestUri.GetComponents(UriComponents.Query, UriFormat.Unescaped)
            .Should().Contain("symbol=MSFT")
            .And.Contain("resolution=D")
            .And.Contain($"from={UnixSeconds(2024, 1, 2)}")
            .And.Contain($"to={EndOfDayUnixSeconds(2024, 1, 4)}")
            .And.NotContain("token=").And.NotContain(ApiKey);
        observedRequest.Headers.GetValues("X-Finnhub-Token").Should().ContainSingle(ApiKey);
        handler.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task GetDailyBarsAsync_WhenApiKeyMissing_ThrowsWithoutHttpCall()
    {
        using var handler = new StubHttpMessageHandler(_ =>
            throw new InvalidOperationException("Missing Finnhub credentials should not call HTTP."));
        using var httpClient = new HttpClient(handler);
        using var provider = new FinnhubHistoricalDataProvider(string.Empty, httpClient);

        var available = await provider.IsAvailableAsync(CancellationToken.None);
        Func<Task> act = () => provider.GetDailyBarsAsync("MSFT", null, null, CancellationToken.None);

        available.Should().BeFalse();
        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*Finnhub API key*");
        handler.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task GetIntradayBarsAsync_NormalizesResolutionAndFiltersWindow()
    {
        HttpRequestMessage? observedRequest = null;
        var beforeWindow = new DateTimeOffset(2024, 1, 2, 14, 25, 0, TimeSpan.Zero);
        var from = new DateTimeOffset(2024, 1, 2, 14, 30, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2024, 1, 2, 14, 35, 0, TimeSpan.Zero);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var handler = new StubHttpMessageHandler(request =>
        {
            observedRequest = request;
            return JsonResponse(CandlePayload(
                (beforeWindow.ToUnixTimeSeconds(), 189.00m, 190.00m, 188.75m, 189.50m, 10_000m),
                (from.ToUnixTimeSeconds(), 191.00m, 192.00m, 190.50m, 191.25m, 11_000m),
                (to.ToUnixTimeSeconds(), 192.50m, 193.00m, 192.00m, 192.75m, 12_000m)));
        });
        using var httpClient = new HttpClient(handler);
        using var provider = new FinnhubHistoricalDataProvider(ApiKey, httpClient);

        var bars = await provider.GetIntradayBarsAsync("msft", "5m", from, to, cts.Token);

        bars.Should().HaveCount(2);
        bars.Should().BeInAscendingOrder(bar => bar.Timestamp);
        bars.Select(bar => bar.Symbol).Should().OnlyContain(symbol => symbol == "MSFT");
        bars.Select(bar => bar.Interval).Should().OnlyContain(interval => interval == "5min");
        bars.Select(bar => bar.Source).Should().OnlyContain(source => source == "finnhub");
        bars[0].Timestamp.Should().Be(from);
        bars[0].Open.Should().Be(191.00m);
        bars[0].Volume.Should().Be(11_000);
        bars[1].Timestamp.Should().Be(to);

        observedRequest.Should().NotBeNull();
        observedRequest!.RequestUri.Should().NotBeNull();
        observedRequest.RequestUri!.AbsolutePath.Should().Be("/api/v1/stock/candle");
        observedRequest.RequestUri.GetComponents(UriComponents.Query, UriFormat.Unescaped)
            .Should().Contain("symbol=MSFT")
            .And.Contain("resolution=5")
            .And.Contain($"from={from.ToUnixTimeSeconds()}")
            .And.Contain($"to={to.ToUnixTimeSeconds()}")
            .And.NotContain("token=").And.NotContain(ApiKey);
        observedRequest.Headers.GetValues("X-Finnhub-Token").Should().ContainSingle(ApiKey);
        handler.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task GetDailyBarsAsync_WhenNoDataStatus_ReturnsEmpty()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var handler = new StubHttpMessageHandler(_ => JsonResponse("""{ "s": "no_data" }"""));
        using var httpClient = new HttpClient(handler);
        using var provider = new FinnhubHistoricalDataProvider(ApiKey, httpClient);

        var bars = await provider.GetDailyBarsAsync("MSFT", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 3), cts.Token);

        bars.Should().BeEmpty();
        handler.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task GetDailyBarsAsync_WhenHttp429_ThrowsAndRecordsRetryAfter()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var handler = new StubHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage((HttpStatusCode)429)
            {
                Content = new StringContent("Rate limited", Encoding.UTF8, "text/plain")
            };
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(25));
            return response;
        });
        using var httpClient = new HttpClient(handler);
        using var provider = new FinnhubHistoricalDataProvider(ApiKey, httpClient);

        Func<Task> act = () => provider.GetDailyBarsAsync("MSFT", null, null, cts.Token);

        var exception = await act.Should().ThrowAsync<RateLimitException>();
        exception.Which.Provider.Should().Be("finnhub");
        exception.Which.Symbol.Should().Be("MSFT");
        exception.Which.RetryAfter.Should().Be(TimeSpan.FromSeconds(25));
        var rateLimitInfo = provider.GetRateLimitInfo();
        rateLimitInfo.IsLimited.Should().BeTrue();
        rateLimitInfo.RetryAfter.Should().NotBeNull();
        rateLimitInfo.RetryAfter!.Value.Should().BeCloseTo(TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(1));
    }

    private const string ValidRow = """{"s":"ok","t":[1704153600],"o":[10],"h":[12],"l":[9],"c":[11],"v":[100]}""";

    [Theory]
    [InlineData("\"ok\"", "\"pending\"")]
    [InlineData("\"ok\"", "\"no_data\"")]
    [InlineData("\"s\"", "\"missing\"")]
    [InlineData("\"t\"", "\"missing\"")]
    [InlineData("\"v\"", "\"missing\"")]
    [InlineData("\"o\"", "\"missing\"")]
    [InlineData("[1704153600]", "[253402300800]")]
    [InlineData("[1704153600]", "[1.5]")]
    [InlineData("[1704153600]", "[]")]
    [InlineData("[10]", "[10,11]")]
    [InlineData("[12]", "[]")]
    [InlineData("[9]", "null")]
    [InlineData("[11]", "[null]")]
    [InlineData("[9]", "[0]")]
    [InlineData("[9]", "[11]")]
    [InlineData("[12]", "[10]")]
    [InlineData("[100]", "[]")]
    [InlineData("[100]", "[100,0]")]
    [InlineData("[100]", "[null]")]
    [InlineData("[100]", "[-1]")]
    [InlineData("[100]", "[12.5]")]
    [InlineData("[100]", "[1.000000000000000000000000000001]")]
    [InlineData("[100]", "[9223372036854775808]")]
    [InlineData("[100]", "[100],\"v\":[100]")]
    [InlineData("[100]", "[100],\"error\":\"test-finnhub-key\"")]
    public async Task CandleDecoder_RejectsMalformedDailyAndIntradayResponses(string before, string after)
    {
        using var handler = new StubHttpMessageHandler(_ => JsonResponse(ValidRow.Replace(before, after)));
        using var client = new HttpClient(handler);
        using var provider = new FinnhubHistoricalDataProvider(ApiKey, client, runtimeOptions: new(18, 60, TimeSpan.FromMilliseconds(60)));
        var date = new DateOnly(2024, 1, 2);
        var instant = DateTimeOffset.FromUnixTimeSeconds(UnixSeconds(2024, 1, 2));

        Func<Task> daily = () => provider.GetAdjustedDailyBarsAsync("MSFT", date, date);
        Func<Task> intraday = () => provider.GetIntradayBarsAsync("MSFT", "1", instant, instant);

        (await daily.Should().ThrowAsync<DataProviderException>()).Which.ToString().Should().NotContain(ApiKey);
        (await intraday.Should().ThrowAsync<DataProviderException>()).Which.ToString().Should().NotContain(ApiKey);
        handler.CallCount.Should().Be(2);
    }

    [Fact]
    public async Task AcquireIntradayAsync_UsesAdjacentUtcMonthsAndPreservesNoDataAndZeroVolume()
    {
        var queries = new List<string>();
        var januaryEnd = EndOfDayUnixSeconds(2024, 1, 31);
        var march = UnixSeconds(2024, 3, 1);
        using var handler = new StubHttpMessageHandler(request =>
        {
            queries.Add(request.RequestUri!.Query);
            return JsonResponse(queries.Count switch
            {
                1 => CandlePayload((januaryEnd, 10, 12, 9, 11, 0m)),
                2 => """{"s":"no_data","t":[]}""",
                3 => CandlePayload((march + 60, 10, 12, 9, 11, 42.0m), (march, 10, 12, 9, 11, 15),
                    (march, 10, 12, 9, 11, 15)),
                _ => throw new InvalidOperationException()
            });
        });
        using var client = new HttpClient(handler);
        using var provider = new FinnhubHistoricalDataProvider(ApiKey, client, runtimeOptions: new(18, 60, TimeSpan.FromMilliseconds(60)));
        var from = DateTimeOffset.FromUnixTimeSeconds(januaryEnd).AddMilliseconds(-1).ToOffset(TimeSpan.FromHours(2));
        var to = DateTimeOffset.FromUnixTimeSeconds(march + 60).AddMilliseconds(1);

        var result = await provider.AcquireIntradayAsync("msft", "1m", from, to);

        queries.Should().HaveCount(3);
        queries[0].Should().Contain($"from={januaryEnd}&to={januaryEnd}");
        queries[1].Should().Contain($"from={UnixSeconds(2024, 2, 1)}&to={EndOfDayUnixSeconds(2024, 2, 29)}");
        queries[2].Should().Contain($"from={march}&to={march + 60}");
        result.Windows.Select(w => w.NoData).Should().Equal(false, true, false);
        result.Windows.Select(w => w.Retained).Should().Equal(1, 0, 2);
        result.PriceBasis.Should().Be(HistoricalPriceBasis.Raw);
        result.Bars.Select(b => b.Volume).Should().Equal(0L, 15L, 42L);
        result.Bars.Select(b => b.Timestamp.ToUnixTimeSeconds()).Should().Equal(januaryEnd, march, march + 60);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CandleDecoder_RejectsConflictingDuplicateTimestamps(bool daily)
    {
        var time = UnixSeconds(2024, 1, 2);
        using var handler = new StubHttpMessageHandler(_ => JsonResponse(CandlePayload(
            (time, 10, 12, 9, 11, 0), (time, 10, 12, 9, 11, 1))));
        using var client = new HttpClient(handler);
        using var provider = new FinnhubHistoricalDataProvider(ApiKey, client);
        var instant = DateTimeOffset.FromUnixTimeSeconds(time);
        Func<Task> act = () => daily
            ? provider.GetDailyBarsAsync("MSFT", new DateOnly(2024, 1, 2), new DateOnly(2024, 1, 2))
            : provider.GetIntradayBarsAsync("MSFT", "5", instant, instant);

        await act.Should().ThrowAsync<DataProviderException>().WithMessage("*conflicting*");
    }

    [Fact]
    public async Task DailyCandles_RejectConflictingRowsOnOneSessionDate()
    {
        var time = UnixSeconds(2024, 1, 2);
        using var handler = new StubHttpMessageHandler(_ => JsonResponse(CandlePayload(
            (time, 10, 12, 9, 11, 1), (time + 1, 10, 12, 9, 10, 1))));
        using var client = new HttpClient(handler);
        using var provider = new FinnhubHistoricalDataProvider(ApiKey, client);
        var date = new DateOnly(2024, 1, 2);

        Func<Task> act = () => provider.GetDailyBarsAsync("MSFT", date, date);

        await act.Should().ThrowAsync<DataProviderException>().WithMessage("*session*");
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{\"s\":\"error\"}")]
    [InlineData(ValidRow)]
    public async Task IntradayFailure_DoesNotReleaseEarlierMonths(string second)
    {
        var calls = 0;
        using var handler = new StubHttpMessageHandler(_ => JsonResponse(++calls == 1 ? ValidRow : second));
        using var client = new HttpClient(handler);
        using var provider = new FinnhubHistoricalDataProvider(ApiKey, client, runtimeOptions: new(18, 60, TimeSpan.FromMilliseconds(60)));
        var start = DateTimeOffset.FromUnixTimeSeconds(UnixSeconds(2024, 1, 1));

        Func<Task> act = () => provider.GetIntradayBarsAsync("MSFT", "5", start, start.AddMonths(2));

        var failure = (await act.Should().ThrowAsync<DataProviderException>()).Which;
        failure.Data["FailedWindowStartUtc"].Should().Be(start.AddMonths(1));
        failure.Data["ValidatedWindows"].Should().BeOfType<FinnhubCandleWindow[]>().Which.Should().ContainSingle();
        calls.Should().Be(2);
    }

    [Fact]
    public async Task IntradayCancellation_StopsBeforeFollowingWindow()
    {
        using var cancellation = new CancellationTokenSource();
        using var handler = new StubHttpMessageHandler(_ =>
        {
            cancellation.Cancel();
            return JsonResponse(ValidRow);
        });
        using var client = new HttpClient(handler);
        using var provider = new FinnhubHistoricalDataProvider(ApiKey, client);
        var start = DateTimeOffset.FromUnixTimeSeconds(UnixSeconds(2024, 1, 1));

        Func<Task> act = () => provider.GetIntradayBarsAsync("MSFT", "5", start, start.AddMonths(2), cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        handler.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task IntradayInvalidRequests_FailBeforeHttp()
    {
        using var handler = new StubHttpMessageHandler(_ => throw new InvalidOperationException());
        using var client = new HttpClient(handler);
        using var provider = new FinnhubHistoricalDataProvider(ApiKey, client);
        var start = DateTimeOffset.FromUnixTimeSeconds(UnixSeconds(2024, 1, 1));

        foreach (var resolution in new[] { "D", "W", "M", "2min" })
        {
            Func<Task> invalid = () => provider.GetIntradayBarsAsync("MSFT", resolution, start, start);
            await invalid.Should().ThrowAsync<ArgumentException>();
        }
        Func<Task> reversed = () => provider.GetIntradayBarsAsync("MSFT", "5", start, start.AddSeconds(-1));
        Func<Task> excessive = () => provider.GetIntradayBarsAsync("MSFT", "5", start, start.AddYears(1));
        await reversed.Should().ThrowAsync<ArgumentException>();
        await excessive.Should().ThrowAsync<ArgumentException>();
        handler.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task DailyCandles_RejectAnEntirelyUnrelatedWindow()
    {
        using var handler = new StubHttpMessageHandler(_ => JsonResponse(ValidRow));
        using var client = new HttpClient(handler);
        using var provider = new FinnhubHistoricalDataProvider(ApiKey, client);
        var date = new DateOnly(2024, 1, 3);

        Func<Task> act = () => provider.GetDailyBarsAsync("MSFT", date, date);

        await act.Should().ThrowAsync<DataProviderException>().WithMessage("*requested window*");
    }

    [Fact]
    public async Task DailyCandles_CollapseIdenticalRowsWithoutInventingAdjustedVolume()
    {
        var time = UnixSeconds(2024, 1, 2);
        using var handler = new StubHttpMessageHandler(_ => JsonResponse(CandlePayload(
            (time, 10, 12, 9, 11, 0), (time, 10, 12, 9, 11, 0))));
        using var client = new HttpClient(handler);
        using var provider = new FinnhubHistoricalDataProvider(ApiKey, client);
        var date = new DateOnly(2024, 1, 2);

        var result = await provider.GetAdjustedDailyBarsAsync("MSFT", date, date);

        var bar = result.Should().ContainSingle().Which;
        bar.PriceBasis.Should().Be(HistoricalPriceBasis.SplitAdjusted);
        bar.Volume.Should().Be(0);
        bar.AdjustedVolume.Should().BeNull();
    }

    [Fact]
    public async Task IntradayThrottle_RetainsRetryAfterAndStopsBeforeNextMonth()
    {
        var calls = 0;
        using var handler = new StubHttpMessageHandler(_ =>
        {
            if (++calls == 1)
                return JsonResponse(ValidRow);
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(25));
            return response;
        });
        using var client = new HttpClient(handler);
        using var provider = new FinnhubHistoricalDataProvider(ApiKey, client, runtimeOptions: new(18, 60, TimeSpan.FromMilliseconds(60)));
        var start = DateTimeOffset.FromUnixTimeSeconds(UnixSeconds(2024, 1, 1));

        Func<Task> act = () => provider.GetIntradayBarsAsync("MSFT", "5", start, start.AddMonths(2));

        var failure = (await act.Should().ThrowAsync<RateLimitException>()).Which;
        failure.RetryAfter.Should().Be(TimeSpan.FromSeconds(25));
        failure.Data["FailedWindowStartUtc"].Should().Be(start.AddMonths(1));
        handler.CallCount.Should().Be(2);
    }

    private static long UnixSeconds(int year, int month, int day)
        => new DateTimeOffset(year, month, day, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();

    private static long EndOfDayUnixSeconds(int year, int month, int day)
        => new DateTimeOffset(new DateOnly(year, month, day).ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero).ToUnixTimeSeconds();

    private static string CandlePayload(params (long Timestamp, decimal Open, decimal High, decimal Low, decimal Close, decimal Volume)[] rows)
    {
        var timestamps = JoinValues(rows.Select(row => row.Timestamp));
        var opens = JoinValues(rows.Select(row => row.Open));
        var highs = JoinValues(rows.Select(row => row.High));
        var lows = JoinValues(rows.Select(row => row.Low));
        var closes = JoinValues(rows.Select(row => row.Close));
        var volumes = JoinValues(rows.Select(row => row.Volume));

        return $$"""
            {
              "c": [{{closes}}],
              "h": [{{highs}}],
              "l": [{{lows}}],
              "o": [{{opens}}],
              "s": "ok",
              "t": [{{timestamps}}],
              "v": [{{volumes}}]
            }
            """;
    }

    private static string JoinValues(IEnumerable<long> values)
        => string.Join(",", values.Select(value => value.ToString(CultureInfo.InvariantCulture)));

    private static string JoinValues(IEnumerable<decimal> values)
        => string.Join(",", values.Select(value => value.ToString(CultureInfo.InvariantCulture)));

    private static HttpResponseMessage JsonResponse(string json)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }
}
