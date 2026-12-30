using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Archival;
using Meridian.Storage.Interfaces;
using Meridian.Storage.Sinks;
using Meridian.Tests.Infrastructure;
using Parquet;

namespace Meridian.Tests.Storage;

public sealed class ParquetHistoricalBarCheckpointTests : TempDirectoryAsyncTestBase
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublicationBeforeWalCommit_RestartDistinguishesHolesAndIdenticalBars(bool envelope)
    {
        var directory = Path.Combine(TestDataRoot, "journal");
        var item = Bar(envelope);
        await using (var wal = new WriteAheadLog(directory, Options()))
        {
            await wal.InitializeAsync();
            await using var sink = CreateSink();
            await sink.InitializeWindowAsync(wal, default);
            for (var index = 0; index < 3; index++)
            {
                // Deliberately repeat the content, source sequence and session.
                var copy = item with { };
                var record = await wal.AppendAsync(copy, "HistoricalBar");
                if (index == 1)
                    continue;

                sink.TrackSequence(copy, record.Sequence);
                await sink.AppendAsync(copy);
            }
            await sink.FlushAsync();
            // Simulate losing the process between day file publication and WAL commit.
        }

        var path = Directory.GetFiles(TestDataRoot,
            envelope ? "*historicalbar_v3*.parquet" : "*historicalbar_v2*.parquet", SearchOption.AllDirectories).Single();
        (await RowCountAsync(path)).Should().Be(2);
        await AssertListedMembershipAsync(path, 1);

        // A late standalone append must not erase evidence left by the failed process.
        await using (var other = CreateSink())
            await other.AppendAsync(item);

        await using (var wal = new WriteAheadLog(directory, Options()))
        {
            await wal.InitializeAsync();
            await using var sink = CreateSink();
            await sink.InitializeWindowAsync(wal, default);
            var held = new List<bool>();
            await foreach (var record in wal.GetUncommittedRecordsAsync())
            {
                var replay = StoredMarketEventJson.Deserialize(record.Payload)!;
                sink.TrackSequence(replay, record.Sequence);
                var found = await ((IRecoveredEventSink)sink).HoldsSinceCheckpointAsync(replay, _ => null, default);
                held.Add(found);
                if (!found)
                    await sink.AppendAsync(replay);
            }
            held.Should().Equal(true, false, true);
            await sink.FlushAsync();
            (await RowCountAsync(path)).Should().Be(4);
        }

        await AssertListedMembershipAsync(path, 2);

        // The next recovery must see the original two positions and the replayed gap.
        await using var recovered = new WriteAheadLog(directory, Options());
        await recovered.InitializeAsync();
        await using var final = CreateSink();
        await final.InitializeWindowAsync(recovered, default);
        await foreach (var record in recovered.GetUncommittedRecordsAsync())
        {
            var replay = StoredMarketEventJson.Deserialize(record.Payload)!;
            final.TrackSequence(replay, record.Sequence);
            (await ((IRecoveredEventSink)final).HoldsSinceCheckpointAsync(replay, _ => null, default)).Should().BeTrue();
        }

        await using var replacement = new WriteAheadLog(Path.Combine(TestDataRoot, "new-journal"), Options());
        await replacement.InitializeAsync();
        await using var fresh = CreateSink();
        await fresh.InitializeWindowAsync(replacement, default);
        var next = await replacement.AppendAsync(item, "HistoricalBar");
        fresh.TrackSequence(item, next.Sequence);
        (await ((IRecoveredEventSink)fresh).HoldsSinceCheckpointAsync(item, _ => null, default)).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recovery_SkipsACommittedRangeUnlessBacklogOwnsItsPosition(bool outstandingBacklog)
    {
        var directory = Path.Combine(TestDataRoot, "journal");
        var first = Bar(false);
        var second = first with { Sequence = 13 };
        long committed;
        string backlogType;
        await using (var wal = new WriteAheadLog(directory, Options()))
        {
            await wal.InitializeAsync();
            await using var sink = CreateSink();
            await sink.InitializeWindowAsync(wal, default);
            committed = (await wal.AppendAsync(first, "HistoricalBar")).Sequence;
            sink.TrackSequence(first, committed);
            backlogType = sink.BacklogRecordType(first)!;
            await sink.AppendAsync(first);
            await sink.FlushAsync();
            await wal.CommitAsync(committed);
            sink.TrackSequence(second, (await wal.AppendAsync(second, "HistoricalBar")).Sequence);
            await sink.AppendAsync(second);
            await sink.FlushAsync();
        }

        await using var restarted = new WriteAheadLog(directory, Options());
        await restarted.InitializeAsync();
        await using var reader = CreateSink();
        await reader.InitializeWindowAsync(restarted, default);
        if (outstandingBacklog)
        {
            reader.RestoreBacklogPosition(backlogType, null);
            reader.RestoreBacklogPosition(backlogType, first);
        }
        else
            reader.TrackSequence(first, committed);

        var uncommitted = new List<WalRecord>();
        await foreach (var record in restarted.GetUncommittedRecordsAsync())
            uncommitted.Add(record);
        restarted.RecoveredThrough.Should().Be(committed);
        reader.TrackSequence(second, uncommitted.Should().ContainSingle().Which.Sequence);
        var evidence = (IRecoveredEventSink)reader;
        (await evidence.HoldsSinceCheckpointAsync(second, _ => null, default)).Should().BeTrue();
        (await evidence.HoldsSinceCheckpointAsync(first, _ => null, default)).Should().Be(outstandingBacklog);
        (await reader.AlreadyDeliveredAsync(first, default)).Should().Be(outstandingBacklog);
    }

    [Fact]
    public async Task ConcurrentDayAppends_SerializeTheCopyAndPreserveBothGenerationsAcrossCancellation()
    {
        var item = Bar(true);
        await using (var initial = CreateSink())
            await initial.AppendAsync(item);

        await using var wal = new WriteAheadLog(Path.Combine(TestDataRoot, "one"), Options());
        await using var otherWal = new WriteAheadLog(Path.Combine(TestDataRoot, "two"), Options());
        await wal.InitializeAsync();
        await otherWal.InitializeAsync();
        var copied = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var first = new ParquetStorageSink(
            new StorageOptions { RootPath = TestDataRoot }, ParquetStorageOptions.Default,
            (path, publish, ct) => AtomicFileWriter.WriteStreamAsync(path, async stream =>
            {
                await publish(stream);
                copied.TrySetResult(path);
                await release.Task.WaitAsync(ct);
            }, ct));
        await using var second = CreateSink();
        await first.InitializeWindowAsync(wal, default);
        await second.InitializeWindowAsync(otherWal, default);
        first.TrackSequence(item, (await wal.AppendAsync(item, "HistoricalBar")).Sequence);
        second.TrackSequence(item, (await otherWal.AppendAsync(item, "HistoricalBar")).Sequence);
        await first.AppendAsync(item);
        await second.AppendAsync(item);
        var publishFirst = first.FlushAsync();
        string destination;
        try
        {
            destination = await copied.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var tryLock = async () =>
            {
                await using var lease = await ArchiveAppendLock.AcquireAsync(destination, TimeSpan.Zero, default);
            };
            await tryLock.Should().ThrowAsync<TimeoutException>();
            using var cancel = new CancellationTokenSource();
            var waiting = second.FlushAsync(cancel.Token);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        }
        finally
        {
            release.TrySetResult();
            await publishFirst;
        }

        await second.FlushAsync();
        (await RowCountAsync(destination)).Should().Be(3);
        await AssertListedMembershipAsync(destination, 2);
        foreach (var sink in new IRecoveredEventSink[] { first, second })
            (await sink.HoldsSinceCheckpointAsync(item, _ => null, default)).Should().BeTrue();
    }

    private static MarketEvent Bar(bool envelope)
    {
        var day = new DateOnly(2026, 11, 20);
        var bar = new HistoricalBar("SPY", day, 100m, 101m, 99m, 100m, 1, "fixture", 12)
        {
            ExactVolume = 1.5m,
            AggregateWindow = envelope
                ? new HistoricalAggregateWindow(new DateTimeOffset(2026, 11, 20, 0, 0, 0, TimeSpan.Zero),
                    "1/day", TimeSpan.FromDays(1), "daily", false)
                { VolumeSession = "regular" }
                : null
        };
        return MarketEvent.HistoricalBar(bar.ToTimestampUtc(), bar.Symbol, bar, bar.Source, 12);
    }

    private ParquetStorageSink CreateSink() => new(
        new StorageOptions { RootPath = TestDataRoot },
        new ParquetStorageOptions { CompressionMethod = CompressionMethod.None, FlushInterval = TimeSpan.FromHours(1) });

    private static WalOptions Options() => new() { SyncMode = WalSyncMode.EveryWrite };

    private static async Task AssertListedMembershipAsync(string path, int expected)
    {
        const string prefix = "meridian.wal-sequences.";
        await using var input = File.OpenRead(path);
        await using var reader = await ParquetReader.CreateAsync(input);
        var metadata = reader.CustomMetadata;
        var names = metadata[ParquetStorageSink.CompactedPartsMetadataKey].Split('|');
        names.Should().HaveCount(expected).And.OnlyHaveUniqueItems();
        metadata.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal))
            .Should().BeEquivalentTo(names.Select(name => prefix + name));
    }

    private static async Task<long> RowCountAsync(string path)
    {
        await using var input = File.OpenRead(path);
        await using var reader = await ParquetReader.CreateAsync(input);
        long count = 0;
        for (var i = 0; i < reader.RowGroupCount; i++)
        {
            using var group = reader.OpenRowGroupReader(i);
            count += group.RowCount;
        }
        return count;
    }
}
