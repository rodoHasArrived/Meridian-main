using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage.Replay;
using Xunit;

namespace Meridian.Tests.Storage;

/// <summary>
/// Checks <see cref="JsonlReplayer"/> against an independent in-memory oracle. Merge passes order
/// spooled lines by their key prefix without deserializing the event, so these cases force many
/// runs and passes with dense timestamp ties, equal instants at other offsets, late arrivals,
/// negative and filtered symbol ranks.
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

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
            Directory.Delete(_tempRoot, recursive: true);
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
