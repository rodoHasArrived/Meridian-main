using System.IO.Compression;
using System.Globalization;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Models;
using Meridian.DataIntegration.Historical;
using Meridian.Domain.Models;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Meridian.Tests.DataIntegration.Historical;

/// <summary>
/// Holds the byte-level bar reader to the line-by-line reader it replaced, which is kept here unchanged,
/// and covers what the reader may now skip or reuse.
/// </summary>
public sealed class HistoricalBarsReaderEquivalenceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-bars-eq-" + Guid.NewGuid().ToString("N"));

    public HistoricalBarsReaderEquivalenceTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task RestartedChart_PreservesSourcesAndRejectsCorruptionAndSameStampCorrections()
    {
        var directory = Path.Combine(_root, "projections");
        var path = Store("Trade/2024-06-03.jsonl", Trade("2024-06-03T14:36:00Z", 10m),
            Trade("2024-06-03T14:30:00Z", 12m).Replace("\"X\"", "\"Y\"", StringComparison.Ordinal));
        var query = new HistoricalBarsQuery("AAPL", 60);
        HistoricalDataQueryService Open() => new(_root, null, projectionDirectory: directory);
        var expected = (await Open().GetBarsAsync(query)).Bars;
        expected.Should().ContainSingle();
        var projection = Directory.GetFiles(directory, "*.minutes").Single();
        var stamp = DateTime.UtcNow.AddDays(-1);
        File.SetLastWriteTimeUtc(projection, stamp);
        stamp = File.GetLastWriteTimeUtc(projection);
        var service = Open();
        (await service.GetBarsAsync(query)).Bars.Should().BeEquivalentTo(expected);
        File.GetLastWriteTimeUtc(projection).Should().Be(stamp, "a verified projection is reused");
        File.WriteAllText(projection, "damaged");
        (await Open().GetBarsAsync(query)).Bars.Should().BeEquivalentTo(expected);
        var modified = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(path, File.ReadAllText(path).Replace("12", "14", StringComparison.Ordinal));
        File.SetLastWriteTimeUtc(path, modified);
        (await service.GetBarsAsync(query)).Bars.Single().Close.Should().Be(14m);
        (await Open().GetBarsAsync(query)).Bars.Single().Close.Should().Be(14m);
    }

    [Fact]
    public async Task VerifiedProjection_IgnoresAnArchiveSnapshotWithMatchingFileStamps()
    {
        var path = Store("Trade/2024-06-03.jsonl", Trade("2024-06-03T14:30:00Z", 12m));
        Store("Trade/2024-06-04.jsonl", Trade("2024-06-04T14:30:00Z", 13m));
        var query = new HistoricalBarsQuery("AAPL", 60, new(2024, 6, 3), new(2024, 6, 4));
        await Counting(() => { }, new DateTimeOffset(2024, 6, 8, 0, 0, 0, TimeSpan.Zero)).GetBarsAsync(query);
        Directory.GetFiles(_root, "*.chart").Should().ContainSingle();
        var verified = new HistoricalDataQueryService(_root, null, projectionDirectory: Path.Combine(_root, "verified"));
        (await verified.GetBarsAsync(query)).Bars[0].Open.Should().Be(12m);

        var stamp = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(path, File.ReadAllText(path).Replace("12", "14", StringComparison.Ordinal));
        File.SetLastWriteTimeUtc(path, stamp);
        (await verified.GetBarsAsync(query)).Bars[0].Open.Should().Be(14m);
        var uncached = new HistoricalDataQueryService(_root, null, projectionDirectory: null);
        (await uncached.GetBarsAsync(query)).Bars[0].Open.Should().Be(14m);
    }

    [Fact]
    public async Task Bars_MatchTheLineReader_OverRandomizedFiles()
    {
        for (var seed = 0; seed < 150; seed++)
        {
            var random = new Random(seed);
            var directory = Path.Combine(_root, $"s{seed}", "AAPL", "Trade");
            Directory.CreateDirectory(directory);
            var files = new List<string>();
            for (var day = 2; day <= 3; day++)
            {
                var text = new StringBuilder(random.Next(6) == 0 ? "\uFEFF" : "");
                var count = random.Next(0, 120);
                for (var i = 0; i < count; i++)
                    text.Append(RandomLine(random, day)).Append(random.Next(8) == 0 ? "\r\n" : "\n");
                if (random.Next(3) == 0 && text.Length > 0)
                    text.Length--;
                var path = Path.Combine(directory, $"2024-06-0{day}.jsonl" + (random.Next(2) == 0 ? ".gz" : ""));
                Write(path, text.ToString());
                files.Add(path);
            }

            var interval = new[] { 1, 5, 7, 60, 1440 }[random.Next(5)];
            DateOnly? from = random.Next(3) == 0 ? new DateOnly(2024, 6, 3) : null;
            var service = new HistoricalDataQueryService(Path.Combine(_root, $"s{seed}"));
            for (var pass = 0; pass < 3; pass++)
            {
                if (pass == 2)
                    service = new HistoricalDataQueryService(Path.Combine(_root, $"s{seed}"));
                var actual = await service.GetBarsAsync(new HistoricalBarsQuery("AAPL", interval, from));
                actual.Success.Should().BeTrue();
                actual.Bars.Should().Equal(ReadLines(files, "AAPL", interval, from), "seed {0}, pass {1}", seed, pass);
            }
        }
    }

    [Fact]
    public async Task ALineLongerThanTheReadBuffer_IsReadWhole()
    {
        var note = new string('x', 700_000);
        Store("Trade/2024-06-03.jsonl",
            Trade("2024-06-03T14:30:00Z", 10m, extra: $",\"note\":\"{note}\""), Trade("2024-06-03T14:30:01Z", 11m));

        var bars = (await new HistoricalDataQueryService(_root).GetBarsAsync(new HistoricalBarsQuery("AAPL", 1))).Bars;

        bars.Should().ContainSingle().Which.TradeCount.Should().Be(2);
    }

    [Theory]
    [InlineData("1717425000000000")]
    [InlineData("999999999999")]
    [InlineData("-9223372036854775808")]
    public async Task ATimestampOutsideTheCalendar_DoesNotStopTheFile(string timestamp)
    {
        Store("Trade/2024-06-03.jsonl",
            Trade("2024-06-03T14:30:00Z", 10m),
            $"{{\"type\":\"Status\",\"symbol\":\"AAPL\",\"timestamp\":{timestamp}}}",
            Trade("2024-06-03T14:30:01Z", 11m));

        var result = await new HistoricalDataQueryService(_root).GetBarsAsync(new HistoricalBarsQuery("AAPL", 1));

        result.Success.Should().BeTrue();
        result.Bars.Should().ContainSingle().Which.TradeCount.Should().Be(2);
    }

    [Fact]
    public async Task FilesOfOtherEventTypes_AreNotOpened_AndUnclearOnesAre()
    {
        Store("Trade/2024-06-03.jsonl", Trade("2024-06-03T14:30:00Z", 10m));
        Store("BboQuote/2024-06-03.jsonl", "{}");
        Store("L2Snapshot/2024-06-03.jsonl", "{}");
        Store("prints/2024-06-04.jsonl", Trade("2024-06-04T14:30:00Z", 11m));
        Store("2024/06-05.jsonl", Trade("2024-06-05T14:30:00Z", 12m));
        var opened = new List<string>();
        var service = new HistoricalDataQueryService(_root, null, path =>
        {
            opened.Add(Path.GetRelativePath(Path.Combine(_root, "AAPL"), path).Replace('\\', '/'));
            return File.OpenRead(path);
        });

        var result = await service.GetBarsAsync(new HistoricalBarsQuery("AAPL", 1));

        opened.Should().BeEquivalentTo("Trade/2024-06-03.jsonl", "prints/2024-06-04.jsonl", "2024/06-05.jsonl");
        result.Bars.Should().HaveCount(3);
        result.TotalFiles.Should().Be(3);
    }

    [Fact]
    public async Task ATickerNamedLikeAnEventType_IsStillRead()
    {
        var directory = Path.Combine(_root, "DEPTH", "Trade");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "2024-06-03.jsonl"),
            Trade("2024-06-03T14:30:00Z", 10m).Replace("AAPL", "DEPTH", StringComparison.Ordinal));

        (await new HistoricalDataQueryService(_root).GetBarsAsync(new HistoricalBarsQuery("DEPTH", 1)))
            .Bars.Should().ContainSingle();
    }

    [Fact]
    public async Task AClosedDay_IsReadOnce_UntilItsFileChanges()
    {
        var path = Store("Trade/2024-06-03.jsonl", Trade("2024-06-03T14:30:00Z", 10m), Trade("2024-06-03T14:36:00Z", 12m));
        var opens = 0;
        var service = Counting(() => opens++, new DateTimeOffset(2024, 6, 5, 0, 0, 1, TimeSpan.Zero));

        (await service.GetBarsAsync(new HistoricalBarsQuery("AAPL", 5))).Bars.Should().HaveCount(2);
        var hour = (await service.GetBarsAsync(new HistoricalBarsQuery("AAPL", 60))).Bars.Should().ContainSingle().Subject;

        opens.Should().Be(1, "a longer interval is built from the same minutes");
        (hour.Open, hour.Close, hour.TradeCount).Should().Be((10m, 12m, 2));

        var now = new DateTimeOffset(2024, 6, 5, 0, 0, 1, TimeSpan.Zero);
        var query = new HistoricalBarsQuery("AAPL", 60);
        (await Counting(() => opens++, now).GetBarsAsync(query)).Bars.Single().Should().Be(hour);
        opens.Should().Be(1);
        var cache = Directory.GetFiles(_root, "*.minutes", SearchOption.AllDirectories).Single();
        File.WriteAllText(cache, "damaged");
        (await Counting(() => opens++, now).GetBarsAsync(query)).Bars.Single().Should().Be(hour);
        opens.Should().Be(2);

        File.AppendAllText(path, Trade("2024-06-03T14:37:00Z", 13m) + "\n");
        (await service.GetBarsAsync(new HistoricalBarsQuery("AAPL", 60))).Bars[0].Close.Should().Be(13m);
        opens.Should().Be(3);

        // A correction of the same length is seen by its write time.
        var modified = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(path, File.ReadAllText(path).Replace("13", "14", StringComparison.Ordinal));
        File.SetLastWriteTimeUtc(path, modified.AddSeconds(1));
        (await service.GetBarsAsync(new HistoricalBarsQuery("AAPL", 60))).Bars[0].Close.Should().Be(14m);
    }

    [Fact]
    public async Task ClosedRange_ReopensOnlyWithTheSameQueryAndArchiveVersions()
    {
        var first = Store("Trade/2024-06-03.jsonl", Trade("2024-06-03T14:30:00Z", 10m), Trade("2024-06-03T14:36:00Z", 11m));
        Store("Trade/2024-06-04.jsonl", Trade("2024-06-04T14:30:00Z", 12m));
        var query = new HistoricalBarsQuery("AAPL", 60, new(2024, 6, 3), new(2024, 6, 5));
        Task<HistoricalBarsResult> Read(HistoricalBarsQuery q) => new HistoricalDataQueryService(_root).GetBarsAsync(q);
        var original = await Read(query);
        var snapshot = Directory.GetFiles(_root, "*.chart").Single();
        (await Read(query)).Should().BeEquivalentTo(original, options => options.Excluding(r => r.QueryTimeMs));
        var damaged = File.ReadAllBytes(snapshot);
        damaged[^10] ^= 1;
        File.WriteAllBytes(snapshot, damaged);
        (await Read(query)).Bars.Should().Equal(original.Bars);
        (await Read(query with { IntervalMinutes = 5 })).Bars.Should().HaveCount(3);
        (await Read(query with { MaxBars = 1 })).Bars.Should().ContainSingle();
        (await Read(query)).Bars.Should().Equal(original.Bars);

        var stamp = File.GetLastWriteTimeUtc(first);
        File.WriteAllText(first, File.ReadAllText(first).Replace("10", "13", StringComparison.Ordinal));
        File.SetLastWriteTimeUtc(first, stamp.AddSeconds(1));
        (await Read(query)).Bars[0].Open.Should().Be(13m);
        var third = Store("Trade/2024-06-05.jsonl", Trade("2024-06-05T14:30:00Z", 14m));
        (await Read(query)).Bars.Should().HaveCount(3);
        File.Delete(third);
        (await Read(query)).Bars.Should().HaveCount(2);
    }

    [Fact]
    public async Task ClosedRange_DoesNotFreezeUndatedFiles()
    {
        Store("Trade/2024-06-03.jsonl", Trade("2024-06-03T14:30:00Z", 10m));
        Store("Trade/current.jsonl", Trade("2024-06-04T14:30:00Z", 12m));
        var query = new HistoricalBarsQuery("AAPL", 60, new(2024, 6, 3), new(2024, 6, 5));
        (await new HistoricalDataQueryService(_root).GetBarsAsync(query)).Bars.Should().HaveCount(2);
        Directory.GetFiles(_root, "*.chart").Should().BeEmpty();
    }

    [Fact]
    public async Task ADayThatCanStillReceiveTrades_IsReadEveryTime()
    {
        Store("Trade/2024-06-03.jsonl", Trade("2024-06-03T14:30:00Z", 10m));
        var opens = 0;
        var service = Counting(() => opens++, new DateTimeOffset(2024, 6, 4, 23, 59, 59, TimeSpan.Zero));

        await service.GetBarsAsync(new HistoricalBarsQuery("AAPL", 5));
        await service.GetBarsAsync(new HistoricalBarsQuery("AAPL", 5));

        opens.Should().Be(2);
    }

    [Fact]
    public async Task ADamagedArchive_IsReported_NotCached_AndKeepsWhatWasRead()
    {
        var path = Path.Combine(_root, "AAPL", "Trade", "2024-06-03.jsonl.gz");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var random = new Random(3);
        Write(path, string.Concat(Enumerable.Range(0, 40_000).Select(i =>
            Trade("2024-06-03T14:30:00Z", 10m + random.Next(100_000) / 100m, extra: $",\"n\":{random.Next()}") + "\n")));
        var bytes = File.ReadAllBytes(path);
        bytes.AsSpan(bytes.Length / 2, 64).Fill(0xFF);
        File.WriteAllBytes(path, bytes);
        var opens = 0;
        var service = Counting(() => opens++, new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero));

        for (var pass = 1; pass <= 2; pass++)
        {
            var result = await service.GetBarsAsync(new HistoricalBarsQuery("AAPL", 5));
            result.Success.Should().BeFalse();
            result.IsPartial.Should().BeTrue();
            result.FileFailures.Should().ContainSingle();
            opens.Should().Be(pass);
        }
    }

    [Fact]
    public void TheCache_DropsTheLeastRecentlyUsedFile()
    {
        var cache = new TradeMinuteCache(capacity: 6);
        var version = new StoredFileVersion(1, DateTime.UnixEpoch);
        TradeMinute[] minutes = [new(DateTimeOffset.UnixEpoch), new(DateTimeOffset.UnixEpoch)];
        cache.Add("a", "S", version, minutes);
        cache.Add("b", "S", version, minutes);
        cache.Find("a", "S", version).Should().BeSameAs(minutes);
        cache.Add("c", "S", version, minutes);

        cache.Find("b", "S", version).Should().BeNull();
        cache.Find("a", "S", version).Should().NotBeNull();
        cache.Find("c", "S", version).Should().NotBeNull();
        cache.Find("a", "S", version with { Length = 2 }).Should().BeNull();
    }

    private HistoricalDataQueryService Counting(Action onOpen, DateTimeOffset now) => new(_root, null, path =>
    {
        onOpen();
        return File.OpenRead(path);
    }, new FakeTimeProvider(now));

    private string Store(string name, params string[] lines)
    {
        var path = Path.Combine(_root, "AAPL", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, string.Join('\n', lines) + "\n");
        return path;
    }

    private static void Write(string path, string text)
    {
        using Stream file = path.EndsWith(".gz", StringComparison.Ordinal)
            ? new GZipStream(File.Create(path), CompressionLevel.Fastest)
            : File.Create(path);
        file.Write(Encoding.UTF8.GetBytes(text));
    }

    private static string Trade(string at, decimal price, string extra = "") =>
        $$"""{"timestamp":"{{at}}","symbol":"AAPL","type":3,"payload":{"kind":"trade","timestamp":"{{at}}","price":{{price.ToString(CultureInfo.InvariantCulture)}},"size":5{{extra}}},"source":"X"}""";

    // Every shape the line reader accepts or refuses, including ones no current writer produces.
    private static string RandomLine(Random random, int day)
    {
        string Pick(params string[] values) => values[random.Next(values.Length)];
        string Rare(string usual, params string[] others) => random.Next(12) == 0 ? Pick(others) : usual;

        var at = new DateTimeOffset(2024, 6, day, 0, 0, 0, TimeSpan.Zero).AddSeconds(random.Next(0, 90_000));
        var time = Rare($"\"{at:O}\"", $"{at.ToUnixTimeSeconds()}", $"{at.ToUnixTimeMilliseconds()}", "\"soon\"", "null", "{\"a\":[1]}");
        var payloadFields = new List<string>
        {
            "\"price\":" + Rare($"{100 + random.Next(500) / 100m}", "\"101.25\"", "0", "-1", "null", "1e2", "\"x\"", "[1]", "1e400"),
            "\"size\":" + Rare($"{random.Next(0, 900)}", "\"12\"", "1.5", "-3", "null", "{}"),
        };
        if (random.Next(10) != 0)
            payloadFields.Add($"\"timestamp\":{time}");
        if (random.Next(2) == 0)
            payloadFields.Add("\"kind\":" + Rare("\"trade\"", "\"TRADE\"", "\"quote\"", "7"));
        if (random.Next(4) == 0)
            payloadFields.Add("\"isAdjusted\":" + Pick("true", "false", "null", "\"yes\""));
        if (random.Next(10) == 0)
            payloadFields.Add($"\"price\":{90 + random.Next(5)}");
        if (random.Next(6) == 0)
            payloadFields.Add("\"levels\":[{\"price\":1,\"size\":2}]");
        var fields = new List<string>
        {
            $"\"timestamp\":\"{at:O}\"",
            "\"symbol\":" + Rare("\"AAPL\"", "\"aapl\"", "\"MSFT\"", "\"\\u0041APL\"", "null", "3"),
            "\"type\":" + Rare("3", "\"Trade\"", "\"trade\"", "2", "3.0", "null", "[3]"),
            "\"payload\":" + Rare("{" + string.Join(',', payloadFields.OrderBy(_ => random.Next())) + "}", "null", "[]", "5"),
        };
        if (random.Next(3) != 0)
            fields.Add("\"source\":" + Rare("\"ALPACA\"", "\"alpaca\"", "\"POLYGON\"", "\"unknown\"", "\" \"", "null", "\"B\u00f6rse\"", "4"));
        var line = (random.Next(20) == 0 ? "  " : "") + "{" + string.Join(',', fields.OrderBy(_ => random.Next())) + "}";
        return random.Next(15) switch
        {
            0 => line[..random.Next(line.Length)],
            1 => Pick("", "   ", "[]", "[1,2]", "null", "\"text\"", line + "x", line + " {}", "{}"),
            _ => line,
        };
    }

    private static List<HistoricalBarPoint> ReadLines(IEnumerable<string> files, string symbol, int interval, DateOnly? from)
    {
        var bars = new SortedDictionary<DateTimeOffset, LineBar>();
        var bucketTicks = TimeSpan.FromMinutes(interval).Ticks;
        foreach (var path in files)
        {
            // The query leaves out files dated before its range, whatever times they hold.
            if (from is { } first && DateOnly.ParseExact(Path.GetFileName(path)[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture) < first)
                continue;
            using Stream file = path.EndsWith(".gz", StringComparison.Ordinal)
                ? new GZipStream(File.OpenRead(path), CompressionMode.Decompress)
                : File.OpenRead(path);
            using var reader = new StreamReader(file);
            while (reader.ReadLine() is { } line)
            {
                // The old reader gave up on a file at a line that is valid JSON but no object. It is skipped now.
                if (string.IsNullOrWhiteSpace(line) || !line.TrimStart('\uFEFF', ' ').StartsWith('{') ||
                    !TryExtractTrade(line, symbol, out var ts, out var price, out var size, out var source, out var isAdjusted) ||
                    (from is { } day && ts < new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)))
                    continue;
                var start = new DateTimeOffset(ts.UtcTicks - (ts.UtcTicks % bucketTicks), TimeSpan.Zero);
                if (!bars.TryGetValue(start, out var bar))
                    bars[start] = bar = new LineBar(start);
                bar.Add(price, size, source, isAdjusted);
            }
        }

        return bars.Values.Select(bar => bar.ToPoint()).ToList();
    }

    // The replaced reader, unchanged.

    private static bool TryExtractTrade(
        string line,
        string symbol,
        out DateTimeOffset timestamp,
        out decimal price,
        out long size,
        out string? source,
        out bool? isAdjusted)
    {
        timestamp = default;
        price = 0m;
        size = 0L;
        source = null;
        isAdjusted = null;

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;

            if (!IsTradeEvent(root))
            {
                return false;
            }

            if (!root.TryGetProperty("symbol", out var symbolEl) || symbolEl.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var lineSymbol = symbolEl.GetString();
            if (lineSymbol is null || !string.Equals(lineSymbol, symbol, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!payload.TryGetProperty("price", out var priceEl) || !TryReadDecimal(priceEl, out price) || price <= 0m)
            {
                return false;
            }

            if (!payload.TryGetProperty("size", out var sizeEl) || !TryReadInt64(sizeEl, out size) || size < 0)
            {
                return false;
            }

            source = ReadEventSource(root);
            isAdjusted = ReadAdjustmentRegime(payload);

            // Prefer payload timestamp (event time) if present; fall back to top-level timestamp.
            if (payload.TryGetProperty("timestamp", out var payloadTs) && TryReadTimestamp(payloadTs, out timestamp))
            {
                return true;
            }

            if (root.TryGetProperty("timestamp", out var topTs) && TryReadTimestamp(topTs, out timestamp))
            {
                return true;
            }

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsTradeEvent(JsonElement root)
    {
        if (root.TryGetProperty("type", out var typeEl))
        {
            switch (typeEl.ValueKind)
            {
                case JsonValueKind.Number:
                    if (typeEl.TryGetInt32(out var typeNum) && typeNum == 3)
                        return true;
                    break;
                case JsonValueKind.String:
                    if (string.Equals(typeEl.GetString(), "Trade", StringComparison.OrdinalIgnoreCase))
                        return true;
                    break;
            }
        }

        if (root.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object)
        {
            if (payload.TryGetProperty("kind", out var kindEl) && kindEl.ValueKind == JsonValueKind.String)
            {
                return string.Equals(kindEl.GetString(), "trade", StringComparison.OrdinalIgnoreCase);
            }
        }

        return false;
    }

    /// <summary>
    /// Reads the stored provenance label from the event envelope's top-level <c>source</c>
    /// property. Missing, blank, and the at-rest <see cref="MarketDataSources.Unknown"/>
    /// sentinel all collapse to <see langword="null"/>: the read model has exactly one
    /// representation of "provenance unknown".
    /// </summary>
    private static string? ReadEventSource(JsonElement root)
    {
        if (!root.TryGetProperty("source", out var sourceEl) || sourceEl.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var source = sourceEl.GetString();
        if (string.IsNullOrWhiteSpace(source) ||
            string.Equals(source, MarketDataSources.Unknown, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return source;
    }

    /// <summary>
    /// Reads the price-adjustment regime declared by the stored payload's <c>isAdjusted</c>
    /// property when one is present (<see cref="HistoricalBar.IsAdjusted"/> semantics: true =
    /// split/dividend adjusted, false = raw exchange prices). Payloads that do not declare a
    /// regime — including every plain trade print today — propagate the honest
    /// <see langword="null"/> (unknown).
    /// </summary>
    private static bool? ReadAdjustmentRegime(JsonElement payload)
    {
        if (!payload.TryGetProperty("isAdjusted", out var adjustedEl))
        {
            return null;
        }

        return adjustedEl.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
    }

    private static bool TryReadDecimal(JsonElement element, out decimal value)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Number:
                return element.TryGetDecimal(out value);
            case JsonValueKind.String:
                return decimal.TryParse(element.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out value);
            default:
                value = 0m;
                return false;
        }
    }

    private static bool TryReadInt64(JsonElement element, out long value)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Number:
                return element.TryGetInt64(out value);
            case JsonValueKind.String:
                return long.TryParse(element.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
            default:
                value = 0L;
                return false;
        }
    }

    private static bool TryReadTimestamp(JsonElement element, out DateTimeOffset value)
    {
        if (element.ValueKind == JsonValueKind.String && element.TryGetDateTimeOffset(out value))
        {
            return true;
        }

        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var unixMs))
        {
            // Heuristic: > ~1e12 looks like ms, otherwise treat as seconds.
            value = unixMs > 1_000_000_000_000L
                ? DateTimeOffset.FromUnixTimeMilliseconds(unixMs)
                : DateTimeOffset.FromUnixTimeSeconds(unixMs);
            return true;
        }

        value = default;
        return false;
    }

    private sealed class LineBar
    {
        private readonly HashSet<string> _sources = new(StringComparer.OrdinalIgnoreCase);
        private decimal _open;
        private decimal _high;
        private decimal _low;
        private decimal _close;
        private long _volume;
        private decimal _pxVolume;
        private int _tradeCount;
        private bool _initialized;
        private bool _hasUnattributedEvents;
        private bool _adjustmentInitialized;
        private bool? _isAdjusted;

        public LineBar(DateTimeOffset start)
        {
            Start = start;
        }

        public DateTimeOffset Start { get; }

        /// <summary>Distinct non-null provenance labels of the events folded into this bucket.</summary>
        public IReadOnlyCollection<string> Sources => _sources;

        public void Add(decimal price, long size, string? source, bool? isAdjusted)
        {
            if (!_initialized)
            {
                _open = price;
                _high = price;
                _low = price;
                _initialized = true;
            }
            else
            {
                if (price > _high)
                    _high = price;
                if (price < _low)
                    _low = price;
            }

            _close = price;
            if (size > 0)
            {
                _volume += size;
                _pxVolume += price * size;
            }
            _tradeCount++;

            if (source is null)
            {
                _hasUnattributedEvents = true;
            }
            else
            {
                _sources.Add(source);
            }

            // Regime folding: the bucket keeps a regime only while every contributing event
            // agrees on one; any disagreement or undeclared regime collapses to null (unknown).
            if (!_adjustmentInitialized)
            {
                _isAdjusted = isAdjusted;
                _adjustmentInitialized = true;
            }
            else if (_isAdjusted != isAdjusted)
            {
                _isAdjusted = null;
            }
        }

        public HistoricalBarPoint ToPoint()
        {
            var vwap = _volume > 0 ? _pxVolume / _volume : _close;
            var source = _sources.Count switch
            {
                0 => null,
                1 when !_hasUnattributedEvents => _sources.First(),
                _ => HistoricalBarPoint.MixedSources
            };
            return new HistoricalBarPoint(Start, _open, _high, _low, _close, _volume, vwap, _tradeCount, source, _isAdjusted);
        }
    }
}
