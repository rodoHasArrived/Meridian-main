using FluentAssertions;
using Meridian.Storage.Archival;
using Meridian.Tests.Infrastructure;
using Xunit;

namespace Meridian.Tests.Storage;

/// <summary>
/// What makes a record durable: the write itself on Linux, an fsync elsewhere, and for a deferred
/// append only the next flush of the same log.
/// </summary>
public sealed class WriteAheadLogDurabilityTests : TempDirectoryAsyncTestBase
{
    // MaxFlushDelay is zero so that any append which consults it flushes: a deferred one must not.
    private static WalOptions EveryWrite() => new()
    {
        SyncMode = WalSyncMode.EveryWrite,
        MaxFlushDelay = TimeSpan.Zero
    };

    [Theory]
    [InlineData(FileOptions.WriteThrough | FileOptions.Asynchronous, true, false)]
    [InlineData(FileOptions.WriteThrough | FileOptions.Asynchronous, false, true)]
    [InlineData(FileOptions.Asynchronous, true, true)]
    [InlineData(FileOptions.Asynchronous, false, true)]
    public void FsyncAfterAWrite_IsSkippedOnlyForWriteThroughOnLinux(FileOptions options, bool isLinux, bool needsFsync) =>
        WriteAheadLog.NeedsFsyncAfterWrite(options, isLinux).Should().Be(needsFsync);

    /// <summary>
    /// Skipping the fsync is safe only while the runtime really opens the segment with O_SYNC, so
    /// ask the kernel. A runtime or option change that drops the flag must fail here.
    /// </summary>
    [Fact]
    public async Task ActiveSegment_OnLinux_IsHeldOpenWithOSync()
    {
        if (!OperatingSystem.IsLinux())
            return;

        await using var wal = new WriteAheadLog(TestDataRoot, EveryWrite());
        await wal.InitializeAsync();
        await wal.AppendAsync("a", "trade");
        await AssertActiveSegmentIsSynchronousAsync();

        // The segment opened by fault recovery is held to the same rule.
        var failures = 1;
        wal.FlushFault = () =>
        {
            if (failures-- > 0)
                throw new IOException("Injected flush failure");
        };
        await FluentActions.Awaiting(() => wal.AppendAsync("b", "trade")).Should().ThrowAsync<IOException>();
        await wal.AppendAsync("c", "trade");
        await AssertActiveSegmentIsSynchronousAsync();
    }

    [Fact]
    public async Task DeferredAppend_ReachesTheFileWithTheNextAppendAndInOrder()
    {
        await using var wal = new WriteAheadLog(TestDataRoot, EveryWrite());
        await wal.InitializeAsync();
        var flushes = 0;
        wal.FlushFault = () => flushes++;

        await wal.AppendDeferredAsync("first", "trade");
        await wal.AppendDeferredAsync("second", "trade");
        flushes.Should().Be(0);
        (await ReplayCopyAsync()).Should().BeEmpty("nothing has been flushed yet");

        await wal.AppendAsync("third", "trade");

        flushes.Should().Be(1, "one flush covers all three records");
        (await ReplayCopyAsync()).Should().Equal("first", "second", "third");
    }

    [Fact]
    public async Task DeferredAppend_SurvivesAFailedFlush()
    {
        await using var wal = new WriteAheadLog(TestDataRoot, EveryWrite());
        await wal.InitializeAsync();
        await wal.AppendDeferredAsync("deferred", "trade");
        var failures = 1;
        wal.FlushFault = () =>
        {
            if (failures-- > 0)
                throw new IOException("Injected flush failure");
        };

        // The caller of the failed append is told so and its record is dropped; the deferred one,
        // whose caller was not, is kept.
        await FluentActions.Awaiting(() => wal.AppendAsync("refused", "trade")).Should().ThrowAsync<IOException>();
        await wal.FlushAsync();

        (await ReplayCopyAsync()).Should().Equal("deferred");
    }

    [Fact]
    public async Task DeferredAppend_IsKeptWhenTheSegmentRotates()
    {
        var options = EveryWrite();
        options.MaxWalFileSizeBytes = 1;
        await using var wal = new WriteAheadLog(TestDataRoot, options);
        await wal.InitializeAsync();

        await wal.AppendDeferredAsync("closed segment", "trade");
        await wal.AppendDeferredAsync("open segment", "trade");

        (await ReplayCopyAsync()).Should().Equal("closed segment");
    }

    private async Task AssertActiveSegmentIsSynchronousAsync()
    {
        const int oSync = 0x101000; // O_SYNC on Linux: __O_SYNC | O_DSYNC.
        var open = new DirectoryInfo("/proc/self/fd").EnumerateFiles()
            .Where(fd => fd.LinkTarget is { } target
                && target.StartsWith(TestDataRoot, StringComparison.Ordinal)
                && target.EndsWith(".wal", StringComparison.Ordinal))
            .ToArray();
        open.Should().ContainSingle("only the write handle may hold the active segment open");
        var info = await File.ReadAllLinesAsync($"/proc/self/fdinfo/{open[0].Name}");
        var flags = Convert.ToInt32(info.Single(line => line.StartsWith("flags:", StringComparison.Ordinal))["flags:".Length..].Trim(), 8);
        (flags & oSync).Should().Be(oSync);
    }

    // What a crash at this moment would leave behind: the files as they are, without the log's buffer.
    private async Task<IReadOnlyList<string>> ReplayCopyAsync()
    {
        var copy = Path.Combine(TestOutputDir, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(copy);
        foreach (var segment in Directory.GetFiles(TestDataRoot, "*.wal"))
        {
            await using var source = new FileStream(segment, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            await using var target = File.Create(Path.Combine(copy, Path.GetFileName(segment)));
            await source.CopyToAsync(target);
        }

        await using var wal = new WriteAheadLog(copy, EveryWrite());
        await wal.InitializeAsync();
        var records = new List<string>();
        await foreach (var record in wal.GetUncommittedRecordsAsync())
            records.Add(record.DeserializePayload<string>()!);
        return records;
    }
}
