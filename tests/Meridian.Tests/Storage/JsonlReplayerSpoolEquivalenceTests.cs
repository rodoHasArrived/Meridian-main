using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Contracts.Domain;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage.Replay;
using Xunit;

namespace Meridian.Tests.Storage;

/// <summary>
/// Checks <see cref="JsonlReplayer"/> against an independent in-memory oracle. Merges order spooled
/// lines by their key prefix without deserializing the event, so these cases force many segments and
/// passes with dense timestamp ties, equal instants at other offsets, late arrivals, negative and
/// filtered symbol ranks. Sources already in replay order skip the sort and the merge passes, so
/// they are checked against the same oracle.
/// </summary>
public sealed class JsonlReplayerSpoolEquivalenceTests : IDisposable
{
    private static readonly string[] Symbols = ["AAA", "BBB", "CCC", "DDD", "EXCLUDED"];
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"meridian-replay-oracle-{Guid.NewGuid():N}");

    public JsonlReplayerSpoolEquivalenceTests() => Directory.CreateDirectory(_tempRoot);

    [Theory]
    [InlineData(7, 3)]
    [InlineData(2, 2)]
    [InlineData(64, 16)]
    public async Task RankedReplay_MatchesIndependentTimestampRankFileLineOrder(int runLimit, int fanIn)
    {
        var sources = WriteSources(seed: 1234);
        var ranks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["CCC"] = -5,
            ["AAA"] = 0,
            ["DDD"] = 3,
            ["BBB"] = 9
        };

        var expected = sources
            .Where(record => ranks.ContainsKey(record.Event.EffectiveSymbol))
            .OrderBy(record => record.Event.Timestamp.UtcTicks)
            .ThenBy(record => ranks[record.Event.EffectiveSymbol])
            .ThenBy(record => record.FileIndex)
            .ThenBy(record => record.LineNumber)
            .Select(record => record.Json)
            .ToList();

        var replayed = await ReadAllJsonAsync(new JsonlReplayer(_tempRoot, runLimit, fanIn, symbolOrder: ranks));

        expected.Should().HaveCountGreaterThan(1_000);
        replayed.Should().Equal(expected);
    }

    [Fact]
    public async Task UnrankedReplay_MatchesIndependentTimestampFileLineOrder()
    {
        var sources = WriteSources(seed: 98765);
        var expected = sources
            .OrderBy(record => record.Event.Timestamp.UtcTicks)
            .ThenBy(record => record.FileIndex)
            .ThenBy(record => record.LineNumber)
            .Select(record => record.Json)
            .ToList();

        var replayed = await ReadAllJsonAsync(new JsonlReplayer(_tempRoot, sortRunRecordLimit: 5, maxMergeReaders: 4));

        replayed.Should().Equal(expected);
    }

    [Theory]
    [InlineData("timestamp", "TIMESTAMP")]
    [InlineData("symbol", "Symbol")]
    [InlineData("schemaVersion", "SCHEMAVERSION")]
    [InlineData("payload", "PayLoad")]
    public async Task EnvelopeFieldNames_AreMatchedCaseInsensitively(string field, string spelling)
    {
        var json = JsonNode.Parse(Serialize(BuildTrade("SPY", DateTimeOffset.UnixEpoch.AddDays(20_000), 1)))!.AsObject();
        var value = json[field]!.DeepClone();
        json.Remove(field);
        json[spelling] = value;
        var file = Path.Combine(_tempRoot, "cased.jsonl");
        await File.WriteAllTextAsync(file, json.ToJsonString() + "\n");

        var replayed = await ReadAllJsonAsync(new JsonlReplayer(file));

        replayed.Should().ContainSingle()
            .Which.Should().Be(Serialize(BuildTrade("SPY", DateTimeOffset.UnixEpoch.AddDays(20_000), 1)));
    }

    [Fact]
    public async Task EnvelopeFieldNames_WithJsonEscapes_AreRecognised()
    {
        var line = Serialize(BuildTrade("SPY", DateTimeOffset.UnixEpoch.AddDays(20_000), 1));
        // The first "symbol" key is the envelope's; the payload's follows "payload".
        var escaped = ReplaceFirst(line, "\"symbol\":", "\"\\u0073ymbol\":");
        escaped.Should().NotBe(line);
        var file = Path.Combine(_tempRoot, "escaped.jsonl");
        await File.WriteAllTextAsync(file, escaped + "\n");

        var replayed = await ReadAllJsonAsync(new JsonlReplayer(file));

        replayed.Should().Equal(line);
    }

    [Fact]
    public async Task EnvelopeFieldNames_NearMissSpelling_FailsWithSourcePosition()
    {
        var good = Serialize(BuildTrade("SPY", DateTimeOffset.UnixEpoch.AddDays(20_000), 1));
        var nearMiss = ReplaceFirst(good, "\"schemaVersion\":", "\"schemaVersions\":");
        var file = Path.Combine(_tempRoot, "near-miss.jsonl");
        await File.WriteAllTextAsync(file, good + "\n" + nearMiss + "\n");

        var act = async () => await ReadAllJsonAsync(new JsonlReplayer(file));

        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*near-miss.jsonl*line 2*");
    }

    /// <summary>
    /// Spool runs are written, merged and paged back as UTF-8 bytes through 64 KiB buffers. Lines
    /// far longer than a buffer, and multi-byte text, must survive every stage unchanged.
    /// </summary>
    [Theory]
    [InlineData(3, 2)]
    [InlineData(50, 16)]
    public async Task LongAndMultiByteLines_ReplayUnchangedThroughEverySpoolStage(int runLimit, int fanIn)
    {
        var start = new DateTimeOffset(2026, 3, 2, 14, 30, 0, TimeSpan.Zero);
        var venues = new[] { "XNYS", "Zürich–東京 📈", new string('V', 150_000), "é" + new string('ß', 40_000) };
        var records = new List<SourceRecord>();
        var sequence = 0L;
        for (var fileIndex = 0; fileIndex < 2; fileIndex++)
        {
            var lines = new List<string>();
            for (var line = 1; line <= 160; line++)
            {
                var instant = start.AddSeconds((line * 7 + fileIndex * 3) % 23);
                var venue = venues[(line + fileIndex) % venues.Length];
                var trade = new Trade(instant, "AAA", 100m + line * 0.01m, line, AggressorSide.Buy, ++sequence, venue, venue);
                var json = Serialize(MarketEvent.Trade(instant, "AAA", trade, venue, sequence));
                lines.Add(json);
                records.Add(new SourceRecord(JsonSerializer.Deserialize<MarketEvent>(json, MarketDataJsonContext.HighPerformanceOptions)!,
                    fileIndex, line, json));
            }

            File.WriteAllText(Path.Combine(_tempRoot, $"part-{fileIndex:D2}.jsonl"), string.Join('\n', lines) + "\n");
        }

        var expected = records
            .OrderBy(record => record.Event.Timestamp.UtcTicks)
            .ThenBy(record => record.FileIndex)
            .ThenBy(record => record.LineNumber)
            .Select(record => record.Json)
            .ToList();

        var replayed = await ReadAllJsonAsync(new JsonlReplayer(_tempRoot, runLimit, fanIn));

        expected.Should().HaveCountGreaterThan(JsonlReplayer.ReplayPageRecordLimit * 2);
        replayed.Should().Equal(expected);
    }

    public static TheoryData<SourceShape, int, int, int> RandomizedCases()
    {
        var cases = new TheoryData<SourceShape, int, int, int>();
        var seed = 0;
        foreach (var shape in Enum.GetValues<SourceShape>())
        {
            // The default limits, then limits that force many segments and materialized merge passes.
            foreach (var (runLimit, fanIn) in new[] { (JsonlReplayer.SortRunRecordLimit, JsonlReplayer.MaxMergeReaders), (1, 2), (17, 3), (64, 16) })
                cases.Add(shape, ++seed, runLimit, fanIn);
        }
        return cases;
    }

    /// <summary>
    /// Every source shape, plain and compressed, ranked, windowed and in receipt order, against a
    /// plain LINQ sort of the parsed sources.
    /// </summary>
    [Theory]
    [MemberData(nameof(RandomizedCases))]
    public async Task RandomizedSources_MatchIndependentOrder(SourceShape shape, int seed, int runLimit, int fanIn)
    {
        var random = new Random(seed);
        var sources = await WriteShapedSourcesAsync(shape, random);
        var ranks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["ccc"] = -5, ["AAA"] = 2, ["DDD"] = 2, ["BBB"] = 9 };
        var from = DateOnly.FromDateTime(ShapeStart.UtcDateTime).AddDays(1);

        foreach (var (ranked, windowed, byReceipt) in new[] { (false, false, false), (true, false, false), (true, true, false), (false, false, true) })
        {
            var expected = sources
                .Where(record => !ranked || ranks.ContainsKey(record.Event.EffectiveSymbol))
                .Where(record => !windowed || DateOnly.FromDateTime(record.Event.Timestamp.UtcDateTime) == from)
                .OrderBy(record => record.Event.Timestamp.UtcTicks)
                .ThenBy(record => ranked ? ranks[record.Event.EffectiveSymbol] : 0)
                .ThenBy(record => byReceipt && record.Event.ReceivedAtUtc != default ? record.Event.ReceivedAtMonotonic : 0)
                .ThenBy(record => record.FileIndex)
                .ThenBy(record => record.LineNumber)
                .Select(record => record.Json)
                .ToList();

            var replayed = await ReadAllJsonAsync(new JsonlReplayer(_tempRoot, runLimit, fanIn, spoolRoot: null,
                ranked ? ranks : null, windowed ? from : null, windowed ? from : null)
            { OrderByReceipt = byReceipt });

            expected.Should().NotBeEmpty();
            replayed.Should().Equal(expected, "ranked {0}, windowed {1}, receipt order {2}", ranked, windowed, byReceipt);
        }
    }

    /// <summary>
    /// The spooled round trip is part of the result: an explicit null source is dropped when the
    /// event is spooled and comes back as the honest default, so source lines cannot be replayed raw.
    /// </summary>
    [Fact]
    public async Task OrderedSource_ReplaysTheSpooledRoundTripNotTheRawLine()
    {
        var json = JsonNode.Parse(Serialize(BuildTrade("SPY", ShapeStart, 1)))!.AsObject();
        json["source"] = null;
        var file = Path.Combine(_tempRoot, "null-source.jsonl");
        await File.WriteAllTextAsync(file, json.ToJsonString() + "\n");
        JsonSerializer.Deserialize<MarketEvent>(json.ToJsonString(), MarketDataJsonContext.HighPerformanceOptions)!
            .Source.Should().BeNull();

        var replayed = new List<MarketEvent>();
        await foreach (var evt in new JsonlReplayer(file).ReadEventsAsync())
            replayed.Add(evt);

        replayed.Should().ContainSingle().Which.Source.Should().Be(MarketDataSources.Unknown);
    }

    [Theory]
    [InlineData("z-last.jsonl")]
    [InlineData("z-last.jsonl.gz")]
    public async Task OrderedSources_InvalidRecordAtTheEndOfTheLastFile_YieldsNothing(string lastFile)
    {
        await WriteShapedSourcesAsync(SourceShape.FilePerSymbolOrdered, new Random(5));
        await WriteLinesAsync(lastFile,
            [Serialize(BuildTrade("AAA", ShapeStart.AddDays(3), 1)), Serialize(BuildTrade("AAA", ShapeStart.AddDays(3), 2)), "{\"broken\":"]);
        var spoolRoot = Directory.CreateDirectory(Path.Combine(_tempRoot, "spool")).FullName;
        var yielded = 0;

        var act = async () =>
        {
            await foreach (var _ in new JsonlReplayer(_tempRoot, JsonlReplayer.SortRunRecordLimit, JsonlReplayer.MaxMergeReaders, spoolRoot).ReadEventsAsync())
                yielded++;
        };

        await act.Should().ThrowAsync<InvalidDataException>().WithMessage($"*{lastFile}*line 3*");
        yielded.Should().Be(0);
        Directory.GetFileSystemEntries(spoolRoot).Should().BeEmpty();
    }

    /// <summary>
    /// The replay is a fixed cut of its sources: once the first event is out, rewriting, truncating
    /// or deleting them must not change what follows, also while several segments are still merging.
    /// </summary>
    [Theory]
    [InlineData(SourceShape.FilePerSymbolOrdered)]
    [InlineData(SourceShape.Shuffled)]
    public async Task SourcesChangedAfterTheFirstEvent_DoNotChangeTheReplay(SourceShape shape)
    {
        var sources = await WriteShapedSourcesAsync(shape, new Random(77));
        var expected = sources.OrderBy(record => record.Event.Timestamp.UtcTicks)
            .ThenBy(record => record.FileIndex).ThenBy(record => record.LineNumber)
            .Select(record => record.Json).ToList();
        expected.Should().HaveCountGreaterThan(JsonlReplayer.ReplayPageRecordLimit * 3);

        var replayed = new List<string>();
        await foreach (var evt in new JsonlReplayer(_tempRoot, 64, JsonlReplayer.MaxMergeReaders).ReadEventsAsync())
        {
            if (replayed.Count == 0)
            {
                var files = Directory.GetFiles(_tempRoot).Order(StringComparer.Ordinal).ToArray();
                // Exclusive opens also prove that no source handle is left at a yield.
                foreach (var file in files)
                    await using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    { }
                File.Delete(files[0]);
                await File.WriteAllTextAsync(files[1], "not a market event\n");
                await using var truncated = new FileStream(files[2], FileMode.Truncate);
            }
            replayed.Add(Serialize(evt));
        }

        replayed.Should().Equal(expected);
    }

    /// <summary>
    /// More simultaneous replays than the retained merge budget admits: the rest collapse to one
    /// segment, and every replay stays correct with all of them open at once.
    /// </summary>
    [Fact]
    public async Task MoreOpenReplaysThanTheRetainedMergeBudget_AllReplayInOrder()
    {
        var file = Path.Combine(_tempRoot, "descending.jsonl");
        const int Count = JsonlReplayer.ReplayPageRecordLimit * 2 + 5;
        await File.WriteAllLinesAsync(file, Enumerable.Range(1, Count).Reverse()
            .Select(index => Serialize(BuildTrade("SPY", ShapeStart.AddSeconds(index), index))));
        var replays = Enumerable.Range(0, JsonlReplayer.MaxRetainedPageMerges + 6)
            .Select(_ => new JsonlReplayer(file, 20, 8).ReadEventsAsync().GetAsyncEnumerator()).ToArray();
        try
        {
            for (var expected = 1; expected <= Count; expected++)
            {
                foreach (var replay in replays)
                {
                    (await replay.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();
                    if (replay.Current.Sequence != expected)
                        replay.Current.Sequence.Should().Be(expected);
                }
            }
            foreach (var replay in replays)
                (await replay.MoveNextAsync()).Should().BeFalse();
        }
        finally
        {
            foreach (var replay in replays)
                await replay.DisposeAsync();
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
            Directory.Delete(_tempRoot, recursive: true);
    }

    public enum SourceShape
    {
        /// <summary>One file per symbol, each in time order with ties.</summary>
        FilePerSymbolOrdered,
        /// <summary>One file per day, so the whole directory is already in order.</summary>
        FilePerDayOrdered,
        /// <summary>Ordered except for occasional late arrivals.</summary>
        MostlyOrdered,
        /// <summary>Many files too short to be a segment each.</summary>
        ManyShortFiles,
        Shuffled
    }

    private static readonly DateTimeOffset ShapeStart = new(2026, 3, 2, 14, 30, 0, TimeSpan.Zero);

    private async Task<List<SourceRecord>> WriteShapedSourcesAsync(SourceShape shape, Random random)
    {
        var offsets = new[] { TimeSpan.Zero, TimeSpan.FromHours(-5), TimeSpan.FromHours(9) };
        var extensions = new[] { ".jsonl", ".jsonl.gz", ".jsonl.br", ".jsonl" };
        var (fileCount, linesPerFile) = shape == SourceShape.ManyShortFiles ? (90, 9) : (5, 240);
        var records = new List<SourceRecord>();
        var sequence = 0L;
        for (var fileIndex = 0; fileIndex < fileCount; fileIndex++)
        {
            var instants = Enumerable.Range(0, linesPerFile).Select(_ => shape == SourceShape.FilePerDayOrdered
                // Files tie at their boundary: the last instants of one may equal the first of the next.
                ? ShapeStart.AddHours(12 * (fileIndex + random.Next(0, 61) / 60.0))
                : ShapeStart.AddHours(random.Next(0, 60))).ToArray();
            if (shape != SourceShape.Shuffled)
                Array.Sort(instants);
            if (shape == SourceShape.MostlyOrdered)
            {
                for (var late = 0; late < 6; late++)
                    instants[random.Next(linesPerFile)] = ShapeStart.AddHours(random.Next(0, 60));
            }

            var lines = new List<string>();
            foreach (var instant in instants)
            {
                var symbol = shape == SourceShape.FilePerSymbolOrdered ? Symbols[fileIndex] : Symbols[random.Next(Symbols.Length)];
                var evt = BuildTrade(symbol, instant.ToOffset(offsets[random.Next(offsets.Length)]), ++sequence);
                if (random.Next(3) == 0)
                    evt = evt with { ReceivedAtUtc = instant.AddSeconds(1), ReceivedAtMonotonic = random.Next(-5, 5) };
                if (random.Next(5) == 0)
                    evt = evt with { Symbol = "RAW", CanonicalSymbol = symbol };
                var json = Serialize(evt);
                lines.Add(json);
                var parsed = JsonSerializer.Deserialize<MarketEvent>(json, MarketDataJsonContext.HighPerformanceOptions)!;
                records.Add(new SourceRecord(parsed, fileIndex, lines.Count, Serialize(parsed)));
            }
            await WriteLinesAsync($"part-{fileIndex:D2}{extensions[fileIndex % extensions.Length]}", lines);
        }

        return records;
    }

    private async Task WriteLinesAsync(string name, IEnumerable<string> lines)
    {
        await using var file = File.Create(Path.Combine(_tempRoot, name));
        await using Stream encoded = Path.GetExtension(name) switch
        {
            ".gz" => new GZipStream(file, CompressionLevel.Fastest, leaveOpen: true),
            ".br" => new BrotliStream(file, CompressionLevel.Fastest, leaveOpen: true),
            _ => new BufferedStream(file)
        };
        await using var writer = new StreamWriter(encoded);
        foreach (var line in lines)
            await writer.WriteLineAsync(line);
    }

    private List<SourceRecord> WriteSources(int seed)
    {
        var random = new Random(seed);
        var start = new DateTimeOffset(2026, 3, 2, 14, 30, 0, TimeSpan.Zero);
        var offsets = new[] { TimeSpan.Zero, TimeSpan.FromHours(-5), TimeSpan.FromHours(9) };
        var records = new List<SourceRecord>();
        var sequence = 0L;
        // Names sort the way the replayer orders a directory, so the file index is the position.
        for (var fileIndex = 0; fileIndex < 3; fileIndex++)
        {
            var lines = new List<string>();
            for (var line = 1; line <= 600; line++)
            {
                // About 40 distinct instants across 1,800 events: dense ties within and across files,
                // written at different offsets so only UTC ticks decide order.
                var instant = start.AddSeconds(random.Next(0, 40)).ToOffset(offsets[random.Next(offsets.Length)]);
                var symbol = Symbols[random.Next(Symbols.Length)];
                var json = Serialize(BuildTrade(symbol, instant, ++sequence));
                lines.Add(json);
                var parsed = JsonSerializer.Deserialize<MarketEvent>(json, MarketDataJsonContext.HighPerformanceOptions)!;
                records.Add(new SourceRecord(parsed, fileIndex, line, Serialize(parsed)));
            }

            File.WriteAllText(Path.Combine(_tempRoot, $"part-{fileIndex:D2}.jsonl"), string.Join('\n', lines) + "\n");
        }

        return records;
    }

    private static async Task<List<string>> ReadAllJsonAsync(JsonlReplayer replayer)
    {
        var result = new List<string>();
        await foreach (var evt in replayer.ReadEventsAsync())
            result.Add(Serialize(evt));
        return result;
    }

    private static MarketEvent BuildTrade(string symbol, DateTimeOffset timestamp, long sequence)
    {
        var trade = new Trade(timestamp, symbol, 100m + sequence % 97 * 0.01m, 10 + sequence % 7,
            sequence % 2 == 0 ? AggressorSide.Buy : AggressorSide.Sell, sequence, "TEST", "XNYS");
        return MarketEvent.Trade(timestamp, symbol, trade, "TEST", sequence);
    }

    private static string Serialize(MarketEvent evt) =>
        JsonSerializer.Serialize(evt, MarketDataJsonContext.HighPerformanceOptions);

    private static string ReplaceFirst(string text, string oldValue, string newValue)
    {
        var index = text.IndexOf(oldValue, StringComparison.Ordinal);
        return index < 0 ? text : string.Concat(text.AsSpan(0, index), newValue, text.AsSpan(index + oldValue.Length));
    }

    private sealed record SourceRecord(MarketEvent Event, int FileIndex, long LineNumber, string Json);
}
