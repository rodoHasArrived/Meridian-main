using System.IO.Compression;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage.Replay;
using Meridian.Storage;
using Meridian.Storage.Services;
using Xunit;

namespace Meridian.Tests.Storage;

/// <summary>
/// Scenario coverage for provider-session retention rollover, guarding against tier migration losing data-file identity or deleting evidence on cancellation.
/// </summary>
public sealed class TierMigrationServiceTests : IDisposable
{
    private readonly string _root;
    private readonly string _hot;
    private readonly string _warm;
    private readonly TierMigrationService _sut;

    public TierMigrationServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"meridian-tier-migration-{Guid.NewGuid():N}");
        _hot = Path.Combine(_root, "hot");
        _warm = Path.Combine(_root, "warm");
        Directory.CreateDirectory(_hot);
        Directory.CreateDirectory(_warm);

        _sut = new TierMigrationService(new StorageOptions
        {
            RootPath = _root,
            Tiering = new TieringOptions
            {
                Enabled = true,
                Tiers =
                [
                    new TierConfig
                    {
                        Name = "Hot",
                        Path = _hot,
                        MaxAgeDays = 7,
                        Format = "jsonl",
                        Compression = CompressionCodec.None
                    },
                    new TierConfig
                    {
                        Name = "Warm",
                        Path = _warm,
                        MaxAgeDays = 90,
                        Format = "jsonl",
                        Compression = CompressionCodec.Gzip
                    }
                ]
            }
        });
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // Best-effort cleanup for Windows file handles held briefly after gzip reads.
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Scenario_ExistingGzipMigration_ProductionReplayReadsOriginalEventsBeforeSourceIsRemoved(bool verifyChecksum)
    {
        var source = Path.Combine(_hot, "session.jsonl.gz");
        var timestamp = DateTimeOffset.Parse("2026-10-01T14:30:00Z");
        var trade = new Trade(timestamp, "SPY", 100m, 10, AggressorSide.Buy, 7, "TEST", "XNYS");
        var original = MarketEvent.Trade(timestamp, "SPY", trade, "TEST", 7);
        var jsonl = JsonSerializer.Serialize(original, MarketDataJsonContext.HighPerformanceOptions) + Environment.NewLine;
        await WriteGzipTextAsync(source, jsonl);

        var result = await _sut.MigrateAsync(source, StorageTier.Warm,
            new MigrationOptions(DeleteSource: true, VerifyChecksum: verifyChecksum, ParallelFiles: 1));

        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        File.Exists(source).Should().BeFalse();
        var target = Path.Combine(_warm, "session.jsonl.gz");
        (await ReadGzipTextAsync(target)).Should().Be(jsonl, "one decompression must produce the original JSONL, never another gzip stream");
        var replayed = new List<MarketEvent>();
        await foreach (var evt in new JsonlReplayer(target).ReadEventsAsync())
            replayed.Add(evt);
        replayed.Should().ContainSingle().Which.Should().BeEquivalentTo(original);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MigrateAsync_DeleteSource_RefusesAFileAWriterStillHasOpen(bool otherProcessWriter)
    {
        // Events appended after the copy would be deleted with the source.
        var source = Path.Combine(_hot, "today.jsonl");
        const string jsonl = "{\"symbol\":\"SPY\",\"price\":500.12}\n";
        await File.WriteAllTextAsync(source, jsonl);

        IDisposable writer = otherProcessWriter
            ? await Meridian.Storage.Archival.JsonlWriterLock.AcquireSharedAsync(source, TimeSpan.FromSeconds(5), CancellationToken.None)
            : await Meridian.Storage.Archival.JsonlWriteFence.EnterWriteAsync(source, CancellationToken.None);
        MigrationResult result;
        using (writer)
        {
            result = await _sut.MigrateAsync(source, StorageTier.Warm,
                new MigrationOptions(DeleteSource: true, VerifyChecksum: true, ParallelFiles: 1));
        }

        result.Success.Should().BeFalse();
        result.Errors.Should().Contain(error => error.Contains("open for writing"));
        (await File.ReadAllTextAsync(source)).Should().Be(jsonl);
    }

    [Theory]
    [InlineData(CompressionCodec.None, "session.jsonl")]
    [InlineData(null, "session.jsonl.gz")]
    public async Task Scenario_ExistingGzipMigration_ExplicitNoneDecodesAndUnspecifiedCodecPreserves(CompressionCodec? targetCodec, string targetName)
    {
        var source = Path.Combine(_hot, "session.jsonl.gz");
        const string jsonl = "{\"symbol\":\"SPY\",\"price\":500.12}\n";
        await WriteGzipTextAsync(source, jsonl);
        var service = new TierMigrationService(new StorageOptions
        {
            RootPath = _root,
            Tiering = new TieringOptions
            {
                Enabled = true,
                Tiers = [new TierConfig { Name = "Warm", Path = _warm, Format = "jsonl", Compression = targetCodec }]
            }
        });

        var result = await service.MigrateAsync(source, StorageTier.Warm,
            new MigrationOptions(DeleteSource: true, VerifyChecksum: true, ParallelFiles: 1));

        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        var target = Path.Combine(_warm, "hot", targetName);
        var payload = targetCodec == CompressionCodec.None ? await File.ReadAllTextAsync(target) : await ReadGzipTextAsync(target);
        payload.Should().Be(jsonl);
        File.Exists(source).Should().BeFalse();
    }

    [Fact]
    public async Task Scenario_CorruptCompressedSource_WithoutOptionalChecksumStillCannotBeDeleted()
    {
        var source = Path.Combine(_hot, "corrupt.jsonl.gz");
        await File.WriteAllBytesAsync(source, [0x1f, 0x8b, 0x08, 0xff, 0xff, 0xff]);

        var result = await _sut.MigrateAsync(source, StorageTier.Warm,
            new MigrationOptions(DeleteSource: true, VerifyChecksum: false, ParallelFiles: 1));

        result.Success.Should().BeFalse();
        result.FilesFailed.Should().Be(1);
        File.Exists(source).Should().BeTrue();
        Directory.EnumerateFiles(_warm, "*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MigrateAsync_RerunWithIdenticalExistingTarget_CompletesInsteadOfFailingForever(bool deleteSourceOnRerun)
    {
        // A first run that kept its source (a copy, a seal applied during staging, or a failure
        // after publication) leaves the published target behind. A rerun must complete.
        var source = Path.Combine(_hot, "rerun.jsonl");
        const string jsonl = "{\"symbol\":\"SPY\",\"price\":500.12}\n";
        await File.WriteAllTextAsync(source, jsonl);
        var target = Path.Combine(_warm, "rerun.jsonl.gz");

        var first = await _sut.MigrateAsync(source, StorageTier.Warm,
            new MigrationOptions(DeleteSource: false, VerifyChecksum: true, ParallelFiles: 1));
        first.Success.Should().BeTrue(string.Join("; ", first.Errors));
        File.Exists(source).Should().BeTrue();
        File.Exists(target).Should().BeTrue();

        var rerun = await _sut.MigrateAsync(source, StorageTier.Warm,
            new MigrationOptions(DeleteSource: deleteSourceOnRerun, VerifyChecksum: true, ParallelFiles: 1));

        rerun.Success.Should().BeTrue(string.Join("; ", rerun.Errors));
        rerun.FilesProcessed.Should().Be(1);
        File.Exists(source).Should().Be(!deleteSourceOnRerun);
        (await ReadGzipTextAsync(target)).Should().Be(jsonl);
        Directory.EnumerateFiles(_warm, "*.tier-tmp*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Fact]
    public async Task MigrateAsync_ExistingTargetWithDifferentPayload_IsRefusedAndNotOverwritten()
    {
        var source = Path.Combine(_hot, "conflict.jsonl");
        const string jsonl = "{\"symbol\":\"SPY\",\"price\":500.12}\n";
        await File.WriteAllTextAsync(source, jsonl);
        var target = Path.Combine(_warm, "conflict.jsonl.gz");
        await WriteGzipTextAsync(target, "{\"symbol\":\"SPY\",\"price\":499.00}\n");
        var existingBytes = await File.ReadAllBytesAsync(target);

        var result = await _sut.MigrateAsync(source, StorageTier.Warm,
            new MigrationOptions(DeleteSource: true, VerifyChecksum: true, ParallelFiles: 1));

        result.Success.Should().BeFalse();
        result.FilesFailed.Should().Be(1);
        result.Errors.Should().ContainSingle().Which.Should().Contain("already exists with different content");
        (await File.ReadAllBytesAsync(target)).Should().Equal(existingBytes);
        (await File.ReadAllTextAsync(source)).Should().Be(jsonl);
        Directory.EnumerateFiles(_warm, "*.tier-tmp*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    private static async Task WriteGzipTextAsync(string path, string text)
    {
        await using var file = File.Create(path);
        await using var gzip = new GZipStream(file, CompressionMode.Compress);
        await using var writer = new StreamWriter(gzip);
        await writer.WriteAsync(text);
    }

    [Fact]
    public async Task Scenario_ProviderSessionRollover_GzipMigrationPreservesJsonlFileIdentity()
    {
        var sourceDirectory = Path.Combine(_hot, "alpaca", "AAPL", "Trade");
        Directory.CreateDirectory(sourceDirectory);
        var sourceFile = Path.Combine(sourceDirectory, "session.jsonl");
        await File.WriteAllTextAsync(sourceFile, "{\"symbol\":\"AAPL\",\"price\":213.45}");
        await File.WriteAllTextAsync(Path.Combine(sourceDirectory, "notes.txt"), "operator note");
        var progress = new List<MigrationProgress>();

        var result = await _sut.MigrateAsync(
            sourceDirectory,
            StorageTier.Warm,
            new MigrationOptions(DeleteSource: false, VerifyChecksum: true, ParallelFiles: 1, OnProgress: progress.Add));

        result.Success.Should().BeTrue();
        result.FilesProcessed.Should().Be(1);
        result.FilesFailed.Should().Be(0);
        progress.Should().ContainSingle().Which.TotalFiles.Should().Be(1);

        var targetFile = Path.Combine(_warm, "alpaca", "AAPL", "Trade", "session.jsonl.gz");
        File.Exists(targetFile).Should().BeTrue("compressed tier rollover must keep the original .jsonl filename before adding .gz");
        var migratedPayload = await ReadGzipTextAsync(targetFile);
        migratedPayload.Should().Be("{\"symbol\":\"AAPL\",\"price\":213.45}");
        File.Exists(Path.Combine(_warm, "alpaca", "AAPL", "Trade", "notes.txt")).Should().BeFalse();
        File.Exists(sourceFile).Should().BeTrue();
    }

    [Fact]
    public async Task Scenario_VerifiedProviderRollover_DeleteSourceOnlyAfterChecksumVerified()
    {
        var sourceDirectory = Path.Combine(_hot, "polygon", "SPY", "HistoricalBar");
        Directory.CreateDirectory(sourceDirectory);
        var sourceFile = Path.Combine(sourceDirectory, "2026-06-29.jsonl");
        await File.WriteAllTextAsync(sourceFile, "{\"symbol\":\"SPY\",\"close\":500.12}");

        var result = await _sut.MigrateAsync(
            sourceFile,
            StorageTier.Warm,
            new MigrationOptions(DeleteSource: true, VerifyChecksum: true, ParallelFiles: 1));

        result.Success.Should().BeTrue();
        result.FilesProcessed.Should().Be(1);
        result.FilesFailed.Should().Be(0);
        result.Errors.Should().BeEmpty();
        File.Exists(sourceFile).Should().BeFalse("verified rollover should delete the hot-tier file only after target checksum validation");

        var targetFile = Path.Combine(_warm, "polygon", "SPY", "HistoricalBar", "2026-06-29.jsonl.gz");
        File.Exists(targetFile).Should().BeTrue();
        var migratedPayload = await ReadGzipTextAsync(targetFile);
        migratedPayload.Should().Be("{\"symbol\":\"SPY\",\"close\":500.12}");
    }

    [Fact]
    public async Task Scenario_StorageRootRollover_WithTrailingSeparatorMigratesContainedFiles()
    {
        var storageRootWithTrailingSeparator = _root + Path.DirectorySeparatorChar;
        var service = new TierMigrationService(new StorageOptions
        {
            RootPath = storageRootWithTrailingSeparator,
            Tiering = new TieringOptions
            {
                Enabled = true,
                Tiers =
                [
                    new TierConfig { Name = "Hot", Path = _hot, MaxAgeDays = 7, Format = "jsonl", Compression = CompressionCodec.None },
                    new TierConfig { Name = "Warm", Path = _warm, MaxAgeDays = 90, Format = "jsonl", Compression = CompressionCodec.Gzip }
                ]
            }
        });
        var sourceFile = Path.Combine(_hot, "alpaca", "AAPL", "Trade", "session.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(sourceFile)!);
        await File.WriteAllTextAsync(sourceFile, "{\"symbol\":\"AAPL\",\"price\":213.45}");

        var result = await service.MigrateAsync(
            storageRootWithTrailingSeparator,
            StorageTier.Warm,
            new MigrationOptions(DeleteSource: false, VerifyChecksum: true, ParallelFiles: 1));

        result.Success.Should().BeTrue("a configured storage root with a trailing separator must accept its enumerated child files");
        result.FilesProcessed.Should().Be(1);
        result.FilesFailed.Should().Be(0);
        var targetFile = Path.Combine(_warm, "alpaca", "AAPL", "Trade", "session.jsonl.gz");
        File.Exists(targetFile).Should().BeTrue();
        (await ReadGzipTextAsync(targetFile)).Should().Be("{\"symbol\":\"AAPL\",\"price\":213.45}");
    }

    [Fact]
    public async Task Scenario_ParquetTierRequest_FailsClosedInsteadOfRelabelingJsonlBytes()
    {
        // The old behaviour renamed the target to .parquet without converting the payload, then
        // (with DeleteSource) destroyed the only correct copy. The migration must fail closed.
        var parquetTierService = new TierMigrationService(new StorageOptions
        {
            RootPath = _root,
            Tiering = new TieringOptions
            {
                Enabled = true,
                Tiers =
                [
                    new TierConfig { Name = "Hot", Path = _hot, MaxAgeDays = 7, Format = "jsonl", Compression = CompressionCodec.None },
                    new TierConfig { Name = "Warm", Path = _warm, MaxAgeDays = 90, Format = "parquet", Compression = CompressionCodec.None }
                ]
            }
        });

        var sourceDirectory = Path.Combine(_hot, "alpaca", "AAPL", "Trade");
        Directory.CreateDirectory(sourceDirectory);
        var sourceFile = Path.Combine(sourceDirectory, "session.jsonl");
        await File.WriteAllTextAsync(sourceFile, "{\"symbol\":\"AAPL\",\"price\":213.45}");

        var result = await parquetTierService.MigrateAsync(
            sourceFile,
            StorageTier.Warm,
            new MigrationOptions(DeleteSource: true, VerifyChecksum: true, ParallelFiles: 1));

        result.Success.Should().BeFalse();
        result.FilesFailed.Should().Be(1);
        result.Errors.Should().ContainSingle().Which.Should().Contain("parquet");
        File.Exists(sourceFile).Should().BeTrue("a failed migration must never delete the source");
        Directory.EnumerateFiles(_warm, "*", SearchOption.AllDirectories)
            .Should().BeEmpty("no mislabeled .parquet file may be written");
    }

    [Theory]
    [InlineData(CompressionCodec.Zstd)]
    [InlineData(CompressionCodec.LZ4)]
    public async Task Scenario_UnimplementedCodecTier_FailsClosedInsteadOfWritingPlainBytesUnderCompressedExtension(CompressionCodec codec)
    {
        // Only Gzip compression is implemented; Zstd/LZ4 previously produced an uncompressed
        // copy under a .zst/.lz4 extension that still "verified" and then deleted the source.
        var codecTierService = new TierMigrationService(new StorageOptions
        {
            RootPath = _root,
            Tiering = new TieringOptions
            {
                Enabled = true,
                Tiers =
                [
                    new TierConfig { Name = "Hot", Path = _hot, MaxAgeDays = 7, Format = "jsonl", Compression = CompressionCodec.None },
                    new TierConfig { Name = "Warm", Path = _warm, MaxAgeDays = 90, Format = "jsonl", Compression = codec }
                ]
            }
        });

        var sourceDirectory = Path.Combine(_hot, "polygon", "SPY", "Trade");
        Directory.CreateDirectory(sourceDirectory);
        var sourceFile = Path.Combine(sourceDirectory, "session.jsonl");
        await File.WriteAllTextAsync(sourceFile, "{\"symbol\":\"SPY\",\"price\":500.12}");

        var result = await codecTierService.MigrateAsync(
            sourceFile,
            StorageTier.Warm,
            new MigrationOptions(DeleteSource: true, VerifyChecksum: true, ParallelFiles: 1));

        result.Success.Should().BeFalse();
        result.FilesFailed.Should().Be(1);
        result.Errors.Should().ContainSingle().Which.Should().Contain(codec.ToString());
        File.Exists(sourceFile).Should().BeTrue("a failed migration must never delete the source");
        Directory.EnumerateFiles(_warm, "*", SearchOption.AllDirectories)
            .Should().BeEmpty("no mislabeled compressed file may be written");
    }

    [Fact]
    public async Task Scenario_RetentionPlanning_AgedHotBackfillFilesProduceWarmMigrationActions()
    {
        var sourceDirectory = Path.Combine(_hot, "polygon", "MSFT", "HistoricalBar");
        Directory.CreateDirectory(sourceDirectory);
        var agedFile = Path.Combine(sourceDirectory, "2026-05-01.jsonl");
        var recentFile = Path.Combine(sourceDirectory, "2026-06-29.jsonl");
        await File.WriteAllTextAsync(agedFile, "aged-bars");
        await File.WriteAllTextAsync(recentFile, "recent-bars");
        File.SetLastWriteTimeUtc(agedFile, DateTime.UtcNow.AddDays(-10));
        File.SetLastWriteTimeUtc(recentFile, DateTime.UtcNow.AddDays(-2));

        var plan = await _sut.PlanMigrationAsync(TimeSpan.Zero);

        plan.Actions.Should().ContainSingle(action => action.SourcePath == agedFile).Which.Should().BeEquivalentTo(new
        {
            TargetTier = StorageTier.Warm,
            Reason = "Age > 7 days",
            SizeBytes = new FileInfo(agedFile).Length
        }, options => options.ExcludingMissingMembers());
        plan.Actions.Single().DueAt.Should().BeBefore(DateTimeOffset.UtcNow);
        plan.Actions.Should().NotContain(action => action.SourcePath == recentFile,
            "with no horizon only files already past the tier's age limit are planned");
        plan.EstimatedBytesToMigrate.Should().Be(new FileInfo(agedFile).Length);
    }

    [Fact]
    public async Task PlanMigrationAsync_Horizon_AddsFilesThatBecomeDueWithinIt()
    {
        var sourceDirectory = Path.Combine(_hot, "polygon", "MSFT", "HistoricalBar");
        Directory.CreateDirectory(sourceDirectory);
        var soonFile = Path.Combine(sourceDirectory, "soon.jsonl");
        var laterFile = Path.Combine(sourceDirectory, "later.jsonl");
        await File.WriteAllTextAsync(soonFile, "soon");
        await File.WriteAllTextAsync(laterFile, "later");
        File.SetLastWriteTimeUtc(soonFile, DateTime.UtcNow.AddDays(-5));  // due in ~2 days
        File.SetLastWriteTimeUtc(laterFile, DateTime.UtcNow.AddDays(-1)); // due in ~6 days

        var threeDays = await _sut.PlanMigrationAsync(TimeSpan.FromDays(3));
        var none = await _sut.PlanMigrationAsync(TimeSpan.Zero);

        none.Actions.Should().BeEmpty("neither file is past the 7-day hot limit yet");
        var soon = threeDays.Actions.Should().ContainSingle("only the file reaching 7 days within the horizon is planned").Subject;
        soon.SourcePath.Should().Be(soonFile);
        soon.DueAt.Should().BeAfter(DateTimeOffset.UtcNow);
        soon.Reason.Should().StartWith("Reaches 7 days on ");
        threeDays.Horizon.Should().Be(TimeSpan.FromDays(3));
    }

    [Fact]
    public async Task PlanMigrationAsync_TierWithoutMaxAge_ReceivesFilesFromTheLastAgedTier()
    {
        var cold = Path.Combine(_root, "cold");
        var archive = Path.Combine(_root, "archive");
        Directory.CreateDirectory(cold);
        var service = new TierMigrationService(new StorageOptions
        {
            RootPath = _root,
            Tiering = new TieringOptions
            {
                Enabled = true,
                Tiers =
                [
                    new TierConfig { Name = "Archive", Path = archive, Format = "jsonl", Compression = CompressionCodec.Gzip },
                    new TierConfig { Name = "Hot", Path = _hot, MaxAgeDays = 7, Format = "jsonl" },
                    new TierConfig { Name = "Cold", Path = cold, MaxAgeDays = 180, Format = "jsonl", Compression = CompressionCodec.Gzip }
                ]
            }
        });
        var agedCold = Path.Combine(cold, "SPY", "old.jsonl.gz");
        Directory.CreateDirectory(Path.GetDirectoryName(agedCold)!);
        await File.WriteAllTextAsync(agedCold, "old");
        File.SetLastWriteTimeUtc(agedCold, DateTime.UtcNow.AddDays(-200));

        var plan = await service.PlanMigrationAsync(TimeSpan.Zero);

        plan.Actions.Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            SourcePath = agedCold,
            TargetTier = StorageTier.Archive,
            Reason = "Age > 180 days"
        }, options => options.ExcludingMissingMembers());
    }

    [Fact]
    public async Task PlanMigrationAsync_TierNameThatIsNotAStorageTier_IsSkippedNotMappedToWarm()
    {
        var nearline = Path.Combine(_root, "nearline");
        var cold = Path.Combine(_root, "cold");
        var service = new TierMigrationService(new StorageOptions
        {
            RootPath = _root,
            Tiering = new TieringOptions
            {
                Enabled = true,
                Tiers =
                [
                    new TierConfig { Name = "Hot", Path = _hot, MaxAgeDays = 7, Format = "jsonl" },
                    new TierConfig { Name = "Nearline", Path = nearline, MaxAgeDays = 30, Format = "jsonl" },
                    new TierConfig { Name = "Cold", Path = cold, MaxAgeDays = 180, Format = "jsonl" }
                ]
            }
        });
        var agedHot = Path.Combine(_hot, "aged.jsonl");
        await File.WriteAllTextAsync(agedHot, "aged");
        File.SetLastWriteTimeUtc(agedHot, DateTime.UtcNow.AddDays(-10));

        var plan = await service.PlanMigrationAsync(TimeSpan.Zero);

        plan.Actions.Should().ContainSingle().Which.TargetTier.Should().Be(StorageTier.Cold,
            "MigrateAsync cannot address a tier named 'Nearline', so the chain skips to the next addressable tier");
    }

    [Fact]
    public async Task Scenario_RetentionPlanning_SkipsProviderSidecarsAndOperatorNotes()
    {
        var sourceDirectory = Path.Combine(_hot, "alpaca", "AAPL", "Trade");
        Directory.CreateDirectory(sourceDirectory);
        var tradeFile = Path.Combine(sourceDirectory, "2026-06-01.jsonl");
        var compressedFile = Path.Combine(sourceDirectory, "2026-06-02.jsonl.zst");
        var parquetFile = Path.Combine(sourceDirectory, "2026-06-03.parquet");
        var checksumSidecar = Path.Combine(sourceDirectory, "2026-06-01.jsonl.sha256");
        var operatorNote = Path.Combine(sourceDirectory, "notes.txt");
        await File.WriteAllTextAsync(tradeFile, "trade");
        await File.WriteAllTextAsync(compressedFile, "compressed");
        await File.WriteAllTextAsync(parquetFile, "parquet");
        await File.WriteAllTextAsync(checksumSidecar, "checksum");
        await File.WriteAllTextAsync(operatorNote, "operator note");

        foreach (var path in new[] { tradeFile, compressedFile, parquetFile, checksumSidecar, operatorNote })
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-10));

        var plan = await _sut.PlanMigrationAsync(TimeSpan.FromDays(30));

        plan.Actions.Select(action => action.SourcePath)
            .Should()
            .BeEquivalentTo(new[] { tradeFile, compressedFile, parquetFile });
        plan.Actions.Should().NotContain(action => action.SourcePath == checksumSidecar);
        plan.Actions.Should().NotContain(action => action.SourcePath == operatorNote);
        plan.EstimatedBytesToMigrate.Should().Be(
            new FileInfo(tradeFile).Length +
            new FileInfo(compressedFile).Length +
            new FileInfo(parquetFile).Length);
    }

    [Fact]
    public async Task Scenario_MigrationCancellation_CancelledRolloverLeavesSourceEvidenceInPlace()
    {
        var sourceFile = Path.Combine(_hot, "cancelled-session.jsonl");
        await File.WriteAllTextAsync(sourceFile, "{\"symbol\":\"SPY\",\"price\":500.00}");
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = () => _sut.MigrateAsync(
            sourceFile,
            StorageTier.Warm,
            new MigrationOptions(DeleteSource: true, VerifyChecksum: false, ParallelFiles: 1),
            cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        File.Exists(sourceFile).Should().BeTrue();
        Directory.EnumerateFiles(_warm, "*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-2)]
    public async Task Scenario_OperatorMisconfiguredParallelism_FailsClosedWithoutMovingEvidence(int parallelFiles)
    {
        var sourceFile = Path.Combine(_hot, "misconfigured-session.jsonl");
        await File.WriteAllTextAsync(sourceFile, "{\"symbol\":\"MSFT\",\"price\":420.00}");

        var result = await _sut.MigrateAsync(
            sourceFile,
            StorageTier.Warm,
            new MigrationOptions(DeleteSource: true, VerifyChecksum: true, ParallelFiles: parallelFiles));

        result.Success.Should().BeFalse();
        result.FilesProcessed.Should().Be(0);
        result.FilesFailed.Should().Be(0);
        result.BytesProcessed.Should().Be(0);
        result.Errors.Should().ContainSingle(error => error.Contains("ParallelFiles must be at least 1", StringComparison.Ordinal));
        File.Exists(sourceFile).Should().BeTrue("operator misconfiguration must not delete hot-tier evidence");
        Directory.EnumerateFiles(_warm, "*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Fact]
    public async Task Scenario_SourceOutsideStorageRoot_IsRefusedWithoutReadingOrDeletingTheFile()
    {
        var outsideDirectory = Path.Combine(Path.GetTempPath(), $"meridian-outside-root-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outsideDirectory);
        try
        {
            var outsideFile = Path.Combine(outsideDirectory, "secrets.jsonl");
            await File.WriteAllTextAsync(outsideFile, "{\"symbol\":\"AAPL\",\"price\":213.45}");
            var traversalSource = Path.Combine(_root, "hot", "..", "..", Path.GetFileName(outsideDirectory), "secrets.jsonl");

            var result = await _sut.MigrateAsync(
                traversalSource,
                StorageTier.Warm,
                new MigrationOptions(DeleteSource: true, VerifyChecksum: true, ParallelFiles: 1));

            result.Success.Should().BeFalse();
            result.FilesProcessed.Should().Be(0);
            result.Errors.Should().ContainSingle(error => error.Contains("outside the storage root", StringComparison.Ordinal));
            File.Exists(outsideFile).Should().BeTrue("a refused out-of-root migration must not delete the source");
            Directory.EnumerateFiles(_warm, "*", SearchOption.AllDirectories).Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(outsideDirectory, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scenario_SourceLinkEscape_IsRefusedWithoutReadingOrDeletingOutsideEvidence(bool directoryLink)
    {
        var outside = Path.Combine(_root, "..", $"tier-outside-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outside);
        var evidence = Path.Combine(outside, "evidence.jsonl");
        await File.WriteAllTextAsync(evidence, "outside evidence");
        var link = Path.Combine(_hot, directoryLink ? "linked-directory" : "linked-file.jsonl");
        try
        {
            if (directoryLink)
                Directory.CreateSymbolicLink(link, outside);
            else
                File.CreateSymbolicLink(link, evidence);

            var requested = directoryLink ? Path.Combine(link, "evidence.jsonl") : link;
            var result = await _sut.MigrateAsync(requested, StorageTier.Warm,
                new MigrationOptions(DeleteSource: true, VerifyChecksum: true));

            result.Success.Should().BeFalse();
            result.FilesProcessed.Should().Be(0);
            (await File.ReadAllTextAsync(evidence)).Should().Be("outside evidence");
            Directory.EnumerateFileSystemEntries(_warm).Should().BeEmpty();
        }
        finally
        {
            if (directoryLink)
                Directory.Delete(link);
            else
                File.Delete(link);
            Directory.Delete(outside, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scenario_BulkSourceLinkRefusal_RetainsSuccessfulSafeSibling(bool directoryLink)
    {
        var outside = Path.Combine(_root, "..", $"tier-outside-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outside);
        var evidence = Path.Combine(outside, "evidence.jsonl");
        await File.WriteAllTextAsync(evidence, "outside evidence");
        var safe = Path.Combine(_hot, "safe.jsonl");
        await File.WriteAllTextAsync(safe, "safe evidence");
        var link = Path.Combine(_hot, directoryLink ? "linked-directory" : "linked-file.jsonl");
        try
        {
            if (directoryLink)
                Directory.CreateSymbolicLink(link, outside);
            else
                File.CreateSymbolicLink(link, evidence);

            var result = await _sut.MigrateAsync(_hot, StorageTier.Warm,
                new MigrationOptions(DeleteSource: true, VerifyChecksum: true, ParallelFiles: 1));

            result.Success.Should().BeFalse();
            result.FilesProcessed.Should().Be(1);
            result.FilesFailed.Should().Be(1);
            File.Exists(safe).Should().BeFalse();
            File.Exists(Path.Combine(_warm, "safe.jsonl.gz")).Should().BeTrue();
            (await File.ReadAllTextAsync(evidence)).Should().Be("outside evidence");
            Directory.EnumerateFiles(_warm, "*", SearchOption.AllDirectories).Should().ContainSingle();
        }
        finally
        {
            if (directoryLink)
                Directory.Delete(link);
            else
                File.Delete(link);
            Directory.Delete(outside, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scenario_TargetLinkEscape_IsRefusedIncludingFinalCompressionPath(bool directoryLink)
    {
        var outside = Path.Combine(_root, "..", $"tier-outside-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outside);
        var evidence = Path.Combine(outside, "evidence.jsonl.gz");
        await File.WriteAllTextAsync(evidence, "outside evidence");
        // The target keeps the source's path inside its tier, so a link at warm/nested sits on
        // the migration's write path for hot/nested/evidence.jsonl.
        Directory.CreateDirectory(Path.Combine(_hot, "nested"));
        var source = Path.Combine(_hot, "nested", "evidence.jsonl");
        await File.WriteAllTextAsync(source, "source evidence");
        var parent = Path.Combine(_warm, "nested");
        var link = directoryLink ? parent : Path.Combine(parent, "evidence.jsonl.gz");
        try
        {
            if (directoryLink)
                Directory.CreateSymbolicLink(link, outside);
            else
            {
                Directory.CreateDirectory(parent);
                File.CreateSymbolicLink(link, evidence);
            }

            var result = await _sut.MigrateAsync(source, StorageTier.Warm,
                new MigrationOptions(DeleteSource: true, VerifyChecksum: true));

            result.Success.Should().BeFalse();
            result.FilesProcessed.Should().Be(0);
            result.FilesFailed.Should().Be(1);
            (await File.ReadAllTextAsync(source)).Should().Be("source evidence");
            (await File.ReadAllTextAsync(evidence)).Should().Be("outside evidence");
            Directory.EnumerateFiles(outside).Should().ContainSingle();
        }
        finally
        {
            if (directoryLink)
                Directory.Delete(link);
            else
                File.Delete(link);
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task Scenario_TrustedParentAliasAboveConfiguredRoots_RemainsSupported()
    {
        var physical = Path.Combine(_root, "..", $"tier-admin-root-{Guid.NewGuid():N}");
        var physicalData = Path.Combine(physical, "data");
        Directory.CreateDirectory(physicalData);
        var alias = Path.Combine(_root, "admin-parent");
        Directory.CreateSymbolicLink(alias, physical);
        try
        {
            var root = Path.Combine(alias, "data");
            var warm = Path.Combine(alias, "archive");
            var source = Path.Combine(root, "evidence.jsonl");
            await File.WriteAllTextAsync(source, "authorized evidence");
            var service = new TierMigrationService(new StorageOptions
            {
                RootPath = root,
                Tiering = new TieringOptions
                {
                    Enabled = true,
                    Tiers = [new TierConfig { Name = "Warm", Path = warm, Compression = CompressionCodec.Gzip }]
                }
            });

            var result = await service.MigrateAsync(source, StorageTier.Warm,
                new MigrationOptions(DeleteSource: true, VerifyChecksum: true));

            result.Success.Should().BeTrue();
            result.FilesProcessed.Should().Be(1);
            (await ReadGzipTextAsync(Path.Combine(warm, "evidence.jsonl.gz"))).Should().Be("authorized evidence");
            File.Exists(source).Should().BeFalse();
        }
        finally
        {
            Directory.Delete(alias);
            Directory.Delete(physical, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scenario_ConfiguredRootReparsePoint_IsRefusedBeforeMutation(bool targetRoot)
    {
        var outside = Path.Combine(_root, "..", $"tier-outside-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outside);
        var evidence = Path.Combine(outside, "evidence.jsonl");
        await File.WriteAllTextAsync(evidence, "outside evidence");
        var link = targetRoot ? _warm : Path.Combine(_root, "linked-root");
        if (targetRoot)
            Directory.Delete(_warm);
        Directory.CreateSymbolicLink(link, outside);
        try
        {
            var source = targetRoot ? Path.Combine(_hot, "source.jsonl") : Path.Combine(link, "evidence.jsonl");
            if (targetRoot)
                await File.WriteAllTextAsync(source, "source evidence");
            var service = targetRoot ? _sut : new TierMigrationService(new StorageOptions
            {
                RootPath = link,
                Tiering = new TieringOptions
                {
                    Enabled = true,
                    Tiers = [new TierConfig { Name = "Warm", Path = _warm, Compression = CompressionCodec.Gzip }]
                }
            });

            var result = await service.MigrateAsync(source, StorageTier.Warm,
                new MigrationOptions(DeleteSource: true, VerifyChecksum: true));

            result.Success.Should().BeFalse();
            result.FilesProcessed.Should().Be(0);
            File.Exists(source).Should().BeTrue();
            (await File.ReadAllTextAsync(evidence)).Should().Be("outside evidence");
            Directory.EnumerateFileSystemEntries(outside).Should().ContainSingle();
        }
        finally
        {
            Directory.Delete(link);
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task MigrateAsync_KeepsThePathInsideTheTier_SoRepeatedMigrationsDoNotNestTierFolders()
    {
        var cold = Path.Combine(_root, "cold");
        var service = new TierMigrationService(new StorageOptions
        {
            RootPath = _root,
            Tiering = new TieringOptions
            {
                Enabled = true,
                Tiers =
                [
                    new TierConfig { Name = "Hot", Path = _hot, MaxAgeDays = 7, Format = "jsonl", Compression = CompressionCodec.None },
                    new TierConfig { Name = "Warm", Path = _warm, MaxAgeDays = 90, Format = "jsonl", Compression = CompressionCodec.None },
                    new TierConfig { Name = "Cold", Path = cold, MaxAgeDays = 180, Format = "jsonl", Compression = CompressionCodec.None }
                ]
            }
        });
        var source = Path.Combine(_hot, "AAPL", "Trade", "2026-06-01.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        await File.WriteAllTextAsync(source, "{\"symbol\":\"AAPL\"}");

        (await service.MigrateAsync(source, StorageTier.Warm, new MigrationOptions(DeleteSource: true))).Success.Should().BeTrue();
        var inWarm = Path.Combine(_warm, "AAPL", "Trade", "2026-06-01.jsonl");
        File.Exists(inWarm).Should().BeTrue("hot/AAPL/... moves to warm/AAPL/..., not warm/hot/AAPL/...");

        (await service.MigrateAsync(inWarm, StorageTier.Cold, new MigrationOptions(DeleteSource: true))).Success.Should().BeTrue();

        File.Exists(Path.Combine(cold, "AAPL", "Trade", "2026-06-01.jsonl")).Should().BeTrue();
        Directory.Exists(Path.Combine(cold, "warm")).Should().BeFalse();
        Directory.Exists(Path.Combine(cold, "hot")).Should().BeFalse();
    }

    [Fact]
    public async Task MigrateAsync_TierAtTheStorageRoot_UsesTheMostSpecificContainingTier()
    {
        // A hot tier configured as the storage root also "contains" the warm folder; a warm file
        // must still be taken relative to warm, not to the root.
        var cold = Path.Combine(_root, "cold");
        var service = new TierMigrationService(new StorageOptions
        {
            RootPath = _root,
            Tiering = new TieringOptions
            {
                Enabled = true,
                Tiers =
                [
                    new TierConfig { Name = "Hot", Path = _root, MaxAgeDays = 7, Format = "jsonl", Compression = CompressionCodec.None },
                    new TierConfig { Name = "Warm", Path = _warm, MaxAgeDays = 90, Format = "jsonl", Compression = CompressionCodec.None },
                    new TierConfig { Name = "Cold", Path = cold, MaxAgeDays = 180, Format = "jsonl", Compression = CompressionCodec.None }
                ]
            }
        });
        var source = Path.Combine(_warm, "SPY", "2026-06-01.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        await File.WriteAllTextAsync(source, "{\"symbol\":\"SPY\"}");

        (await service.MigrateAsync(source, StorageTier.Cold, new MigrationOptions())).Success.Should().BeTrue();

        File.Exists(Path.Combine(cold, "SPY", "2026-06-01.jsonl")).Should().BeTrue();
    }

    [Fact]
    public async Task Scenario_WindowsCaseEquivalentSource_UsesDiscoveredCanonicalPath()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var source = Path.Combine(_hot, "case-preserved.jsonl");
        await File.WriteAllTextAsync(source, "source evidence");

        var result = await _sut.MigrateAsync(source.ToUpperInvariant(), StorageTier.Warm,
            new MigrationOptions(DeleteSource: false, VerifyChecksum: true));

        result.Success.Should().BeTrue();
        result.FilesProcessed.Should().Be(1);
        File.Exists(Path.Combine(_warm, "case-preserved.jsonl.gz")).Should().BeTrue();
        File.Exists(source).Should().BeTrue();
    }

    [Fact]
    public async Task Scenario_TierObservability_StatisticsReportHotAndWarmEvidenceInventory()
    {
        var firstHotFile = Path.Combine(_hot, "alpaca", "AAPL", "Trade", "2026-06-28.jsonl");
        var secondHotFile = Path.Combine(_hot, "alpaca", "MSFT", "Trade", "2026-06-28.jsonl");
        var warmFile = Path.Combine(_warm, "polygon", "SPY", "HistoricalBar", "2026-05-01.jsonl.gz");
        Directory.CreateDirectory(Path.GetDirectoryName(firstHotFile)!);
        Directory.CreateDirectory(Path.GetDirectoryName(secondHotFile)!);
        Directory.CreateDirectory(Path.GetDirectoryName(warmFile)!);
        await File.WriteAllTextAsync(firstHotFile, "first-hot");
        await File.WriteAllTextAsync(secondHotFile, "second-hot");
        await File.WriteAllTextAsync(warmFile, "warm");
        var oldest = DateTime.UtcNow.AddDays(-6);
        var newest = DateTime.UtcNow.AddDays(-1);
        File.SetLastWriteTimeUtc(firstHotFile, oldest);
        File.SetLastWriteTimeUtc(secondHotFile, newest);
        File.SetLastWriteTimeUtc(warmFile, DateTime.UtcNow.AddDays(-30));

        var statistics = await _sut.GetTierStatisticsAsync();

        statistics.TierInfo.Should().ContainKeys(StorageTier.Hot, StorageTier.Warm);
        var hotInfo = statistics.TierInfo[StorageTier.Hot];
        hotInfo.FileCount.Should().Be(2);
        hotInfo.TotalBytes.Should().Be(new FileInfo(firstHotFile).Length + new FileInfo(secondHotFile).Length);
        hotInfo.OldestFile.Should().BeCloseTo(oldest, TimeSpan.FromSeconds(2));
        hotInfo.NewestFile.Should().BeCloseTo(newest, TimeSpan.FromSeconds(2));

        var warmInfo = statistics.TierInfo[StorageTier.Warm];
        warmInfo.FileCount.Should().Be(1);
        warmInfo.TotalBytes.Should().Be(new FileInfo(warmFile).Length);
    }

    [Fact]
    public async Task Scenario_TierClassification_UsesConfiguredRetentionBoundaries()
    {
        var recentFile = Path.Combine(_hot, "recent.jsonl");
        var warmCandidate = Path.Combine(_hot, "warm-candidate.jsonl");
        var archiveCandidate = Path.Combine(_hot, "archive-candidate.jsonl");
        await File.WriteAllTextAsync(recentFile, "recent");
        await File.WriteAllTextAsync(warmCandidate, "warm");
        await File.WriteAllTextAsync(archiveCandidate, "archive");
        File.SetLastWriteTimeUtc(recentFile, DateTime.UtcNow.AddDays(-2));
        File.SetLastWriteTimeUtc(warmCandidate, DateTime.UtcNow.AddDays(-30));
        File.SetLastWriteTimeUtc(archiveCandidate, DateTime.UtcNow.AddDays(-120));

        _sut.DetermineTargetTier(recentFile).Should().Be(StorageTier.Hot);
        _sut.DetermineTargetTier(warmCandidate).Should().Be(StorageTier.Warm);
        _sut.DetermineTargetTier(archiveCandidate).Should().Be(StorageTier.Archive);
    }

    private static async Task<string> ReadGzipTextAsync(string path)
    {
        await using var file = File.OpenRead(path);
        await using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip);
        return await reader.ReadToEndAsync();
    }
}
