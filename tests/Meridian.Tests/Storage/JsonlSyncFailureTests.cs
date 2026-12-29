using System.Globalization;
using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Archival;
using Meridian.Storage.Policies;
using Meridian.Storage.Sinks;
using Meridian.Tests.Infrastructure;
using Xunit;

namespace Meridian.Tests.Storage;

public sealed class JsonlSyncFailureTests : TempDirectoryTestBase
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedFileSync_RetiresHandleAndKeepsCheckpointUntilRecovery(bool loseUnsyncedBytes)
    {
        var options = new StorageOptions { RootPath = TestDataRoot };
        var policy = new JsonlStoragePolicy(options);
        var checkpoint = Path.Combine(TestDataRoot, "checkpoint.json");
        var first = TradeEvent(1);
        var pending = TradeEvent(2);
        var file = policy.GetPath(first);
        var calls = 0;
        byte[] prefix;
        var journal = Path.Combine(TestDataRoot, "wal");
        var walOptions = new WalOptions { SyncMode = WalSyncMode.EveryWrite };

        await using (var sink = new JsonlStorageSink(options, policy, JsonlBatchOptions.NoBatching,
            logger: null, dispositionAssessor: null, checkpointPath: checkpoint)
        {
            FsyncFault = () =>
            {
                if (++calls == 2)
                    throw new IOException("simulated file writeback error");
            }
        })
        {
            await sink.AppendAsync(first);
            await sink.FlushAsync();
            await sink.SaveCheckpointAsync(sink.CaptureCheckpoint());
            var priorCheckpoint = await File.ReadAllBytesAsync(checkpoint);
            prefix = await File.ReadAllBytesAsync(file);

            await using var wal = new WriteAheadLog(journal, walOptions);
            await wal.InitializeAsync();
            await wal.AppendAsync(pending, "TRADE");
            await sink.AppendAsync(pending);
            var captured = sink.CaptureCheckpoint();
            await FluentActions.Awaiting(() => sink.FlushAsync()).Should().ThrowAsync<IOException>();
            sink.GetStatistics().OpenWriterHandles.Should().Be(0);
            await FluentActions.Awaiting(() => sink.FlushAsync()).Should().ThrowAsync<IOException>();
            await FluentActions.Awaiting(() => sink.AppendAsync(TradeEvent(3)).AsTask()).Should().ThrowAsync<IOException>();
            (await sink.ReclaimUnflushedAsync((_, _) => Task.CompletedTask)).Should().BeFalse();
            calls.Should().Be(2, "a second successful flush cannot establish what reached storage");
            sink.GetStatistics().FsyncCount.Should().Be(1);
            await sink.SaveCheckpointAsync(captured);
            (await File.ReadAllBytesAsync(checkpoint)).Should().Equal(priorCheckpoint);
        }

        JsonlWriterLock.TryAcquireExclusive(file, out var writerLock).Should().BeTrue();
        writerLock!.Dispose();
        if (loseUnsyncedBytes)
            await File.WriteAllBytesAsync(file, prefix);

        // Replay the real pending WAL record with either outcome of the failed sync.
        await using var resumed = new WriteAheadLog(journal, walOptions);
        await resumed.InitializeAsync();
        var records = new List<WalRecord>();
        await foreach (var record in resumed.GetUncommittedRecordsAsync())
            records.Add(record);
        var retained = records.Should().ContainSingle().Which;
        var replay = retained.DeserializePayload<MarketEvent>()!;
        replay.Sequence.Should().Be(pending.Sequence);
        await using var recovered = new JsonlStorageSink(options, policy, JsonlBatchOptions.NoBatching,
            logger: null, dispositionAssessor: null, checkpointPath: checkpoint);
        static string Identity(MarketEvent evt) => evt.Sequence.ToString(CultureInfo.InvariantCulture);
        (await recovered.HoldsSinceCheckpointAsync(first, Identity)).Should().BeFalse();
        var held = await recovered.HoldsSinceCheckpointAsync(replay, Identity);
        held.Should().Be(!loseUnsyncedBytes);
        if (!held)
            await recovered.AppendAsync(replay);
        await recovered.FlushAsync();
        await resumed.CommitAsync(retained.Sequence);
        recovered.EndRecovery();
        records.Clear();
        await foreach (var record in resumed.GetUncommittedRecordsAsync())
            records.Add(record);
        records.Should().BeEmpty();

        var bytes = await File.ReadAllBytesAsync(file);
        bytes.Take(prefix.Length).Should().Equal(prefix);
        (await File.ReadAllLinesAsync(file)).Should().HaveCount(2);
    }

    [Fact]
    public async Task Failure_DoesNotTruncateAnotherWritersSuccessfulAppend()
    {
        var options = new StorageOptions { RootPath = TestDataRoot };
        var policy = new JsonlStoragePolicy(options);
        await using var failed = new JsonlStorageSink(options, policy)
        {
            FsyncFault = () => throw new IOException("simulated writeback error")
        };
        await using var other = new JsonlStorageSink(options, policy);
        await failed.AppendAsync(TradeEvent(1));
        await other.AppendAsync(TradeEvent(2));
        await other.FlushAsync();
        var file = policy.GetPath(TradeEvent(1));
        var preserved = await File.ReadAllBytesAsync(file);
        await FluentActions.Awaiting(() => failed.FlushAsync()).Should().ThrowAsync<IOException>();
        (await File.ReadAllBytesAsync(file)).Should().Equal(preserved);

        await other.AppendAsync(TradeEvent(3));
        await other.FlushAsync();
        (await File.ReadAllLinesAsync(file)).Should().HaveCount(3);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingDirtyFile_CannotBeAcknowledgedOrRecreatedByTheNextBatch(bool appendAgain)
    {
        var options = new StorageOptions { RootPath = TestDataRoot };
        var policy = new JsonlStoragePolicy(options);
        await using var sink = new JsonlStorageSink(options, policy);
        var first = TradeEvent(1);
        await sink.AppendAsync(first);
        var file = policy.GetPath(first);
        File.Move(file, file + ".moved");
        if (appendAgain)
            await FluentActions.Awaiting(() => sink.AppendAsync(TradeEvent(2)).AsTask()).Should().ThrowAsync<IOException>();
        await FluentActions.Awaiting(() => sink.FlushAsync()).Should().ThrowAsync<IOException>();
        File.Exists(file).Should().BeFalse();
        sink.GetStatistics().FsyncCount.Should().Be(0);
        (await sink.ReclaimUnflushedAsync((_, _) => Task.CompletedTask)).Should().BeFalse();
    }

    [Fact]
    public async Task FirstFailureDuringDisposal_StillClosesAllFiles()
    {
        var options = new StorageOptions { RootPath = TestDataRoot };
        var policy = new JsonlStoragePolicy(options);
        var calls = 0;
        var sink = new JsonlStorageSink(options, policy)
        {
            FsyncFault = () =>
            {
                if (++calls == 1)
                    throw new IOException("simulated shutdown failure");
            }
        };
        await sink.AppendAsync(TradeEvent(1));
        await sink.AppendAsync(TradeEvent(2, "MSFT"));
        await FluentActions.Awaiting(() => sink.DisposeAsync().AsTask()).Should().ThrowAsync<IOException>();
        calls.Should().Be(2);
        foreach (var evt in new[] { TradeEvent(1), TradeEvent(2, "MSFT") })
        {
            JsonlWriterLock.TryAcquireExclusive(policy.GetPath(evt), out var writerLock).Should().BeTrue();
            writerLock!.Dispose();
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ChangedFileIdentity_CannotAcknowledgeUnrelatedBytes(bool longer, bool appendAgain)
    {
        var options = new StorageOptions { RootPath = TestDataRoot };
        var policy = new JsonlStoragePolicy(options);
        await using var sink = new JsonlStorageSink(options, policy);
        var first = TradeEvent(1);
        await sink.AppendAsync(first);
        var file = policy.GetPath(first);
        var original = await File.ReadAllBytesAsync(file);
        var unrelated = new byte[original.Length + (longer ? 50 : 0)];
        Array.Fill(unrelated, (byte)'x');
        unrelated[^1] = (byte)'\n';
        File.Move(file, file + ".moved");
        await File.WriteAllBytesAsync(file, unrelated);

        if (appendAgain)
            await FluentActions.Awaiting(() => sink.AppendAsync(TradeEvent(2)).AsTask()).Should().ThrowAsync<IOException>();
        await FluentActions.Awaiting(() => sink.FlushAsync()).Should().ThrowAsync<IOException>();
        (await File.ReadAllBytesAsync(file)).Should().Equal(unrelated);
        (await File.ReadAllBytesAsync(file + ".moved")).Should().Equal(original);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InPlaceRewrite_BlocksTheCheckpointEvenWhenTheFileStillHasEnoughBytes(bool longer)
    {
        var options = new StorageOptions { RootPath = TestDataRoot };
        var policy = new JsonlStoragePolicy(options);
        await using var sink = new JsonlStorageSink(options, policy, JsonlBatchOptions.NoBatching);
        var evt = TradeEvent(1);
        await sink.AppendAsync(evt);
        var file = policy.GetPath(evt);
        var original = await File.ReadAllBytesAsync(file);
        var changed = longer ? original.Concat(original).ToArray() : original;
        changed[1] ^= 1;
        await using (var inPlace = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            await inPlace.WriteAsync(changed);

        await FluentActions.Awaiting(() => sink.FlushAsync()).Should().ThrowAsync<IOException>();
        await FluentActions.Awaiting(() => sink.FlushAsync()).Should().ThrowAsync<IOException>();
        (await File.ReadAllBytesAsync(file)).Should().Equal(changed);
        sink.GetStatistics().OpenWriterHandles.Should().Be(0);
    }

    [Fact]
    public async Task Recovery_ConfirmsOnlyTheTailStartingAtAValidCheckpoint()
    {
        var options = new StorageOptions { RootPath = TestDataRoot };
        var policy = new JsonlStoragePolicy(options);
        var checkpoint = Path.Combine(TestDataRoot, "checkpoint.json");
        var file = Path.GetFullPath(policy.GetPath(TradeEvent(1)));
        long prefix;
        await using (var first = new JsonlStorageSink(options, policy, JsonlBatchOptions.NoBatching,
                         logger: null, dispositionAssessor: null, checkpointPath: checkpoint))
        {
            await first.AppendAsync(TradeEvent(1));
            await first.FlushAsync();
            prefix = new FileInfo(file).Length;
            await first.SaveCheckpointAsync(first.CaptureCheckpoint());
            await first.AppendAsync(TradeEvent(2));
            await first.FlushAsync();
        }

        var state = new JsonlSinkCheckpointFile(checkpoint);
        var scanned = await state.ReadIdentitiesAsync(file,
            static item => item.Sequence.ToString(CultureInfo.InvariantCulture), null, "2", 0, CancellationToken.None);
        scanned.Should().NotBeNull();
        scanned!.ScanStart.Should().Be(prefix);
        scanned.Identities.Should().Equal("2");
    }

    [Fact]
    public async Task Recovery_RescansIfAnotherWriterAppendedBetweenLookupAndReplay()
    {
        var options = new StorageOptions { RootPath = TestDataRoot };
        var policy = new JsonlStoragePolicy(options);
        await using var other = new JsonlStorageSink(options, policy, JsonlBatchOptions.NoBatching);
        await other.AppendAsync(TradeEvent(1));
        await other.FlushAsync();
        await using var recovery = new JsonlStorageSink(options, policy, JsonlBatchOptions.NoBatching,
            logger: null, dispositionAssessor: null, checkpointPath: Path.Combine(TestDataRoot, "checkpoint.json"));
        static string Identity(MarketEvent item) => item.Sequence.ToString(CultureInfo.InvariantCulture);
        var missing = TradeEvent(2);
        var interleaved = TradeEvent(3);
        (await recovery.HoldsSinceCheckpointAsync(missing, Identity)).Should().BeFalse();
        await other.AppendAsync(interleaved);
        await other.FlushAsync();
        await recovery.AppendAsync(missing);
        (await recovery.HoldsSinceCheckpointAsync(interleaved, Identity)).Should().BeTrue();
        await recovery.FlushAsync();
        (await File.ReadAllLinesAsync(policy.GetPath(missing))).Should().HaveCount(3);
    }

    [Fact]
    public async Task ReplacementWithMatchingPendingRange_AllowsACooperatingCopyOnWriteAppender()
    {
        var options = new StorageOptions { RootPath = TestDataRoot };
        var policy = new JsonlStoragePolicy(options);
        await using var first = new JsonlStorageSink(options, policy);
        await using var second = new JsonlStorageSink(options, policy,
            new JsonlBatchOptions { Enabled = false, WriteMode = JsonlWriteMode.CopyOnWrite });
        await first.AppendAsync(TradeEvent(1));
        await second.AppendAsync(TradeEvent(2));
        await first.FlushAsync();
        await first.AppendAsync(TradeEvent(3));
        await first.FlushAsync();
        var file = policy.GetPath(TradeEvent(1));
        (await File.ReadAllLinesAsync(file)).Should().HaveCount(3);
    }

    [Fact]
    public async Task Shutdown_ReportsAnAcceptedBatchThatCouldNotBeFlushed()
    {
        var options = new StorageOptions { RootPath = TestDataRoot };
        var policy = new JsonlStoragePolicy(options);
        var sink = new JsonlStorageSink(options, policy,
            new JsonlBatchOptions { BatchSize = 1, FlushInterval = TimeSpan.FromHours(1) });
        await sink.AppendAsync(TradeEvent(1));
        var file = policy.GetPath(TradeEvent(1));
        File.Move(file, file + ".moved");
        await sink.AppendAsync(TradeEvent(2));
        sink.EventsBuffered.Should().Be(1);
        await FluentActions.Awaiting(() => sink.DisposeAsync().AsTask()).Should().ThrowAsync<IOException>();
        File.Exists(file).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Shutdown_UnreportedBufferedFailureIsVisibleAfterCleanup(bool earlierFlush)
    {
        var options = new StorageOptions { RootPath = TestDataRoot };
        var sink = new JsonlStorageSink(options, new JsonlStoragePolicy(options),
            new JsonlBatchOptions { BatchSize = 10, FlushInterval = TimeSpan.FromHours(1) },
            writeBatchAsync: (_, _, _) => throw new IOException("buffer write failed"));
        await sink.AppendAsync(TradeEvent(1));
        if (earlierFlush)
        {
            await FluentActions.Awaiting(() => sink.FlushAsync()).Should().ThrowAsync<IOException>();
            await sink.AppendAsync(TradeEvent(2));
        }

        await FluentActions.Awaiting(() => sink.DisposeAsync().AsTask())
            .Should().ThrowAsync<IOException>().WithMessage("buffer write failed");
        await sink.DisposeAsync();
    }

    [Fact]
    public async Task Recovery_RechecksEachCachedMatchAndMakesDirectoryDurable()
    {
        var options = new StorageOptions { RootPath = TestDataRoot };
        var policy = new JsonlStoragePolicy(options);
        var evt = TradeEvent(1);
        var file = policy.GetPath(evt);
        await using (var initial = new JsonlStorageSink(options, policy))
            await initial.AppendAsync(evt);

        await using var sink = new JsonlStorageSink(options, policy, JsonlBatchOptions.NoBatching,
            logger: null, dispositionAssessor: null, checkpointPath: Path.Combine(TestDataRoot, "checkpoint.json"));
        static string Identity(MarketEvent item) => item.Sequence.ToString(CultureInfo.InvariantCulture);
        (await sink.HoldsSinceCheckpointAsync(evt, Identity)).Should().BeTrue();
        AtomicFileWriter.DirectorySyncFaultInjector.Value = _ => ("fsync", 5);
        try
        {
            await FluentActions.Awaiting(() => sink.FlushAsync()).Should().ThrowAsync<IOException>();
        }
        finally
        {
            AtomicFileWriter.DirectorySyncFaultInjector.Value = null;
        }
        await sink.FlushAsync();
        File.Move(file, file + ".removed");
        (await sink.HoldsSinceCheckpointAsync(evt, Identity)).Should().BeFalse();
        File.Exists(file).Should().BeFalse();
    }

    [Fact]
    public async Task Shutdown_DirectoryFailureStillRetiresTheHandleAndLeases()
    {
        var options = new StorageOptions { RootPath = TestDataRoot };
        var policy = new JsonlStoragePolicy(options);
        var sink = new JsonlStorageSink(options, policy);
        await sink.AppendAsync(TradeEvent(1));
        AtomicFileWriter.DirectorySyncFaultInjector.Value = _ => ("fsync", 5);
        try
        {
            await FluentActions.Awaiting(() => sink.DisposeAsync().AsTask()).Should().ThrowAsync<IOException>();
        }
        finally
        {
            AtomicFileWriter.DirectorySyncFaultInjector.Value = null;
        }
        var file = policy.GetPath(TradeEvent(1));
        using var exclusive = File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        JsonlWriterLock.TryAcquireExclusive(file, out var writerLock).Should().BeTrue();
        writerLock!.Dispose();
    }

    [Fact]
    public async Task Recovery_GrowingPlainFileDoesNotRescanEveryMissOrAssumeAnOldHitSurvived()
    {
        var options = new StorageOptions { RootPath = TestDataRoot };
        var policy = new JsonlStoragePolicy(options);
        var existing = TradeEvent(1);
        var file = policy.GetPath(existing);
        await using (var initial = new JsonlStorageSink(options, policy))
            await initial.AppendAsync(existing);

        await using var sink = new JsonlStorageSink(options, policy, JsonlBatchOptions.NoBatching,
            logger: null, dispositionAssessor: null, checkpointPath: Path.Combine(TestDataRoot, "checkpoint.json"));
        var lookups = 0;
        string Identity(MarketEvent item)
        {
            lookups++;
            return item.Sequence.ToString(CultureInfo.InvariantCulture);
        }

        for (var i = 2; i <= 8; i++)
        {
            var replay = TradeEvent(i);
            (await sink.HoldsSinceCheckpointAsync(replay, Identity)).Should().BeFalse();
            await sink.AppendAsync(replay);
        }

        using (var current = File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            if (JsonlFileIdentity.Read(current).HasValue)
                lookups.Should().Be(8, "seven negative probes read the pre-recovery record once");
        }

        await sink.FlushAsync();
        File.Move(file, file + ".old");
        await using (var replacement = new JsonlStorageSink(options, policy))
            await replacement.AppendAsync(TradeEvent(9));

        (await sink.HoldsSinceCheckpointAsync(existing, Identity)).Should().BeFalse();
        (await sink.HoldsSinceCheckpointAsync(TradeEvent(9), Identity)).Should().BeTrue();
        await sink.FlushAsync();
    }

    private static MarketEvent TradeEvent(long sequence, string symbol = "SPY")
    {
        var at = new DateTimeOffset(2026, 1, 15, 15, 0, 0, TimeSpan.Zero).AddMilliseconds(sequence);
        return MarketEvent.Trade(at, symbol, new Trade(at, symbol, 500m, 10, AggressorSide.Buy, sequence), "TEST", sequence);
    }
}
