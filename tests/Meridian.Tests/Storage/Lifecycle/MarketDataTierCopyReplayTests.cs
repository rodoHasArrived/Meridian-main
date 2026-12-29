using System.IO.Compression;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Replay;
using Meridian.Storage.Services;
using Xunit;

namespace Meridian.Tests.Storage.Lifecycle;

/// <summary>
/// A replay of a tiered storage root must read each partition once. A verified copy that kept its
/// source, or a retrieved archive, leaves the same partition in two tier folders; reading both would
/// double every observation. Synthetic data in an isolated root.
/// </summary>
public sealed class MarketDataTierCopyReplayTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-tests", $"tier-copy-replay-{Guid.NewGuid():N}");
    private readonly string _hot;
    private readonly string _warm;
    private readonly StorageOptions _options;

    public MarketDataTierCopyReplayTests()
    {
        _hot = Path.Combine(_root, "hot");
        _warm = Path.Combine(_root, "warm");
        Directory.CreateDirectory(_hot);
        Directory.CreateDirectory(_warm);
        _options = new StorageOptions
        {
            RootPath = _root,
            Tiering = new TieringOptions
            {
                Enabled = true,
                Tiers =
                [
                    new TierConfig { Name = "Hot", Path = _hot, MaxAgeDays = 7, Format = "jsonl", Compression = CompressionCodec.None },
                    new TierConfig { Name = "Warm", Path = _warm, MaxAgeDays = 90, Format = "jsonl", Compression = CompressionCodec.Gzip }
                ]
            }
        };
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup.
        }
    }

    private string HotPartition => Path.Combine(_hot, "AAPL", "Trade", "2024-01-02.jsonl");

    [Fact]
    public async Task VerifiedCopyThatKeptItsSource_IsReadOnce()
    {
        await WriteHotAsync(3);
        (await new TierMigrationService(_options).MigrateAsync(HotPartition, StorageTier.Warm, new MigrationOptions(DeleteSource: false, VerifyChecksum: true)))
            .Success.Should().BeTrue();
        File.Exists(Path.Combine(_warm, "AAPL", "Trade", "2024-01-02.jsonl.gz")).Should().BeTrue();

        var events = await ReplayRootAsync();

        events.Should().HaveCount(3, "the warm copy is the same partition, not more observations");
        events.Sum(static e => ((Trade)e.Payload!).Size).Should().Be(30);
    }

    [Fact]
    public async Task RetrievedArchive_IsReadOnce()
    {
        await WriteHotAsync(2);
        (await new TierMigrationService(_options).MigrateAsync(HotPartition, StorageTier.Warm, new MigrationOptions(DeleteSource: true, VerifyChecksum: true)))
            .Success.Should().BeTrue();
        var retrieval = new MarketDataArchiveRetrievalService(_options);
        var preview = await retrieval.PreviewAsync("AAPL/Trade/2024-01-02.jsonl");
        (await retrieval.RetrieveAsync(new MarketDataArchiveRetrievalRequest("AAPL/Trade/2024-01-02.jsonl", preview.ReceiptId!, "replay"), "ops")).Status
            .Should().Be(MarketDataArchiveRetrievalStatus.Retrieved);

        (await ReplayRootAsync()).Should().HaveCount(2);
    }

    [Fact]
    public async Task CopiesThatDisagree_FailTheReplay_RatherThanPickOne()
    {
        await WriteHotAsync(2);
        (await new TierMigrationService(_options).MigrateAsync(HotPartition, StorageTier.Warm, new MigrationOptions(DeleteSource: false, VerifyChecksum: true)))
            .Success.Should().BeTrue();
        await File.AppendAllTextAsync(HotPartition, Line(99));

        await FluentActions.Invoking(ReplayRootAsync).Should().ThrowAsync<IOException>().WithMessage("*disagree*");
    }

    [Fact]
    public async Task SameFileNameWithoutAReceipt_IsNotMerged()
    {
        // Two providers' folders with identical relative names are different observations.
        await WriteAsync(Path.Combine(_root, "alpaca", "AAPL", "Trade", "2024-01-02.jsonl"), 1, 1);
        await WriteAsync(Path.Combine(_root, "polygon", "AAPL", "Trade", "2024-01-02.jsonl"), 1, 2);
        await new MarketDataTierTransitionLog(_root).AppendAsync(new MarketDataTierTransitionReceipt(
            MarketDataTierTransitionLog.SchemaVersion, "unrelated", DateTimeOffset.UtcNow, "MSFT/Trade/2024-01-02.jsonl",
            new MarketDataPartitionScope("MSFT", "Trade", null, null), "Hot", "hot/MSFT/Trade/2024-01-02.jsonl",
            "Warm", "warm/MSFT/Trade/2024-01-02.jsonl.gz", 1, 1, new string('0', 64), true, MarketDataTierTransitionOutcome.CopiedVerified, null));

        (await ReplayRootAsync()).Should().HaveCount(2);
    }

    [Fact]
    public async Task LifecycleReceipts_AreNeverReplayedAsMarketData()
    {
        await WriteHotAsync(1);
        (await new TierMigrationService(_options).MigrateAsync(HotPartition, StorageTier.Warm, new MigrationOptions(DeleteSource: true, VerifyChecksum: true)))
            .Success.Should().BeTrue();
        File.Exists(MarketDataLifecyclePaths.TierTransitionReceiptsPath(_root)).Should().BeTrue();

        (await ReplayRootAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task UnreadableReceiptLog_RefusesARootReplay()
    {
        await WriteHotAsync(1);
        await WriteAsync(Path.Combine(_root, "MSFT", "x.jsonl"), 1, 5);
        var log = MarketDataLifecyclePaths.TierTransitionReceiptsPath(_root);
        Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        await File.WriteAllTextAsync(log, "{\"schemaVersion\":9}\n");

        await FluentActions.Invoking(ReplayRootAsync).Should().ThrowAsync<IOException>().WithMessage("*receipt log*");
    }

    private Task WriteHotAsync(int count) => WriteAsync(HotPartition, count, 1);

    private static async Task WriteAsync(string path, int count, long firstSequence)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var builder = new StringBuilder();
        for (var i = 0; i < count; i++)
            builder.Append(Line(firstSequence + i));
        await File.WriteAllTextAsync(path, builder.ToString());
    }

    private static string Line(long sequence)
    {
        var timestamp = new DateTimeOffset(2024, 1, 2, 14, 30, 0, TimeSpan.Zero).AddSeconds(sequence);
        var trade = new Trade(timestamp, "AAPL", 185.64m, 10, AggressorSide.Buy, sequence, "TEST", "XNYS");
        return JsonSerializer.Serialize(MarketEvent.Trade(timestamp, "AAPL", trade, "TEST", sequence), MarketDataJsonContext.HighPerformanceOptions) + "\n";
    }

    private async Task<IReadOnlyList<MarketEvent>> ReplayRootAsync()
    {
        var events = new List<MarketEvent>();
        await foreach (var evt in new JsonlReplayer(_root).ReadEventsAsync())
            events.Add(evt);
        return events;
    }
}
