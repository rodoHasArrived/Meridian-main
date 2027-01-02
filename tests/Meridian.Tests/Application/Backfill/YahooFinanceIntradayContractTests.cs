using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Domain.Models;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Adapters.YahooFinance;
using Xunit;

namespace Meridian.Tests.Backfill;

public sealed class YahooFinanceIntradayContractTests
{
    [Theory]
    [InlineData(DataGranularity.Minute1, 1)]
    [InlineData(DataGranularity.Minute15, 15)]
    [InlineData(DataGranularity.Hour1, 60)]
    public async Task YahooFinance_ParsesIntradayAggregates(
        DataGranularity granularity,
        int intervalMinutes)
    {
        var sessionDate = new DateOnly(2024, 1, 2);
        var sessionStart = new DateTimeOffset(2024, 1, 2, 14, 30, 0, TimeSpan.Zero);
        var timestamps = new[]
        {
            sessionStart.ToUnixTimeSeconds(),
            sessionStart.AddMinutes(intervalMinutes).ToUnixTimeSeconds()
        };

        var httpClient = CreateHttpClient(_ => CreateJsonResponse(
            BuildIntradayResponse(
                symbol: "AAPL",
                gmtOffsetSeconds: -5 * 3600,
                regularStartUnix: sessionStart.ToUnixTimeSeconds(),
                regularEndUnix: sessionStart.AddHours(7).ToUnixTimeSeconds(),
                timestamps: timestamps,
                opens: [100m, 101m],
                highs: [101m, 102m],
                lows: [99m, 100m],
                closes: [100.5m, 101.5m],
                volumes: [1000L, 1200L])));

        using var provider = new YahooFinanceHistoricalDataProvider(httpClient);

        var bars = await provider.GetAggregateBarsAsync("AAPL", granularity, sessionDate, sessionDate);

        bars.Should().HaveCount(2);
        bars.Should().AllSatisfy(bar =>
        {
            bar.Symbol.Should().Be("AAPL");
            bar.Source.Should().Be("yahoo");
            bar.Timeframe.Should().Be(granularity is DataGranularity.Hour1 ? AggregateTimeframe.Hour : AggregateTimeframe.Minute);
        });
        bars[0].StartTime.Should().Be(sessionStart);
        bars[0].EndTime.Should().Be(sessionStart.AddMinutes(intervalMinutes));
        bars[1].StartTime.Should().Be(sessionStart.AddMinutes(intervalMinutes));
        bars[1].EndTime.Should().Be(sessionStart.AddMinutes(intervalMinutes * 2));
    }

    [Fact]
    public async Task YahooFinance_Minute1Backfill_ChunksRequestsIntoEightDayWindows()
    {
        var requestedUris = new List<Uri>();
        var httpClient = CreateHttpClient(request =>
        {
            requestedUris.Add(request.RequestUri!);
            return CreateJsonResponse(
                BuildIntradayResponse(
                    symbol: "AAPL",
                    gmtOffsetSeconds: -5 * 3600,
                    regularStartUnix: new DateTimeOffset(2024, 1, 2, 14, 30, 0, TimeSpan.Zero).ToUnixTimeSeconds(),
                    regularEndUnix: new DateTimeOffset(2024, 1, 2, 21, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds(),
                    timestamps: [new DateTimeOffset(2024, 1, 2, 14, 30, 0, TimeSpan.Zero).ToUnixTimeSeconds()],
                    opens: [100m],
                    highs: [101m],
                    lows: [99m],
                    closes: [100.5m],
                    volumes: [1000L]));
        });

        using var provider = new YahooFinanceHistoricalDataProvider(httpClient);

        await provider.GetAggregateBarsAsync(
            "AAPL",
            DataGranularity.Minute1,
            new DateOnly(2024, 1, 1),
            new DateOnly(2024, 1, 10));

        requestedUris.Should().HaveCount(2);
        requestedUris.Should().OnlyContain(uri => uri.Query.Contains("interval=1m", StringComparison.OrdinalIgnoreCase));
        requestedUris.Should().OnlyContain(uri => uri.Query.Contains("includePrePost=false", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task YahooFinance_Hour4Rollup_KeepsTrailingPartialSessionBucket()
    {
        var sessionStart = new DateTimeOffset(2024, 1, 2, 14, 30, 0, TimeSpan.Zero);
        var timestamps = Enumerable.Range(0, 7)
            .Select(i => sessionStart.AddHours(i).ToUnixTimeSeconds())
            .ToArray();

        var httpClient = CreateHttpClient(_ => CreateJsonResponse(
            BuildIntradayResponse(
                symbol: "AAPL",
                gmtOffsetSeconds: -5 * 3600,
                regularStartUnix: sessionStart.ToUnixTimeSeconds(),
                regularEndUnix: sessionStart.AddHours(6).AddMinutes(30).ToUnixTimeSeconds(),
                timestamps: timestamps,
                opens: [100m, 101m, 102m, 103m, 104m, 105m, 106m],
                highs: [101m, 102m, 103m, 104m, 105m, 106m, 107m],
                lows: [99m, 100m, 101m, 102m, 103m, 104m, 105m],
                closes: [100.5m, 101.5m, 102.5m, 103.5m, 104.5m, 105.5m, 106.5m],
                volumes: [100L, 110L, 120L, 130L, 140L, 150L, 160L])));

        using var provider = new YahooFinanceHistoricalDataProvider(httpClient);

        var bars = await provider.GetAggregateBarsAsync(
            "AAPL",
            DataGranularity.Hour4,
            new DateOnly(2024, 1, 2),
            new DateOnly(2024, 1, 2));

        bars.Should().HaveCount(2);

        bars[0].StartTime.Should().Be(sessionStart);
        bars[0].EndTime.Should().Be(sessionStart.AddHours(4));
        bars[0].Open.Should().Be(100m);
        bars[0].High.Should().Be(104m);
        bars[0].Low.Should().Be(99m);
        bars[0].Close.Should().Be(103.5m);
        bars[0].Volume.Should().Be(460L);

        bars[1].StartTime.Should().Be(sessionStart.AddHours(4));
        bars[1].EndTime.Should().Be(sessionStart.AddHours(6).AddMinutes(30));
        bars[1].Open.Should().Be(104m);
        bars[1].High.Should().Be(107m);
        bars[1].Low.Should().Be(103m);
        bars[1].Close.Should().Be(106.5m);
        bars[1].Volume.Should().Be(450L);
        Assert.False(bars[0].IsPartial);
        Assert.True(bars[1].IsPartial);
        Assert.Equal(450m, bars[1].TradedQuantity);
        Assert.True(bars[1].VwapUnavailable);
    }

    private static readonly DateOnly Day = new(2024, 1, 2);
    private static readonly DateTimeOffset Open = new(2024, 1, 2, 14, 30, 0, TimeSpan.Zero);

    private static string Hourly(int[] hours, string volumes = "[0.50,1.25,2.75,0]", int duration = 4,
        DateTimeOffset? start = null, long offset = -18000)
    {
        var anchor = start ?? Open;
        var values = hours.Select(h => 100m + h).ToArray();
        return BuildIntradayResponse("AAPL", offset, anchor.ToUnixTimeSeconds(), anchor.AddHours(duration).ToUnixTimeSeconds(),
            hours.Select(h => anchor.AddHours(h).ToUnixTimeSeconds()).ToArray(),
            values, values, values, values, [987654321]).Replace("[987654321]", volumes, StringComparison.Ordinal);
    }

    private static async Task<IReadOnlyList<AggregateBar>> Read(string body, DataGranularity granularity = DataGranularity.Hour4,
        DateTimeOffset? now = null)
    {
        using var http = CreateHttpClient(_ => CreateJsonResponse(body));
        using var provider = new YahooFinanceHistoricalDataProvider(http)
        {
            Clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(now ?? Open.AddDays(1))
        };
        return await provider.GetAggregateBarsAsync("AAPL", granularity, Day, Day);
    }

    [Fact]
    public async Task FractionalVolumeSurvivesSortingDeduplicationAndPayloadConversion()
    {
        var body = Hourly([3, 0, 2, 1, 1], "[0,0.5,2.75,1.25,1.25]");
        var bars = await Read(body, DataGranularity.Hour1);
        Assert.Equal(4, bars.Count);
        Assert.Equal(0.50m, bars[0].TradedQuantity);
        Assert.Equal(0m, bars[3].TradedQuantity);
        var bar = Assert.Single(await Read(body));
        Assert.Equal(100m, bar.Open);
        Assert.Equal(103m, bar.Close);
        Assert.False(bar.IsPartial);
        Assert.Equal(4L, bar.Volume);
        Assert.Equal(4.5m, bar.TradedQuantity);
        Assert.True(bar.VwapUnavailable);
        var evt = Meridian.Domain.Events.MarketEvent.AggregateBar(bar.EndTime, bar.Symbol, bar, bar.Source);
        var payload = Assert.IsType<Meridian.Contracts.Domain.Models.AggregateBarPayload>(evt.Payload);
        Assert.Equal(4.5m, payload.TradedQuantity);
        Assert.True(payload.VwapUnavailable);
    }

    [Fact]
    public void VwapUsesExactWeightsAndRequiresEveryPositiveQuantityPrice()
    {
        decimal[] quantities = [0.50m, 1.25m, 2.75m, 0m];
        var rows = quantities.Select((q, i) =>
        {
            var price = 100m + 10m * i;
            return new AggregateBar("ABC", Open.AddHours(i), Open.AddHours(i + 1), price, price, price, price,
                (long)q, price, Timeframe: AggregateTimeframe.Hour, Source: "yahoo")
            {
                ExactVolume = q,
                VwapUnavailable = q == 0m
            };
        }).ToArray();
        var result = YahooFinanceHistoricalDataProvider.BuildRolledBar(rows);
        Assert.Equal(4.5m, result.TradedQuantity);
        Assert.Equal(517.50m, result.Vwap * result.TradedQuantity);
        Assert.Equal(115m, result.Vwap);
        Assert.False(result.VwapUnavailable);
        rows[1] = rows[1] with { VwapUnavailable = true };
        Assert.True(YahooFinanceHistoricalDataProvider.BuildRolledBar(rows).VwapUnavailable);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task MissingHourRejectsWindowAtExpectedTimestamp(int missing)
    {
        var hours = Enumerable.Range(0, 4).Where(i => i != missing).ToArray();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Read(Hourly(hours, "[1000,1100,1000]")));
        Assert.Contains($"{Open.AddHours(missing):O}", error.Message);
    }

    [Theory]
    [InlineData("[1,2,3]")]
    [InlineData("[1,2,3,-0.5]")]
    [InlineData("[1,2,3,1e-29]")]
    [InlineData("[100,1e-28,0,0]")]
    [InlineData("[1,2,3,9223372036854775808]")]
    [InlineData("[1,2,3,9223372036854775807]")]
    public async Task MalformedInexactAndOverflowingVolumeAreRejected(string volumes)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => Read(Hourly([0, 1, 2, 3], volumes)));
    }

    [Fact]
    public async Task MissingVolumeIsDistinctFromMissingIntervalAndZero()
    {
        var missing = Assert.Single(await Read(Hourly([0, 1, 2, 3], "[1000,null,1100,1000]")));
        Assert.False(missing.IsPartial);
        Assert.Null(missing.TradedQuantity);
        Assert.True(missing.VwapUnavailable);
        var zero = Assert.Single(await Read(Hourly([0, 1, 2, 3], "[0,0,0,0]")));
        Assert.Equal(0m, zero.TradedQuantity);
        Assert.True(zero.VwapUnavailable);
    }

    [Fact]
    public async Task InvalidPricesFailWithTimestampAndConflictingDuplicatesFail()
    {
        var body = Hourly([0, 1, 2, 3]);
        foreach (var invalid in new[] { "null", "0", "104" })
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Read(body.Replace("\"open\":[100,101", $"\"open\":[100,{invalid}", StringComparison.Ordinal)));
            Assert.Contains($"{Open.AddHours(1):O}", error.Message);
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => Read(Hourly([0, 1, 1, 2, 3], "[1,2,3,4,5]")));
    }

    [Fact]
    public async Task LiveFourthHourAndUnverifiedAnchorDoNotCertifyTotals()
    {
        var body = Hourly([0, 1, 2, 3]);
        var live = Assert.Single(await Read(body, now: Open.AddMinutes(225)));
        var unknown = Assert.Single(await Read(body.Replace("currentTradingPeriod", "absent", StringComparison.Ordinal)));
        foreach (var bar in new[] { live, unknown })
        {
            Assert.True(bar.IsPartial);
            Assert.Null(bar.TradedQuantity);
            Assert.True(bar.VwapUnavailable);
        }
    }

    [Fact]
    public async Task SydneySessionIsRequestedAcrossUtcMidnight()
    {
        var start = new DateTimeOffset(2024, 1, 1, 23, 0, 0, TimeSpan.Zero);
        using var http = CreateHttpClient(request =>
        {
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query);
            Assert.True(long.Parse(query["period1"]!) <= start.ToUnixTimeSeconds());
            Assert.Equal("60m", query["interval"]);
            return CreateJsonResponse(Hourly([0, 1, 2, 3], start: start, offset: 39600));
        });
        using var provider = new YahooFinanceHistoricalDataProvider(http);
        var bar = Assert.Single(await provider.GetAggregateBarsAsync("AAPL", DataGranularity.Hour4, Day, Day));
        Assert.Equal(start, bar.StartTime);
        Assert.False(bar.IsPartial);
    }

    [Fact]
    public async Task CancelledRequestNeverReturnsBars()
    {
        using var cancel = new CancellationTokenSource();
        using var http = CreateHttpClient(_ =>
        {
            cancel.Cancel();
            return CreateJsonResponse(Hourly([0, 1, 2, 3]));
        });
        using var provider = new YahooFinanceHistoricalDataProvider(http);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            provider.GetAggregateBarsAsync("AAPL", DataGranularity.Hour4, Day, Day, cancel.Token));
    }

    [Fact]
    public async Task DeclaredBreakSeparatesTwoShortSessions()
    {
        var json = System.Text.Json.Nodes.JsonNode.Parse(Hourly([0, 1, 3, 4]))!;
        var meta = json["chart"]!["result"]![0]!["meta"]!.AsObject();
        meta.Remove("currentTradingPeriod");
        var periods = new[] { 0, 3 }.Select(i => new
        {
            start = Open.AddHours(i).ToUnixTimeSeconds(),
            end = Open.AddHours(i + 2).ToUnixTimeSeconds()
        }).ToArray();
        meta["tradingPeriods"] = JsonSerializer.SerializeToNode(new { regular = new[] { periods } });
        var bars = await Read(json.ToJsonString());
        Assert.Equal(2, bars.Count);
        Assert.All(bars, bar => Assert.True(bar.IsPartial));
        Assert.Equal(1.75m, bars[0].TradedQuantity);
        Assert.Equal(2.75m, bars[1].TradedQuantity);
        Assert.Equal(Open.AddHours(3), bars[1].StartTime);
    }

    [Fact]
    public async Task EmptySecondChunkCannotCertifyTheFirstChunk()
    {
        var calls = 0;
        using var http = CreateHttpClient(request =>
        {
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query);
            var seconds = long.Parse(query["period2"]!) - long.Parse(query["period1"]!);
            Assert.InRange(seconds, 1, 730L * 86400);
            return CreateJsonResponse(++calls == 1 ? Hourly([0, 1, 2, 3]) : """{"chart":{"result":[]}}""");
        });
        using var provider = new YahooFinanceHistoricalDataProvider(http);
        await Assert.ThrowsAsync<Meridian.Core.Exceptions.DataProviderException>(() =>
            provider.GetAggregateBarsAsync("AAPL", DataGranularity.Hour4, Day, Day.AddDays(728)));
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData("\"symbol\":\"OTHER\"")]
    [InlineData("\"dataGranularity\":\"30m\"")]
    public async Task WrongInstrumentOrIntervalRejectsRollup(string field)
    {
        var body = Hourly([0, 1, 2, 3]).Replace("\"symbol\":\"AAPL\"", field, StringComparison.Ordinal);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Read(body));
    }

    private static HttpClient CreateHttpClient(Func<HttpRequestMessage, HttpResponseMessage> responder)
        => new(new CallbackHttpMessageHandler(responder));

    private static HttpResponseMessage CreateJsonResponse(string content, HttpStatusCode statusCode = HttpStatusCode.OK)
        => new(statusCode)
        {
            Content = new StringContent(content, Encoding.UTF8, "application/json")
        };

    private static string BuildIntradayResponse(
        string symbol,
        long gmtOffsetSeconds,
        long regularStartUnix,
        long regularEndUnix,
        long[] timestamps,
        decimal[] opens,
        decimal[] highs,
        decimal[] lows,
        decimal[] closes,
        long[] volumes)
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
                            gmtoffset = gmtOffsetSeconds,
                            currentTradingPeriod = new
                            {
                                regular = new
                                {
                                    start = regularStartUnix,
                                    end = regularEndUnix,
                                    gmtoffset = gmtOffsetSeconds
                                }
                            }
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
                            }
                        }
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
