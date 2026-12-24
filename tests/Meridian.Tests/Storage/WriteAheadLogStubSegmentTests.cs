using System.Text;
using FluentAssertions;
using Meridian.Storage.Archival;
using Xunit;

namespace Meridian.Tests.Storage;

/// <summary>
/// A crash between creating a segment and finishing its header leaves a file that cannot hold a
/// record. It used to stop startup, or be counted and refused by every truncation from then on.
/// </summary>
public sealed class WriteAheadLogStubSegmentTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"meridian-wal-stub-{Guid.NewGuid():N}");

    public WriteAheadLogStubSegmentTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData("MDCWAL02|2|20", WalCorruptionMode.Alert)]
    [InlineData("MDCWAL02|2|20", WalCorruptionMode.Halt)]
    [InlineData("MDC", WalCorruptionMode.Alert)]
    [InlineData("MDC", WalCorruptionMode.Halt)]
    [InlineData("\0\0\0\0\0\0\0\0", WalCorruptionMode.Alert)]
    public async Task StubFromACrash_IsQuarantinedAndStartupContinues(string partialHeader, WalCorruptionMode mode)
    {
        await using (var first = new WriteAheadLog(_root))
        {
            await first.InitializeAsync();
            await first.AppendAsync("kept", "Trade");
        }

        var stub = StubPath(baseSequence: 1);
        await File.WriteAllTextAsync(stub, partialHeader, new UTF8Encoding(true));

        var signalled = 0L;
        await using var wal = new WriteAheadLog(_root, new WalOptions { CorruptionMode = mode });
        wal.CorruptionDetected += count => signalled += count;
        await wal.InitializeAsync();

        File.Exists(stub).Should().BeFalse();
        Directory.GetFiles(Path.Combine(_root, "quarantine")).Should().ContainSingle()
            .Which.Should().Contain(Path.GetFileName(stub));
        wal.CorruptedRecordCount.Should().Be(0);
        signalled.Should().Be(0);

        var records = new List<WalRecord>();
        await foreach (var record in wal.GetUncommittedRecordsAsync())
            records.Add(record);
        records.Should().ContainSingle();

        await wal.CommitAsync(records[0].Sequence);
        await wal.TruncateAsync(records[0].Sequence);
        Directory.GetFiles(_root, "*.wal").Should().ContainSingle("only the active segment is left");
    }

    [Fact]
    public async Task QuarantiningAStub_KeepsTheSequenceItsNameProves()
    {
        // The earlier segments may already have been truncated, so the name is all that is left.
        await File.WriteAllTextAsync(StubPath(baseSequence: 500), "MDCW");

        await using var wal = new WriteAheadLog(_root);
        await wal.InitializeAsync();

        (await wal.AppendAsync("next", "Trade")).Sequence.Should().Be(501);
    }

    [Fact]
    public async Task UnreadableHeaderWithRecords_StaysInPlaceAndIsCountedOnce()
    {
        var damaged = StubPath(baseSequence: 3);
        await File.WriteAllTextAsync(damaged, "garbage\n4|x|Trade|y|z\n5|x|Trade|y|z\n");

        var signalled = 0L;
        await using var wal = new WriteAheadLog(_root);
        wal.CorruptionDetected += count => signalled += count;
        await wal.InitializeAsync();
        await foreach (var _ in wal.GetUncommittedRecordsAsync())
        {
        }

        File.Exists(damaged).Should().BeTrue("it may hold the only copy of its records");
        wal.CorruptedRecordCount.Should().Be(1);
        signalled.Should().Be(1);
        (await wal.AppendAsync("next", "Trade")).Sequence.Should().Be(6, "the damaged segment may have used 4 and 5");
    }

    // Dated well ahead so the name sorts after the live segments and is never the name of one: a log
    // names each segment by the current second, and a one-second lead can pass while a test runs.
    private string StubPath(long baseSequence) =>
        Path.Combine(_root, $"wal_{DateTime.UtcNow.AddHours(1):yyyyMMdd_HHmmss}_{baseSequence:D12}.wal");
}
