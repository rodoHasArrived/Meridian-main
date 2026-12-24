using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Store;
using Meridian.Core.Config;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Archival;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Policies;
using Meridian.Storage.Replay;
using Meridian.Storage.Sinks;
using Meridian.Storage.Store;
using Xunit;

namespace Meridian.Tests.Storage;

/// <summary>Strict reads of a data root while the live sink keeps the current day's file open.</summary>
public sealed class LiveSinkReplayTests : IDisposable
{
    private static readonly DateTimeOffset Past = new(2026, 11, 2, 15, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Today = new(2026, 11, 3, 15, 0, 0, TimeSpan.Zero);
    private static readonly JsonlBatchOptions Manual = new() { BatchSize = 100_000, FlushInterval = TimeSpan.FromHours(1) };
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"meridian-live-replay-{Guid.NewGuid():N}");
    private readonly StorageOptions _options;
    private readonly JsonlStoragePolicy _policy;

    public LiveSinkReplayTests()
    {
        _options = new StorageConfig().ToStorageOptions(_root, null);
        _policy = new JsonlStoragePolicy(_options);
    }

    [Fact]
    public async Task Replay_ReadsAPastDayAndTheOpenDay_WhileTheSinkHoldsIt()
    {
        await StoreAsync(Trade(1, Past));
        await using var sink = await OpenTodayAsync(2, 3);

        var past = DateOnly.FromDateTime(Past.UtcDateTime);
        var symbols = new Dictionary<string, int> { ["SPY"] = 0 };
        (await SequencesAsync(new JsonlReplayer(_root, symbols, past, past) { OrderByReceipt = true })).Should().Equal(1);
        (await SequencesAsync(new JsonlReplayer(_root))).Should().Equal(1, 2, 3);

        (await new JsonlReplayer(_root, symbols, past, past.AddDays(1)).CaptureDailyBarsAsync(10)).Capture
            .Should().BeNull("the scope holds trades, and finding that out must not trip over the open file");

        // The reader must not leave anything behind that stops the sink.
        await sink.AppendAsync(Trade(4, Today.AddSeconds(4)));
        await sink.FlushAsync();
        (await SequencesAsync(new JsonlReplayer(_root))).Should().Equal(1, 2, 3, 4);
    }

    [Fact]
    public async Task StrictReads_StopAtTheLastCompleteLineOfTheOpenDay()
    {
        await using var sink = await OpenTodayAsync(1, 2);
        await using (var torn = new FileStream(TodayPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            await torn.WriteAsync("{\"timestamp\":"u8.ToArray());

        (await SequencesAsync(new JsonlReplayer(_root))).Should().Equal(1, 2);
        var aligned = new List<long>();
        await foreach (var row in new JsonlMarketDataStore(_root).ReadAlignmentEventsAsync(
            new HashSet<string> { "SPY" }, new HashSet<MarketEventType> { MarketEventType.Trade }, _options, Today.AddDays(-1), Today.AddDays(1)))
            aligned.Add(row.Event.Sequence);
        aligned.Should().Equal(1, 2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OrdinaryQuery_CallsAnUnfinishedLineDamagedOnlyWhenNoSinkIsWritingIt(bool live)
    {
        var sink = await OpenTodayAsync(1, 2);
        if (!live)
            await sink.DisposeAsync();
        await using (var unfinished = new FileStream(TodayPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            await unfinished.WriteAsync("{\"timestamp\":"u8.ToArray());

        var store = new JsonlMarketDataStore(_root);
        var sequences = new List<long>();
        await foreach (var evt in store.QueryAsync(new MarketDataQuery()))
            sequences.Add(evt.Sequence);

        sequences.Should().Equal(1, 2);
        store.MalformedLinesSkipped.Should().Be(live ? 0 : 1);
        await sink.DisposeAsync();
    }

    [Fact]
    public async Task Replay_BesideASinkThatKeepsAppending_SeesAWholePrefixEveryTime()
    {
        await using var sink = await OpenTodayAsync(1);
        using var stop = new CancellationTokenSource();
        var writing = Task.Run(async () =>
        {
            for (var i = 2; !stop.IsCancellationRequested; i++)
            {
                await sink.AppendAsync(Trade(i, Today.AddMilliseconds(i)));
                if (i % 7 == 0)
                {
                    await sink.FlushAsync();
                    await Task.Delay(1);
                }
            }
        });

        try
        {
            for (var read = 0; read < 25; read++)
            {
                var seen = await SequencesAsync(new JsonlReplayer(_root));
                seen.Should().Equal(Enumerable.Range(1, seen.Length).Select(i => (long)i));
            }
        }
        finally
        {
            await stop.CancelAsync();
            await writing;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SealedReplay_OfAFileTheSinkHolds_AcceptsOnlyTheVerifiedBytes(bool unchanged)
    {
        await using var sink = await OpenTodayAsync(1, 2);
        var (size, hash) = await FileResearchWorkingSetStore.HashAsync(TodayPath, default);
        if (!unchanged)
        {
            await sink.AppendAsync(Trade(3, Today.AddSeconds(3)));
            await sink.FlushAsync();
        }

        var relative = Path.GetRelativePath(_root, TodayPath).Replace('\\', '/');
        var replay = () => SequencesAsync(new JsonlReplayer(_root) { VerifiedPartitions = [new ResearchWorkingSetEntry(relative, size, hash, "SPY", null, null, null, null)] });

        if (unchanged)
            (await replay()).Should().Equal(1, 2);
        else
            await replay.Should().ThrowAsync<InvalidDataException>().WithMessage("*changed before replay*");
    }

    [Fact]
    public async Task FirstWriteCancelledWaitingForAnotherAppender_ReleasesTheFile()
    {
        await using var sink = new JsonlStorageSink(_options, _policy, Manual);
        await sink.AppendAsync(Trade(1, Today));
        Directory.CreateDirectory(Path.GetDirectoryName(TodayPath)!);
        await using (await JsonlSourceAppendLease.EnterAsync(TodayPath, default))
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            var flush = () => sink.FlushAsync(cancel.Token);
            await flush.Should().ThrowAsync<OperationCanceledException>();

            JsonlWriterLock.TryAcquireExclusive(TodayPath, out var free).Should().BeTrue("compression needs this lock");
            free?.Dispose();
        }

        await sink.FlushAsync();
        (await SequencesAsync(new JsonlReplayer(_root))).Should().Equal(1);
    }

    private string TodayPath => _policy.GetPath(Trade(1, Today));

    private async Task StoreAsync(MarketEvent evt)
    {
        await using var sink = new JsonlStorageSink(_options, _policy, Manual);
        await sink.AppendAsync(evt);
    }

    private async Task<JsonlStorageSink> OpenTodayAsync(params int[] sequences)
    {
        var sink = new JsonlStorageSink(_options, _policy, Manual);
        foreach (var sequence in sequences)
            await sink.AppendAsync(Trade(sequence, Today.AddMilliseconds(sequence)));
        await sink.FlushAsync();
        return sink;
    }

    private static async Task<long[]> SequencesAsync(JsonlReplayer replayer)
    {
        var sequences = new List<long>();
        await foreach (var evt in replayer.ReadEventsAsync())
            sequences.Add(evt.Sequence);
        return [.. sequences];
    }

    private static MarketEvent Trade(long sequence, DateTimeOffset at) => MarketEvent.Trade(at, "SPY",
        new Trade(at, "SPY", 500m, 10, AggressorSide.Buy, sequence, "S", "XNAS"), source: "TEST", seq: sequence);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
