using System.IO.Compression;
using FluentAssertions;
using Meridian.Storage.Archival;
using Prometheus;
using Xunit;

namespace Meridian.Tests.Storage;

/// <summary>Truncation used to leave a compressed copy of every segment behind forever.</summary>
public sealed class WriteAheadLogArchiveRetentionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"meridian-wal-archive-{Guid.NewGuid():N}");

    private string ArchiveDirectory => Path.Combine(_root, "archive");

    public WriteAheadLogArchiveRetentionTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task ExpiredArchives_AreRemovedAfterTruncation_AndTheGaugeReportsWhatIsLeft()
    {
        var expired = await ArchiveOneSegmentAsync("old", new WalOptions());
        File.SetLastWriteTimeUtc(expired, DateTime.UtcNow.AddDays(-2));

        var recent = await ArchiveOneSegmentAsync("new", new WalOptions { ArchiveRetention = TimeSpan.FromDays(1) });

        File.Exists(expired).Should().BeFalse();
        File.Exists(recent).Should().BeTrue();
        ArchiveGauge().Should().Be(new FileInfo(recent).Length);
    }

    [Fact]
    public async Task WithoutRetention_EveryArchiveIsKept()
    {
        var first = await ArchiveOneSegmentAsync("first", new WalOptions());
        File.SetLastWriteTimeUtc(first, DateTime.UtcNow.AddYears(-1));
        await ArchiveOneSegmentAsync("second", new WalOptions());

        Directory.GetFiles(ArchiveDirectory).Should().HaveCount(2);
    }

    [Fact]
    public async Task ByteCap_RemovesTheOldestFirst()
    {
        var oldest = await ArchiveOneSegmentAsync("a", new WalOptions());
        File.SetLastWriteTimeUtc(oldest, DateTime.UtcNow.AddMinutes(-2));
        var cap = new FileInfo(oldest).Length + 64;

        var newest = await ArchiveOneSegmentAsync("b", new WalOptions { ArchiveMaxBytes = cap });

        File.Exists(oldest).Should().BeFalse();
        File.Exists(newest).Should().BeTrue();
    }

    [Fact]
    public async Task ArchiveWithACorruptRecord_IsKept()
    {
        var archive = await ArchiveOneSegmentAsync("damaged", new WalOptions());
        Rewrite(archive, text => text.Replace("damaged", "tampered", StringComparison.Ordinal));
        File.SetLastWriteTimeUtc(archive, DateTime.UtcNow.AddDays(-2));

        await ArchiveOneSegmentAsync("new", new WalOptions { ArchiveRetention = TimeSpan.FromDays(1) });

        Directory.GetFiles(ArchiveDirectory, "*.wal.damaged.gz").Should().ContainSingle();
    }

    [Fact]
    public async Task ArchiveWithAPayloadReplayCouldNotRead_IsKept()
    {
        var archive = await ArchiveOneSegmentAsync("unreadable", new WalOptions());
        File.SetLastWriteTimeUtc(archive, DateTime.UtcNow.AddDays(-2));

        await ArchiveOneSegmentAsync("new", new WalOptions
        {
            ArchiveRetention = TimeSpan.FromDays(1),
            IsPayloadReadable = static record => !record.Payload.Contains("unreadable", StringComparison.Ordinal)
        });

        Directory.GetFiles(ArchiveDirectory, "*.wal.damaged.gz").Should().ContainSingle();
    }

    // Each open starts a new segment, so the second one makes the first eligible for truncation.
    private async Task<string> ArchiveOneSegmentAsync(string payload, WalOptions options)
    {
        var before = Directory.Exists(ArchiveDirectory) ? Directory.GetFiles(ArchiveDirectory) : [];
        long sequence;
        await using (var writer = new WriteAheadLog(_root, new WalOptions { ArchiveAfterTruncate = false }))
        {
            await writer.InitializeAsync();
            sequence = (await writer.AppendAsync(payload, "Trade")).Sequence;
            await writer.CommitAsync(sequence);
            foreach (var empty in Directory.GetFiles(_root, "*.wal").Order(StringComparer.Ordinal).SkipLast(1))
                File.Delete(empty);
        }

        await using var wal = new WriteAheadLog(_root, options);
        await wal.InitializeAsync();
        await wal.TruncateAsync(sequence + 1);
        return Directory.GetFiles(ArchiveDirectory, "*.wal.gz").Except(before).Should().ContainSingle().Which;
    }

    private double ArchiveGauge() => Metrics
        .CreateGauge("mdc_wal_archive_bytes", "", new GaugeConfiguration { LabelNames = ["wal"] })
        .WithLabels(Path.GetFileName(_root)).Value;

    private static void Rewrite(string archive, Func<string, string> change)
    {
        string text;
        using (var reader = new StreamReader(new GZipStream(File.OpenRead(archive), CompressionMode.Decompress)))
            text = reader.ReadToEnd();
        using var writer = new StreamWriter(new GZipStream(File.Create(archive), CompressionLevel.Fastest));
        writer.Write(change(text));
    }
}
