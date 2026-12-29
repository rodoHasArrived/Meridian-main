using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage.Replay;
using Xunit;

namespace Meridian.Tests.Storage;

/// <summary>
/// A date-windowed <see cref="JsonlReplayer"/> must replay exactly what an unwindowed replay
/// filtered by UTC timestamp date replays (the rule <c>BacktestEngine</c> applies), in the same
/// order, while still validating every source record.
/// </summary>
public sealed class JsonlReplayerWindowTests : IDisposable
{
    private static readonly string[] Symbols = ["AAA", "BBB", "CCC", "EXCLUDED"];
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"meridian-replay-window-{Guid.NewGuid():N}");

    public JsonlReplayerWindowTests() => Directory.CreateDirectory(_tempRoot);

    [Theory]
    [InlineData(2026, 3, 3, 2026, 3, 4, 7, 3)]
    [InlineData(2026, 3, 1, 2026, 3, 1, 5, 2)]
    [InlineData(2026, 2, 1, 2026, 4, 1, 64, 16)]
    [InlineData(2026, 3, 6, 2026, 3, 6, 4096, 16)]
    public async Task WindowedReplay_EqualsUnwindowedReplayFilteredByUtcDate(
        int fromYear, int fromMonth, int fromDay, int toYear, int toMonth, int toDay, int runLimit, int fanIn)
    {
        WriteSources(seed: 4242);
        var from = new DateOnly(fromYear, fromMonth, fromDay);
        var to = new DateOnly(toYear, toMonth, toDay);
        var ranks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["CCC"] = -1, ["AAA"] = 0, ["BBB"] = 4 };

        var expected = (await ReadAllAsync(new JsonlReplayer(_tempRoot, runLimit, fanIn, symbolOrder: ranks)))
            .Where(evt => DateOnly.FromDateTime(evt.Timestamp.UtcDateTime) is var date && date >= from && date <= to)
            .Select(Serialize)
            .ToList();

        var windowed = (await ReadAllAsync(new JsonlReplayer(
                _tempRoot, runLimit, fanIn, symbolOrder: ranks, fromUtcDate: from, toUtcDate: to)))
            .Select(Serialize)
            .ToList();

        expected.Should().NotBeEmpty();
        windowed.Should().Equal(expected);
    }

    [Fact]
    public async Task PublicWindowConstructor_UsesUtcDateNotLocalOffsetDate()
    {
        // 22:30 at -05:00 on 3 March is 03:30 UTC on 4 March; 01:00 at +09:00 on 4 March is
        // 16:00 UTC on 3 March.
        var lateLocal = new DateTimeOffset(2026, 3, 3, 22, 30, 0, TimeSpan.FromHours(-5));
        var earlyLocal = new DateTimeOffset(2026, 3, 4, 1, 0, 0, TimeSpan.FromHours(9));
        var file = Path.Combine(_tempRoot, "offsets.jsonl");
        await File.WriteAllTextAsync(file,
            Serialize(BuildTrade("AAA", lateLocal, 1)) + "\n" + Serialize(BuildTrade("AAA", earlyLocal, 2)) + "\n");
        var ranks = new Dictionary<string, int> { ["AAA"] = 0 };

        var march3 = await ReadAllAsync(new JsonlReplayer(file, ranks, new DateOnly(2026, 3, 3), new DateOnly(2026, 3, 3)));
        var march4 = await ReadAllAsync(new JsonlReplayer(file, ranks, new DateOnly(2026, 3, 4), new DateOnly(2026, 3, 4)));

        march3.Select(evt => evt.Sequence).Should().Equal(2);
        march4.Select(evt => evt.Sequence).Should().Equal(1);
    }

    [Fact]
    public async Task MalformedRecordOutsideWindow_StillFailsReplay()
    {
        var inWindow = Serialize(BuildTrade("AAA", new DateTimeOffset(2026, 3, 3, 15, 0, 0, TimeSpan.Zero), 1));
        var file = Path.Combine(_tempRoot, "mixed.jsonl");
        await File.WriteAllTextAsync(file, inWindow + "\n{\"timestamp\":\"2025-01-02T15:00:00Z\",\"symbol\":\"AAA\"}\n");
        var ranks = new Dictionary<string, int> { ["AAA"] = 0 };

        var act = async () => await ReadAllAsync(
            new JsonlReplayer(file, ranks, new DateOnly(2026, 3, 3), new DateOnly(2026, 3, 3)));

        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*mixed.jsonl*line 2*");
    }

    [Fact]
    public async Task InvertedWindow_ReplaysNothing()
    {
        WriteSources(seed: 7);
        var ranks = new Dictionary<string, int> { ["AAA"] = 0, ["BBB"] = 1, ["CCC"] = 2 };

        var replayed = await ReadAllAsync(
            new JsonlReplayer(_tempRoot, ranks, new DateOnly(2026, 3, 5), new DateOnly(2026, 3, 2)));

        replayed.Should().BeEmpty();
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
            Directory.Delete(_tempRoot, recursive: true);
    }

    private void WriteSources(int seed)
    {
        var random = new Random(seed);
        // Six UTC days with instants near midnight written at offsets that move the local date.
        var start = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);
        var offsets = new[] { TimeSpan.Zero, TimeSpan.FromHours(-5), TimeSpan.FromHours(9) };
        var sequence = 0L;
        for (var fileIndex = 0; fileIndex < 3; fileIndex++)
        {
            var lines = new List<string>();
            for (var line = 1; line <= 500; line++)
            {
                var instant = start
                    .AddDays(random.Next(0, 6))
                    .AddHours(random.Next(0, 2) == 0 ? random.Next(0, 2) : random.Next(22, 24))
                    .AddMinutes(random.Next(0, 60))
                    .ToOffset(offsets[random.Next(offsets.Length)]);
                lines.Add(Serialize(BuildTrade(Symbols[random.Next(Symbols.Length)], instant, ++sequence)));
            }

            File.WriteAllText(Path.Combine(_tempRoot, $"part-{fileIndex:D2}.jsonl"), string.Join('\n', lines) + "\n");
        }
    }

    private static async Task<List<MarketEvent>> ReadAllAsync(JsonlReplayer replayer)
    {
        var result = new List<MarketEvent>();
        await foreach (var evt in replayer.ReadEventsAsync())
            result.Add(evt);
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
}
