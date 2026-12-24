using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Archival;
using Meridian.Storage.Policies;
using Meridian.Storage.Sinks;
using Xunit;

namespace Meridian.Tests.Storage;

/// <summary>
/// Replaying a write-ahead log into day files that already hold some of its events. Replayed events
/// go through the log's serialization, as they do in recovery.
/// </summary>
public sealed class JsonlStorageSinkReplayTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 1, 15, 9, 30, 0, 123, 456, TimeSpan.FromHours(-5));
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"meridian-jsonl-replay-{Guid.NewGuid():N}");

    [Fact]
    public async Task StoredEventsAreSkipped_AndMissingOnesAppended_ForEveryPayloadKind()
    {
        var events = Enumerable.Range(1, 40).SelectMany(MixedEvents).ToList();
        await StoreAsync(events.Take(70));

        var sink = await ReplayAsync(events);

        sink.ReplayEventsSuppressed.Should().Be(70);
        StoredLines().Should().HaveCount(events.Count).And.OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task TornLastLine_IsWrittenAgain()
    {
        var events = Enumerable.Range(1, 5).Select(i => Trade(i)).ToList();
        await StoreAsync(events);
        var file = Files().Single();
        var whole = await File.ReadAllBytesAsync(file);
        await File.WriteAllBytesAsync(file, whole[..^20]);

        var sink = await ReplayAsync(events);

        sink.ReplayEventsSuppressed.Should().Be(4);
        (await File.ReadAllBytesAsync(file)).Should().Equal(whole);
    }

    [Fact]
    public async Task IdenticalEvents_AreCounted_NotCollapsed()
    {
        await StoreAsync([Trade(1)]);

        await ReplayAsync([Trade(1), Trade(1)]);

        StoredLines().Should().HaveCount(2);
    }

    [Fact]
    public async Task EarlierHistoryAndLinesFromAnotherWriter_DoNotHideTheWindow()
    {
        await StoreAsync(Enumerable.Range(1, 2_000).Select(i => Trade(i)));
        await StoreAsync(Enumerable.Range(2_001, 50).Select(i => Trade(i)));
        await StoreAsync(Enumerable.Range(9_001, 50).Select(i => Trade(i)));

        var sink = await ReplayAsync(Enumerable.Range(2_001, 60).Select(i => Trade(i)));

        sink.ReplayEventsSuppressed.Should().Be(50);
        StoredLines().Should().HaveCount(2_110).And.OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task FullyStoredWindow_IsStillSynced()
    {
        await StoreAsync([Trade(1)]);

        await using var sink = CreateSink();
        sink.BeginReplay();
        await sink.AppendAsync(ThroughLog(Trade(1)));
        await sink.FlushAsync();
        sink.EndReplay(completed: true);

        sink.GetStatistics().FsyncCount.Should().Be(1, "the lines may exist only in the operating system's cache");
        StoredLines().Should().HaveCount(1);
    }

    [Fact]
    public async Task AbandonedReplay_DiscardsItsBuffer_SoARetryStoresEventsOnce()
    {
        await using var sink = CreateSink();
        sink.BeginReplay();
        await sink.AppendAsync(ThroughLog(Trade(1)));
        sink.EndReplay(completed: false);

        sink.BeginReplay();
        await sink.AppendAsync(ThroughLog(Trade(1)));
        await sink.FlushAsync();
        sink.EndReplay(completed: true);

        StoredLines().Should().HaveCount(1);
    }

    [Theory]
    [InlineData(true, false, JsonlWriteMode.AppendStream)]
    [InlineData(false, true, JsonlWriteMode.AppendStream)]
    [InlineData(false, false, JsonlWriteMode.CopyOnWrite)]
    public async Task ConfigurationsThatCannotReadTheirTail_SaySo(bool compress, bool unbatched, JsonlWriteMode mode)
    {
        var options = new StorageOptions { RootPath = _root, Compress = compress };
        await using var sink = new JsonlStorageSink(
            options, new JsonlStoragePolicy(options), new JsonlBatchOptions { Enabled = !unbatched, WriteMode = mode });

        sink.CanSuppressStoredReplay.Should().BeFalse();
        sink.Invoking(s => s.BeginReplay()).Should().Throw<InvalidOperationException>();
    }

    private static IEnumerable<MarketEvent> MixedEvents(int i)
    {
        yield return Trade(i);
        yield return MarketEvent.BboQuote(At(i), "SPY",
            BboQuotePayload.FromUpdate(At(i), "SPY", 499.990m, 100, 500.0100m, 200, i, "s", "XNAS"), "TEST", i)
            .StampReceiveTime();
        yield return MarketEvent.HistoricalBar(At(i), "Ünï",
            new HistoricalBar("Ünï", new DateOnly(2026, 1, 1).AddDays(i), 1.10m, 2.200m, 1m, 1.5m, 1_000, "TEST", i), "TEST", i);
    }

    private static DateTimeOffset At(int i) => Start.AddTicks(i * 12_345L);

    private static MarketEvent Trade(int i) =>
        MarketEvent.Trade(At(i), "SPY", new Trade(At(i), "SPY", 500.10m, 10, AggressorSide.Buy, i, "s", "XNAS", ["@", "F"]), "TEST", i);

    private static MarketEvent ThroughLog(MarketEvent evt) =>
        new WalRecord { Payload = System.Text.Json.JsonSerializer.Serialize(evt, Meridian.Core.Serialization.MarketDataJsonContext.Default.MarketEvent) }
            .DeserializePayload<MarketEvent>()!;

    private JsonlStorageSink CreateSink()
    {
        var options = new StorageOptions { RootPath = _root };
        return new JsonlStorageSink(options, new JsonlStoragePolicy(options), JsonlBatchOptions.Default);
    }

    private async Task StoreAsync(IEnumerable<MarketEvent> events)
    {
        await using var sink = CreateSink();
        foreach (var evt in events)
            await sink.AppendAsync(evt);
        await sink.FlushAsync();
    }

    private async Task<JsonlStorageSink> ReplayAsync(IEnumerable<MarketEvent> events)
    {
        var sink = CreateSink();
        sink.BeginReplay();
        foreach (var evt in events)
            await sink.AppendAsync(ThroughLog(evt));
        await sink.FlushAsync();
        sink.EndReplay(completed: true);
        await sink.DisposeAsync();
        return sink;
    }

    private string[] Files() => Directory.GetFiles(_root, "*.jsonl", SearchOption.AllDirectories);

    private List<string> StoredLines() => Files().SelectMany(File.ReadAllLines).ToList();

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
