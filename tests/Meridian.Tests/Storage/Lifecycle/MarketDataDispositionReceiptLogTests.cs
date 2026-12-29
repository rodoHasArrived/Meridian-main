using FluentAssertions;
using Meridian.Storage.Lifecycle;
using Meridian.Tests.Infrastructure;
using Xunit;

namespace Meridian.Tests.Storage.Lifecycle;

public sealed class MarketDataDispositionReceiptLogTests : TempDirectoryTestBase
{
    private const string LegacyLine = """
        {"schemaVersion":1,"receiptId":"legacy","executionId":"job","phase":"Intent","recordedAtUtc":"2024-01-01T00:00:00Z","policy":{"retentionDays":10,"authority":"HostConfiguration","explanation":"Synthetic age"},"basisFingerprint":"basis","holdRevision":0,"coverage":[],"preservedCount":0,"files":[],"note":"legacy age intent"}
        """;

    private static MarketDataDispositionReceipt Receipt(string id, string phase = "Intent") =>
        new(1, id, "synthetic-job", phase, DateTimeOffset.UnixEpoch,
            new MarketDataRetentionPolicyBasis(7, MarketDataRetentionPolicyAuthority.HostConfiguration, "Synthetic age"),
            "synthetic-basis", 1, [], 1, [], "Test note");

    [Fact]
    public async Task Summary_ReadsLegacyAgeReceiptsWithoutWriting_AndFindsInterruptedRunsOutsideTheTail()
    {
        var log = new MarketDataDispositionReceiptLog(TestDataRoot);
        (await log.ReadSummaryAsync(50)).TotalReceipts.Should().Be(0);
        Directory.GetFileSystemEntries(TestDataRoot).Should().BeEmpty();

        Directory.CreateDirectory(Path.GetDirectoryName(log.LogPath)!);
        var legacy = LegacyLine + "\r\n";
        await File.WriteAllTextAsync(log.LogPath, legacy);
        (await log.ReadSummaryAsync(1)).Receipts.Single().Policy.MaxTotalBytes.Should().BeNull();
        Directory.GetFiles(TestDataRoot, "*", SearchOption.AllDirectories).Should().Equal(log.LogPath);

        await log.AppendAsync(Receipt("unfinished"));
        await log.AppendAsync(Receipt("finished"));
        await log.AppendAsync(Receipt("finished", "Outcome"));
        await log.AppendAsync(Receipt("last"));

        (await File.ReadAllTextAsync(log.LogPath)).Should().StartWith(legacy);
        var summary = await new MarketDataDispositionReceiptLog(TestDataRoot).ReadSummaryAsync(2);
        summary.TotalReceipts.Should().Be(5);
        summary.InterruptedReceiptIds.Should().Equal("legacy", "unfinished", "last");
        summary.Receipts.Select(item => item.ReceiptId).Should().Equal("last", "finished");
        summary.Receipts[1].Phase.Should().Be("Outcome");
    }

    [Fact]
    public async Task Append_SeparateWritersDoNotLoseOrInterleaveAcknowledgedRecords()
    {
        var ids = Enumerable.Range(1, 12).Select(i => $"synthetic-{i}").ToArray();
        await Task.WhenAll(ids.Select(id => new MarketDataDispositionReceiptLog(TestDataRoot).AppendAsync(Receipt(id))));

        var log = new MarketDataDispositionReceiptLog(TestDataRoot);
        var read = await log.ReadAllAsync();
        read.Select(receipt => receipt.ReceiptId).Should().BeEquivalentTo(ids);
        (await log.ReadSummaryAsync(0)).InterruptedReceiptIds.Should().BeEquivalentTo(ids);
    }

    [Fact]
    public async Task Append_VerifiesMultiBlockHistoryEvenAfterASameLengthSameTimestampEdit()
    {
        var log = new MarketDataDispositionReceiptLog(TestDataRoot);
        await log.AppendAsync(Receipt("initial") with { Note = new string('x', 140000) });
        await log.AppendAsync(Receipt("initial", "Outcome"));
        await log.AppendAsync(Receipt("intact"));

        var stamp = File.GetLastWriteTimeUtc(log.LogPath);
        var changed = (await File.ReadAllTextAsync(log.LogPath)).Replace("initial", "revised", StringComparison.Ordinal);
        await File.WriteAllTextAsync(log.LogPath, changed);
        File.SetLastWriteTimeUtc(log.LogPath, stamp);

        await Assert.ThrowsAsync<InvalidDataException>(() => log.AppendAsync(Receipt("new")));
        var restarted = new MarketDataDispositionReceiptLog(TestDataRoot);
        await Assert.ThrowsAsync<InvalidDataException>(() => restarted.ReadSummaryAsync(50));
        await Assert.ThrowsAsync<InvalidDataException>(() => restarted.AppendAsync(Receipt("new")));
        (await File.ReadAllTextAsync(log.LogPath)).Should().Be(changed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Restart_LostEvidenceCannotBeReportedAsAnEmptyOrShorterHistory(bool loseDirectory)
    {
        var log = new MarketDataDispositionReceiptLog(TestDataRoot);
        await log.AppendAsync(Receipt("original"));
        var first = await File.ReadAllTextAsync(log.LogPath);
        await log.AppendAsync(Receipt("original", "Outcome"));

        if (loseDirectory)
            Directory.Delete(Path.GetDirectoryName(log.LogPath)!, recursive: true);
        else
            await File.WriteAllTextAsync(log.LogPath, first);

        var reopened = new MarketDataDispositionReceiptLog(TestDataRoot);
        await Assert.ThrowsAsync<InvalidDataException>(() => reopened.ReadAllAsync());
        await Assert.ThrowsAsync<InvalidDataException>(() => reopened.AppendAsync(Receipt("new")));
        if (loseDirectory)
            Directory.Exists(Path.GetDirectoryName(log.LogPath)!).Should().BeFalse();
        else
            (await File.ReadAllTextAsync(log.LogPath)).Should().Be(first);
    }

    [Fact]
    public async Task InterruptedAppend_CompleteUncheckpointedLineRemainsVisible_AndTornTailBlocksExtension()
    {
        var log = new MarketDataDispositionReceiptLog(TestDataRoot);
        await log.AppendAsync(Receipt("first"));
        await File.AppendAllTextAsync(log.LogPath, LegacyLine + "\n");
        (await log.ReadSummaryAsync(1)).InterruptedReceiptIds.Should().Equal("first", "legacy");

        var restarted = new MarketDataDispositionReceiptLog(TestDataRoot);
        await restarted.AppendAsync(Receipt("first", "Outcome"));
        (await restarted.ReadSummaryAsync(1)).InterruptedReceiptIds.Should().Equal("legacy");

        await File.AppendAllTextAsync(log.LogPath, LegacyLine);
        var torn = await File.ReadAllBytesAsync(log.LogPath);
        await Assert.ThrowsAsync<InvalidDataException>(() => restarted.ReadAllAsync());
        await Assert.ThrowsAsync<InvalidDataException>(() => restarted.AppendAsync(Receipt("after")));
        (await File.ReadAllBytesAsync(log.LogPath)).Should().Equal(torn);
    }

    [Fact]
    public async Task ReceiptFileLinkCannotAppendToUnrelatedEvidence()
    {
        var log = new MarketDataDispositionReceiptLog(TestDataRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(log.LogPath)!);
        var evidence = Path.Combine(TestOutputDir, "external.jsonl");
        await File.WriteAllTextAsync(evidence, LegacyLine + "\n");
        File.CreateSymbolicLink(log.LogPath, evidence);
        try
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => log.AppendAsync(Receipt("new")));
            await Assert.ThrowsAsync<InvalidDataException>(() => log.ReadSummaryAsync(1));
            (await File.ReadAllTextAsync(evidence)).Should().Be(LegacyLine + "\n");
        }
        finally
        {
            File.Delete(log.LogPath);
        }
    }

    [Fact]
    public async Task Restart_MalformedCheckpointCannotBeSilentlyReplaced()
    {
        var log = new MarketDataDispositionReceiptLog(TestDataRoot);
        await log.AppendAsync(Receipt("sealed"));
        var original = await File.ReadAllBytesAsync(log.LogPath);
        var checkpoint = Path.Combine(TestDataRoot, ".market-data-disposition-receipts.v1");
        await File.WriteAllTextAsync(checkpoint, "broken");

        var reopened = new MarketDataDispositionReceiptLog(TestDataRoot);
        await Assert.ThrowsAsync<InvalidDataException>(() => reopened.AppendAsync(Receipt("refused")));
        await Assert.ThrowsAsync<InvalidDataException>(() => reopened.ReadAllAsync());
        (await File.ReadAllTextAsync(checkpoint)).Should().Be("broken");
        (await File.ReadAllBytesAsync(log.LogPath)).Should().Equal(original);
    }

    [Fact]
    public async Task CancellationAndUnknownReceiptVersionLeaveHistoryUnchanged()
    {
        var log = new MarketDataDispositionReceiptLog(TestDataRoot);
        await log.AppendAsync(Receipt("existing"));
        var before = await File.ReadAllBytesAsync(log.LogPath);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => log.AppendAsync(Receipt("cancelled"), cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => log.ReadSummaryAsync(1, cancelled.Token));
        await Assert.ThrowsAsync<InvalidDataException>(() => log.AppendAsync(Receipt("unknown") with { SchemaVersion = 999 }));
        (await File.ReadAllBytesAsync(log.LogPath)).Should().Equal(before);
    }
}
