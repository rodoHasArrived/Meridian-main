using System.IO.Compression;
using System.Text;
using FluentAssertions;
using Meridian.DataIntegration.Historical;
using Meridian.Storage.Policies;
using Xunit;

namespace Meridian.Tests.DataIntegration.Historical;

/// <summary>
/// Tests for <see cref="HistoricalDataQueryService.GetBarsAsync"/> which aggregates
/// stored trade events into OHLCV bars used by the live-quotes price chart.
/// </summary>
public sealed class HistoricalDataQueryServiceBarsTests : IDisposable
{
    private readonly string _root;
    private readonly HistoricalDataQueryService _service;

    public HistoricalDataQueryServiceBarsTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "meridian-bars-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _service = new HistoricalDataQueryService(_root);
    }

    [Fact]
    public async Task StoredExactTrades_MixedWithWholeUnits_PreserveTotalsVwapAndCoverageAcrossReaders()
    {
        var start = new DateTimeOffset(2026, 12, 7, 14, 30, 0, TimeSpan.Zero);
        var first = BuildTradeJson("SPY", start, 10m, 0, "POLYGON")
            .Replace("\"size\":0", "\"size\":0,\"exactSize\":0.5");
        var second = BuildTradeJson("SPY", start.AddMinutes(1), 20m, 1, "POLYGON")
            .Replace("\"size\":1", "\"size\":1,\"exactSize\":1.25");
        var legacy = BuildTradeJson("SPY", start.AddMinutes(2), 15m, 2, "POLYGON");
        WriteJsonl("SPY", "2026-12-07", [first, second, legacy]);
        var cache = Directory.CreateTempSubdirectory("trade-chart-").FullName;
        try
        {
            for (var pass = 0; pass < 2; pass++)
            {
                var reader = new HistoricalDataQueryService(_root, null, cache);
                var result = await reader.GetBarsAsync(new HistoricalBarsQuery("SPY", 5));
                result.Success.Should().BeTrue();
                var bar = result.Bars.Should().ContainSingle().Subject;
                bar.Volume.Should().Be(3.75m);
                bar.Vwap.Should().Be(16m);
                bar.ExactSizeTradeCount.Should().Be(2);
                bar.TradeCount.Should().Be(3);
            }
        }
        finally
        {
            Directory.Delete(cache, recursive: true);
        }
    }

    [Fact]
    public async Task ClosedPairRange_PreservesDecimalVolumeAndCoverageInBothBinaryCaches()
    {
        const string pair = "SYN/USD";
        var segment = JsonlStoragePolicy.SymbolPathSegment(pair);
        var at = new DateTimeOffset(2024, 6, 3, 14, 30, 0, TimeSpan.Zero);
        var fractional = BuildTradeJson(pair, at, 10m, 0, "ALPACA")
            .Replace("\"size\":0", "\"size\":0,\"exactSize\":0.5", StringComparison.Ordinal);
        WriteJsonl(segment, "2024-06-03", [fractional, BuildTradeJson(pair, at.AddSeconds(1), 25m, 1, "ALPACA")]);
        WriteJsonlGz(segment, "2024-06-04", [BuildTradeJson(pair, at.AddDays(1), 30m, 1, "ALPACA")
            .Replace("\"size\":1", "\"size\":1,\"exactSize\":1.000000001", StringComparison.Ordinal)]);
        var query = new HistoricalBarsQuery(pair, 1, new(2024, 6, 3), new(2024, 6, 4)) { UseEncodedSymbolPath = true };
        var original = await _service.GetBarsAsync(query);
        original.Success.Should().BeTrue();
        original.Bars.Select(b => b.Volume).Should().Equal(1.5m, 1.000000001m);
        original.Bars.Select(b => b.Vwap).Should().Equal(20m, 30m);
        original.Bars.Select(b => b.ExactSizeTradeCount).Should().Equal(1, 1);
        original.Bars.Select(b => b.TradeCount).Should().Equal(2, 1);
        Directory.GetFiles(_root, "*.minutes", SearchOption.AllDirectories).Should().HaveCount(2);
        Directory.GetFiles(_root, "*.chart").Should().ContainSingle();

        // A fresh reader reopens the chart. Changing the interval then forces a
        // fold from the daily minute sidecars rather than the chart snapshot.
        foreach (var interval in new[] { 1, 5 })
        {
            var reopened = await new HistoricalDataQueryService(_root).GetBarsAsync(query with { IntervalMinutes = interval });
            reopened.Success.Should().BeTrue();
            reopened.Bars.Should().Equal(original.Bars);
        }
    }

    [Fact]
    public async Task StoredPair_UsesOneEncodedDirectoryAndMatchesTheLiteralProviderSymbol()
    {
        const string pair = "SYN/USD";
        var start = new DateTimeOffset(2026, 12, 7, 14, 30, 0, TimeSpan.Zero);
        var pathSymbol = JsonlStoragePolicy.SymbolPathSegment(pair);
        pathSymbol.Should().NotContain("/");
        WriteJsonl(pathSymbol, "2026-12-07", [
            BuildTradeJson(pair, start, 25m, 0, "ALPACA").Replace("\"size\":0", "\"size\":0,\"exactSize\":1E-9"),
            BuildTradeJson("SYNUSD", start, 50m, 8, "ALPACA")
        ]);
        var result = await _service.GetBarsAsync(new HistoricalBarsQuery(pair, 1) { UseEncodedSymbolPath = true });
        result.Symbol.Should().Be(pair);
        var bar = result.Bars.Should().ContainSingle().Subject;
        bar.Volume.Should().Be(0.000000001m);
        bar.Vwap.Should().Be(25m);
        bar.ExactSizeTradeCount.Should().Be(1);
        bar.TradeCount.Should().Be(1);

        var records = await _service.QueryAsync(new HistoricalDataQuery(pair) { UseEncodedSymbolPath = true });
        records.Records.Should().ContainSingle().Which.Symbol.Should().Be(pair);
        var range = _service.GetDateRange(pair, useEncodedSymbolPath: true);
        range.Symbol.Should().Be(pair);
        range.EarliestDate.Should().Be(new DateOnly(2026, 12, 7));
        _service.GetAvailableSymbols().Should().ContainSingle().Which.Should().Be(pair);
    }

    [Fact]
    public void StoredSymbols_IncludeValidLongOptionsAndHideNonCanonicalPaths()
    {
        const string contract = "ABCDEF261218C00025000";
        WriteJsonl(contract, "2026-12-07", ["{}"]);
        WriteJsonl("NOTANOPTIONXXXXXXXXXX", "2026-12-07", ["{}"]);
        WriteJsonl(JsonlStoragePolicy.SymbolPathSegment("../USD"), "2026-12-07", ["{}"]);
        WriteJsonl(JsonlStoragePolicy.SymbolPathSegment("AA/BB/CC"), "2026-12-07", ["{}"]);
        _service.GetAvailableSymbols().Should().Equal(contract);
    }

    [Theory]
    [InlineData("../A")]
    [InlineData("ABC/DEF/GHI")]
    [InlineData("ABC%2FDEF")]
    [InlineData("ABCDEFGHIJKLMNOP/USD")]
    public async Task MarketPairOptIn_RejectsNonPairs(string symbol)
    {
        var read = () => _service.GetBarsAsync(new HistoricalBarsQuery(symbol, 1) { UseEncodedSymbolPath = true });
        await read.Should().ThrowAsync<ArgumentException>();
    }

    [Theory]
    [InlineData("-0.5")]
    [InlineData("\"unavailable\"")]
    [InlineData("1E-42")]
    [InlineData("1.12345678901234567890123456789")]
    [InlineData("1,\"exactSize\":2")]
    public async Task InvalidExactQuantity_NeverFallsBackToTheIntegerProjection(string badValue)
    {
        var print = BuildTradeJson("SPY", new DateTimeOffset(2026, 12, 7, 14, 30, 0, TimeSpan.Zero), 25m, 1);
        WriteJsonl("SPY", "2026-12-07", [print.Replace("\"size\":1", $"\"size\":1,\"exactSize\":{badValue}")]);
        var result = await _service.GetBarsAsync(new HistoricalBarsQuery("SPY", 1));
        result.Success.Should().BeFalse();
        result.Bars.Should().BeEmpty();
        result.FileFailures.Should().ContainSingle();
    }

    [Fact]
    public async Task GetBarsAsync_WithNoFiles_ReturnsEmptyResult()
    {
        var result = await _service.GetBarsAsync(new HistoricalBarsQuery("AAPL", IntervalMinutes: 5));

        result.Success.Should().BeTrue();
        result.Symbol.Should().Be("AAPL");
        result.Bars.Should().BeEmpty();
        result.TotalBars.Should().Be(0);
    }

    [Fact]
    public async Task GetBarsAsync_AggregatesTradesIntoOhlcvBuckets()
    {
        var symbol = "AAPL";
        var bucketStart = new DateTimeOffset(2024, 06, 03, 14, 30, 0, TimeSpan.Zero);
        var lines = new[]
        {
            BuildTradeJson(symbol, bucketStart, 100.00m, 10),
            BuildTradeJson(symbol, bucketStart.AddMinutes(1), 101.50m, 5),
            BuildTradeJson(symbol, bucketStart.AddMinutes(2), 99.25m, 7),
            BuildTradeJson(symbol, bucketStart.AddMinutes(4), 100.75m, 3),
            // Next bucket
            BuildTradeJson(symbol, bucketStart.AddMinutes(5), 102.00m, 4),
            BuildTradeJson(symbol, bucketStart.AddMinutes(7), 103.50m, 8),
        };
        WriteJsonl(symbol, "2024-06-03", lines);

        var result = await _service.GetBarsAsync(new HistoricalBarsQuery(
            Symbol: symbol,
            IntervalMinutes: 5,
            From: new DateOnly(2024, 06, 03),
            To: new DateOnly(2024, 06, 03)));

        result.Success.Should().BeTrue();
        result.Bars.Should().HaveCount(2);

        var first = result.Bars[0];
        first.Start.Should().Be(bucketStart);
        first.Open.Should().Be(100.00m);
        first.High.Should().Be(101.50m);
        first.Low.Should().Be(99.25m);
        first.Close.Should().Be(100.75m);
        first.Volume.Should().Be(25);
        first.TradeCount.Should().Be(4);
        // VWAP = (100*10 + 101.5*5 + 99.25*7 + 100.75*3) / 25
        first.Vwap.Should().BeApproximately(100.18m, 0.001m);

        var second = result.Bars[1];
        second.Start.Should().Be(bucketStart.AddMinutes(5));
        second.Open.Should().Be(102.00m);
        second.High.Should().Be(103.50m);
        second.Low.Should().Be(102.00m);
        second.Close.Should().Be(103.50m);
        second.Volume.Should().Be(12);
        second.TradeCount.Should().Be(2);
    }

    [Fact]
    public async Task GetBarsAsync_FiltersByDateRange()
    {
        var symbol = "MSFT";
        WriteJsonl(symbol, "2024-06-01", new[]
        {
            BuildTradeJson(symbol, new DateTimeOffset(2024, 06, 01, 10, 0, 0, TimeSpan.Zero), 50m, 1),
        });
        WriteJsonl(symbol, "2024-06-05", new[]
        {
            BuildTradeJson(symbol, new DateTimeOffset(2024, 06, 05, 10, 0, 0, TimeSpan.Zero), 51m, 1),
        });
        WriteJsonl(symbol, "2024-06-10", new[]
        {
            BuildTradeJson(symbol, new DateTimeOffset(2024, 06, 10, 10, 0, 0, TimeSpan.Zero), 52m, 1),
        });

        var result = await _service.GetBarsAsync(new HistoricalBarsQuery(
            Symbol: symbol,
            IntervalMinutes: 60,
            From: new DateOnly(2024, 06, 04),
            To: new DateOnly(2024, 06, 06)));

        result.Bars.Should().HaveCount(1);
        result.Bars[0].Open.Should().Be(51m);
    }

    [Fact]
    public async Task GetBarsAsync_IgnoresNonTradeEvents()
    {
        var symbol = "TSLA";
        var ts = new DateTimeOffset(2024, 06, 03, 14, 0, 0, TimeSpan.Zero);
        WriteJsonl(symbol, "2024-06-03", new[]
        {
            BuildTradeJson(symbol, ts, 200m, 5),
            BuildHeartbeatJson(ts.AddSeconds(1)),
            BuildBboJson(symbol, ts.AddSeconds(2), bid: 199.95m, ask: 200.05m),
            BuildTradeJson(symbol, ts.AddSeconds(3), 200.10m, 2),
        });

        var result = await _service.GetBarsAsync(new HistoricalBarsQuery(symbol, IntervalMinutes: 5));

        result.Bars.Should().HaveCount(1);
        result.Bars[0].TradeCount.Should().Be(2);
        result.Bars[0].Volume.Should().Be(7);
    }

    [Fact]
    public async Task GetBarsAsync_ReadsGzippedFiles()
    {
        var symbol = "NVDA";
        var ts = new DateTimeOffset(2024, 06, 03, 13, 0, 0, TimeSpan.Zero);
        var lines = new[]
        {
            BuildTradeJson(symbol, ts, 900m, 1),
            BuildTradeJson(symbol, ts.AddMinutes(1), 905m, 1),
        };
        WriteJsonlGz(symbol, "2024-06-03", lines);

        var result = await _service.GetBarsAsync(new HistoricalBarsQuery(symbol, IntervalMinutes: 15));

        result.Bars.Should().HaveCount(1);
        result.Bars[0].High.Should().Be(905m);
        result.Bars[0].Low.Should().Be(900m);
    }

    [Fact]
    public async Task GetBarsAsync_FiltersBySymbol_IgnoresOtherSymbolsInSameFile()
    {
        var ts = new DateTimeOffset(2024, 06, 03, 12, 0, 0, TimeSpan.Zero);
        // Write a flat file with mixed symbols (Flat convention picks files by name match too).
        var path = Path.Combine(_root, "QQQ_AAPL_2024-06-03.jsonl");
        File.WriteAllLines(path, new[]
        {
            BuildTradeJson("QQQ", ts, 350m, 10),
            BuildTradeJson("AAPL", ts, 180m, 5),
            BuildTradeJson("QQQ", ts.AddSeconds(30), 351m, 4),
        });

        var result = await _service.GetBarsAsync(new HistoricalBarsQuery("QQQ", IntervalMinutes: 1));

        result.Bars.Should().HaveCount(1);
        result.Bars[0].Volume.Should().Be(14);
        result.Bars[0].TradeCount.Should().Be(2);
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 3)]
    [InlineData(100, 10)]
    public async Task GetBarsAsync_StopsReadingOnceTheReturnedBarsAreComplete(int maxBars, int expectedFiles)
    {
        for (var day = 1; day <= 10; day++)
        {
            var at = new DateTimeOffset(2024, 06, day, 13, 0, 0, TimeSpan.Zero);
            WriteJsonlGz("NVDA", $"2024-06-{day:00}", [BuildTradeJson("NVDA", at, 900m + day, 1)]);
        }

        var limited = await _service.GetBarsAsync(new HistoricalBarsQuery("NVDA", IntervalMinutes: 60, MaxBars: maxBars));
        var all = await _service.GetBarsAsync(new HistoricalBarsQuery("NVDA", IntervalMinutes: 60, MaxBars: 1_000));

        limited.Bars.Should().BeEquivalentTo(all.Bars.Take(maxBars), options => options.WithStrictOrdering());
        limited.FilesProcessed.Should().Be(expectedFiles);
        limited.TotalFiles.Should().Be(10);
    }

    [Fact]
    public async Task GetBarsAsync_RejectsInvalidIntervalMinutes()
    {
        await FluentActions
            .Invoking(() => _service.GetBarsAsync(new HistoricalBarsQuery("AAPL", IntervalMinutes: 0)))
            .Should()
            .ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task GetBarsAsync_SingleSourceAdjustedSeries_CarriesSourceAndRegime()
    {
        var symbol = "AAPL";
        var ts = new DateTimeOffset(2024, 06, 03, 14, 30, 0, TimeSpan.Zero);
        WriteJsonl(symbol, "2024-06-03", new[]
        {
            BuildTradeJson(symbol, ts, 100m, 10, source: "stooq", isAdjusted: true),
            BuildTradeJson(symbol, ts.AddMinutes(1), 101m, 5, source: "stooq", isAdjusted: true),
            BuildTradeJson(symbol, ts.AddMinutes(6), 102m, 4, source: "stooq", isAdjusted: true),
        });

        var result = await _service.GetBarsAsync(new HistoricalBarsQuery(symbol, IntervalMinutes: 5));

        result.Bars.Should().HaveCount(2);
        result.Bars.Should().OnlyContain(bar => bar.Source == "stooq" && bar.IsAdjusted == true);
        result.Sources.Should().Equal("stooq");
    }

    [Fact]
    public async Task GetBarsAsync_MixedSourceBucket_ReportsMixedSentinelAndNullRegime()
    {
        var symbol = "MSFT";
        var ts = new DateTimeOffset(2024, 06, 03, 15, 0, 0, TimeSpan.Zero);
        WriteJsonl(symbol, "2024-06-03", new[]
        {
            // First bucket mixes two vendors and two regimes.
            BuildTradeJson(symbol, ts, 50m, 1, source: "ALPACA", isAdjusted: false),
            BuildTradeJson(symbol, ts.AddMinutes(1), 51m, 1, source: "IB", isAdjusted: true),
            // Second bucket stays single-vendor, single-regime.
            BuildTradeJson(symbol, ts.AddMinutes(5), 52m, 1, source: "ALPACA", isAdjusted: false),
        });

        var result = await _service.GetBarsAsync(new HistoricalBarsQuery(symbol, IntervalMinutes: 5));

        result.Bars.Should().HaveCount(2);
        result.Bars[0].Source.Should().Be(HistoricalBarPoint.MixedSources);
        result.Bars[0].IsAdjusted.Should().BeNull("a bucket mixing regimes cannot honestly claim one");
        result.Bars[1].Source.Should().Be("ALPACA");
        result.Bars[1].IsAdjusted.Should().BeFalse();
        result.Sources.Should().Equal("ALPACA", "IB");
    }

    [Fact]
    public async Task GetBarsAsync_UnlabeledTrades_PropagateNullProvenance()
    {
        var symbol = "TSLA";
        var ts = new DateTimeOffset(2024, 06, 03, 14, 0, 0, TimeSpan.Zero);
        WriteJsonl(symbol, "2024-06-03", new[]
        {
            // No source stamp at all, and the at-rest UNKNOWN sentinel; neither declares a regime.
            BuildTradeJson(symbol, ts, 200m, 5),
            BuildTradeJson(symbol, ts.AddMinutes(1), 201m, 2, source: "UNKNOWN"),
        });

        var result = await _service.GetBarsAsync(new HistoricalBarsQuery(symbol, IntervalMinutes: 5));

        result.Bars.Should().HaveCount(1);
        result.Bars[0].Source.Should().BeNull("no contributing event carried provenance");
        result.Bars[0].IsAdjusted.Should().BeNull("no contributing event declared a regime");
        result.Sources.Should().BeEmpty();
    }

    [Fact]
    public async Task GetBarsAsync_LabeledAndUnlabeledEventsInOneBucket_ReportMixed()
    {
        var symbol = "NVDA";
        var ts = new DateTimeOffset(2024, 06, 03, 13, 0, 0, TimeSpan.Zero);
        WriteJsonl(symbol, "2024-06-03", new[]
        {
            BuildTradeJson(symbol, ts, 900m, 1, source: "ALPACA"),
            BuildTradeJson(symbol, ts.AddMinutes(1), 901m, 1),
        });

        var result = await _service.GetBarsAsync(new HistoricalBarsQuery(symbol, IntervalMinutes: 5));

        result.Bars.Should().HaveCount(1);
        result.Bars[0].Source.Should().Be(
            HistoricalBarPoint.MixedSources,
            "a bucket folding labeled and unlabeled events cannot honestly claim the single label");
        result.Sources.Should().Equal("ALPACA");
    }

    [Fact]
    public async Task GetBarsAsync_ConflictingRegimesWithinSingleSource_CollapseRegimeToNull()
    {
        var symbol = "QQQ";
        var ts = new DateTimeOffset(2024, 06, 03, 12, 0, 0, TimeSpan.Zero);
        WriteJsonl(symbol, "2024-06-03", new[]
        {
            BuildTradeJson(symbol, ts, 350m, 1, source: "stooq", isAdjusted: true),
            BuildTradeJson(symbol, ts.AddMinutes(1), 351m, 1, source: "stooq", isAdjusted: false),
        });

        var result = await _service.GetBarsAsync(new HistoricalBarsQuery(symbol, IntervalMinutes: 5));

        result.Bars.Should().HaveCount(1);
        result.Bars[0].Source.Should().Be("stooq", "the vendor is uniform even though the regime is not");
        result.Bars[0].IsAdjusted.Should().BeNull();
        result.Sources.Should().Equal("stooq");
    }

    private void WriteJsonl(string symbol, string isoDate, IEnumerable<string> lines)
    {
        var dir = Path.Combine(_root, symbol);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"{symbol}_{isoDate}.jsonl");
        File.WriteAllLines(path, lines);
    }

    private void WriteJsonlGz(string symbol, string isoDate, IEnumerable<string> lines)
    {
        var dir = Path.Combine(_root, symbol);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"{symbol}_{isoDate}.jsonl.gz");
        var content = string.Join('\n', lines) + "\n";
        using var fs = File.Create(path);
        using var gz = new GZipStream(fs, CompressionLevel.Fastest);
        var bytes = Encoding.UTF8.GetBytes(content);
        gz.Write(bytes, 0, bytes.Length);
    }

    private static string BuildTradeJson(
        string symbol,
        DateTimeOffset ts,
        decimal price,
        long size,
        string? source = null,
        bool? isAdjusted = null)
    {
        var iso = ts.ToString("o");
        var sourceProperty = source is null ? string.Empty : $"\"source\":\"{source}\",";
        var adjustedProperty = isAdjusted is null ? string.Empty : $",\"isAdjusted\":{(isAdjusted.Value ? "true" : "false")}";
        return $"{{\"timestamp\":\"{iso}\",\"symbol\":\"{symbol}\",\"type\":3,{sourceProperty}" +
               $"\"payload\":{{\"kind\":\"trade\",\"timestamp\":\"{iso}\",\"symbol\":\"{symbol}\"," +
               $"\"price\":{price.ToString(System.Globalization.CultureInfo.InvariantCulture)}," +
               $"\"size\":{size},\"aggressor\":0,\"sequenceNumber\":0{adjustedProperty}}}}}";
    }

    private static string BuildHeartbeatJson(DateTimeOffset ts)
    {
        var iso = ts.ToString("o");
        return $"{{\"timestamp\":\"{iso}\",\"symbol\":\"SYSTEM\",\"type\":5," +
               $"\"payload\":{{\"kind\":\"heartbeat\"}}}}";
    }

    private static string BuildBboJson(string symbol, DateTimeOffset ts, decimal bid, decimal ask)
    {
        var iso = ts.ToString("o");
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        return $"{{\"timestamp\":\"{iso}\",\"symbol\":\"{symbol}\",\"type\":2," +
               $"\"payload\":{{\"kind\":\"bbo\",\"timestamp\":\"{iso}\",\"symbol\":\"{symbol}\"," +
               $"\"bidPrice\":{bid.ToString(inv)},\"askPrice\":{ask.ToString(inv)}," +
               $"\"bidSize\":1,\"askSize\":1,\"sequenceNumber\":0}}}}";
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
            // best effort
        }
    }
}
