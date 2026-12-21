using FluentAssertions;
using Meridian.Contracts.Domain;
using Meridian.Storage;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Services;
using Meridian.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Storage;

public sealed class FileMaintenanceHistoryTests : TempDirectoryTestBase
{
    [Fact]
    public async Task ActiveSeal_PreventsCompressionAndDefragmentationUntilRetirement()
    {
        var options = new StorageOptions { RootPath = TestDataRoot, NamingConvention = FileNamingConvention.Flat };
        var day = new DateOnly(2024, 1, 2);
        var source = CreateTestFile("SPY_trade_20240102.jsonl", "{\"price\":125.000125}\n");
        var fragment = CreateTestFile("SPY_trade_20240102.merged-11111111111111111111111111111111.jsonl", "{\"price\":120.000010}\n");
        foreach (var path in new[] { source, fragment })
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-3));
        var store = new FileResearchWorkingSetStore(options);
        var seal = await store.SealAsync(new ResearchWorkingSetRequest("Prices", ["SPY"], day, day), "analyst");
        var maintenance = new FileMaintenanceService(options);

        var compressed = await maintenance.CompressAsync(new FileCompressionOptions(Paths: [source]));
        compressed.Success.Should().BeFalse();
        compressed.Errors.Should().ContainSingle().Which.Should().Contain(seal.WorkingSetId);
        File.Exists(source + ".gz").Should().BeFalse();
        foreach (var preview in new[] { true, false })
        {
            var merge = await maintenance.DefragmentAsync(new DefragOptions(DryRun: preview));
            merge.Errors.Should().ContainSingle().Which.Should().Contain(seal.WorkingSetId);
            merge.FilesDeleted.Should().Be(0);
            merge.FilesCreated.Should().Be(0);
        }
        (await store.VerifyAsync(seal.WorkingSetId))!.Integrity.Should().Be(ResearchWorkingSetIntegrity.Intact);

        await store.RetireAsync(seal.WorkingSetId, "Study closed", "analyst");
        (await maintenance.DefragmentAsync(new DefragOptions())).FilesDeleted.Should().Be(2);
    }

    [Fact]
    public async Task Compression_SealPublishedDuringStagingBlocksTheConversion()
    {
        var options = new StorageOptions { RootPath = TestDataRoot };
        var day = new DateOnly(2024, 1, 2);
        var source = CreateTestFile("SPY/Trade/2024-01-02.jsonl", "{\"price\":123.000125}\n");
        var store = new FileResearchWorkingSetStore(options);
        string? id = null;
        var maintenance = new FileMaintenanceService(options)
        {
            CompressionCheckpoint = stage =>
            {
                if (stage == CompressionPublicationStage.StagedVerified)
                {
                    var request = new ResearchWorkingSetRequest("Late seal", ["SPY"], day, day);
                    id = Task.Run(() => store.SealAsync(request, "analyst")).GetAwaiter().GetResult().WorkingSetId;
                }
            }
        };

        var result = await maintenance.CompressAsync(new FileCompressionOptions(BackupBeforeCompression: false));

        id.Should().NotBeNull();
        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Should().Contain(id!);
        File.Exists(source + ".gz").Should().BeFalse();
        (await store.VerifyAsync(id!))!.Integrity.Should().Be(ResearchWorkingSetIntegrity.Intact);
    }

    [Fact]
    public async Task Migration_DoesNotRetireAnArchiveWithAnActiveAppendLease()
    {
        var options = Options(TestDataRoot, Path.Combine(TestDataRoot, "warm"));
        var source = CreateTestFile("SPY/Trade/2024-01-02.jsonl", "{\"price\":123.000125}\n");
        (await new FileMaintenanceService(options).CompressAsync(new FileCompressionOptions())).Success.Should().BeTrue();
        var archive = source + ".gz";
        var migration = new TierMigrationService(options);
        var move = new MigrationOptions(DeleteSource: true);
        await using (await Meridian.Storage.Archival.ArchiveAppendLock.AcquireAsync(
            archive, TimeSpan.FromSeconds(5), CancellationToken.None))
        {
            var refusal = await migration.MigrateAsync(archive, StorageTier.Warm, move);
            refusal.Success.Should().BeFalse();
            refusal.Errors.Should().ContainSingle().Which.Should().Contain("open for writing");
            File.Exists(archive).Should().BeTrue();
        }
        (await migration.MigrateAsync(archive, StorageTier.Warm, move)).Success.Should().BeTrue();
        File.Exists(archive).Should().BeFalse();
    }

    [Fact]
    public async Task RootMaintenance_KeepsOwnedAndLegacyPositionsReadableAtTheirOriginalScope()
    {
        var options = Options(TestDataRoot, Path.Combine(TestDataRoot, "warm"));
        var migration = new TierMigrationService(options);
        var maintenance = new FileMaintenanceService(options);
        var lifecycle = new LifecyclePolicyEngine(options, migration, maintenance, NullLogger<LifecyclePolicyEngine>.Instance);
        var owner = new PositionSnapshotOwnerScope(
            "tenant", "company", "fund", Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"), "entity");
        var legacy = new AccountSnapshotRecord("run", "account", "Account", "Brokerage", 123.000125m,
            0m, 0m, 0m, [], DateTimeOffset.UnixEpoch);
        var owned = legacy with
        {
            TenantId = owner.TenantId,
            CompanyId = owner.CompanyId,
            FundProfileId = owner.FundProfileId,
            LedgerBookId = owner.LedgerBookId,
            EntityId = owner.EntityId,
            Cash = 456.999875m
        };
        var store = new JsonlPositionSnapshotStore(options, NullLogger<JsonlPositionSnapshotStore>.Instance);
        await store.SaveSnapshotAsync(legacy);
        await store.SaveSnapshotAsync(owned);
        var snapshots = Directory.GetFiles(TestDataRoot, "snapshots.jsonl", SearchOption.AllDirectories);
        snapshots.Should().HaveCount(2);
        foreach (var path in snapshots)
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddYears(-3));

        var market = CreateTestFile("SPY/Trade/2024-01-02.jsonl", "{\"price\":123.000125}\n");
        File.SetLastWriteTimeUtc(market, DateTime.UtcNow.AddYears(-3));
        (await lifecycle.EvaluateAsync()).FilesEvaluated.Should().Be(1);
        (await migration.PlanMigrationAsync(TimeSpan.Zero)).Actions.Should().ContainSingle().Which.SourcePath.Should().Be(market);
        (await maintenance.CompressAsync(new FileCompressionOptions(DryRun: true))).FilesProcessed.Should().Be(1);

        var move = new MigrationOptions(DeleteSource: true);
        foreach (var path in snapshots)
        {
            (await migration.MigrateAsync(path, StorageTier.Warm, move)).Success.Should().BeFalse();
            (await maintenance.CompressAsync(new FileCompressionOptions(Paths: [path]))).Success.Should().BeFalse();
            var action = new LifecycleAction(path, LifecycleActionType.Archive, StorageTier.Hot, StorageTier.Warm, "stale", 1);
            (await lifecycle.ExecuteAsync([action])).ActionsFailed.Should().Be(1);
        }

        (await migration.MigrateAsync(TestDataRoot, StorageTier.Warm, move)).FilesProcessed.Should().Be(1);
        File.Exists(market).Should().BeFalse();
        var sibling = CreateTestFile("QQQ/Trade/2024-01-02.jsonl", "{\"price\":333.25}\n");
        var compression = await maintenance.CompressAsync(new FileCompressionOptions(BackupBeforeCompression: false));
        compression.Success.Should().BeTrue();
        compression.FilesCompressed.Should().Be(1);
        compression.Deferred.Should().ContainSingle();
        File.Exists(sibling + ".gz").Should().BeTrue();
        var retrieval = new MarketDataArchiveRetrievalService(options);
        var preview = await retrieval.PreviewAsync("SPY/Trade/2024-01-02.jsonl");
        preview.CanRetrieve.Should().BeTrue();
        var result = await retrieval.RetrieveAsync(
            new MarketDataArchiveRetrievalRequest(preview.LogicalPath, preview.ReceiptId!, "Verify retained observations"),
            "test-operator");
        result.Status.Should().Be(MarketDataArchiveRetrievalStatus.Retrieved);
        (await File.ReadAllTextAsync(market)).Should().Be("{\"price\":123.000125}\n");

        var restarted = new JsonlPositionSnapshotStore(options, NullLogger<JsonlPositionSnapshotStore>.Instance);
        (await restarted.GetLatestSnapshotAsync("run", "account")).Should().BeEquivalentTo(legacy);
        (await restarted.GetLatestSnapshotAsync("run", "account", owner)).Should().BeEquivalentTo(owned);
        (await restarted.GetLatestSnapshotAsync("run", "account", owner with { TenantId = "other" })).Should().BeNull();
    }

    [Theory]
    [InlineData("ledger")]
    [InlineData("Reconciliation")]
    [InlineData("operations")]
    [InlineData("_lifecycle")]
    [InlineData("portfolios")]
    public async Task ProtectedPathInsideTier_IsExcludedFromDiscoveryAndDirectMaintenance(string folder)
    {
        var hot = CreateTestSubdirectory("hot");
        var warm = Path.Combine(TestDataRoot, "warm");
        var options = Options(hot, warm);
        var migration = new TierMigrationService(options);
        var maintenance = new FileMaintenanceService(options);
        var relative = Path.Combine("hot", folder, "DELETED_account", "history.jsonl");
        var file = CreateTestFile(relative, "{}\npartial\n");
        var checksum = CreateTestFile(relative + ".sha256", "retained evidence");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddYears(-3));

        (await migration.PlanMigrationAsync(TimeSpan.Zero)).Actions.Should().BeEmpty();
        (await migration.MigrateAsync(file, StorageTier.Warm, new MigrationOptions())).Success.Should().BeFalse();
        (await migration.MigrateAsync(hot, StorageTier.Warm, new MigrationOptions(DeleteSource: true))).FilesProcessed.Should().Be(0);
        (await maintenance.FindOrphansAsync()).OrphanedFiles.Should().BeEmpty();
        (await maintenance.RepairAsync(new RepairOptions(RepairStrategy.TruncateCorrupted))).FilesProcessed.Should().Be(0);
        (await maintenance.CompressAsync(new FileCompressionOptions())).FilesProcessed.Should().Be(0);
        (await File.ReadAllTextAsync(file)).Should().Be("{}\npartial\n");
        (await File.ReadAllTextAsync(checksum)).Should().Be("retained evidence");
        Directory.Exists(warm).Should().BeFalse();
    }

    [Fact]
    public async Task Compression_UnreadableTransitionHistoryPreservesCandidatesAndReceipts()
    {
        var options = Options(TestDataRoot, Path.Combine(TestDataRoot, "warm"));
        var file = CreateTestFile("SPY/Trade/2024-01-02.jsonl", "{}\n");
        var log = new MarketDataTierTransitionLog(TestDataRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(log.LogPath)!);
        const string unsupported = "{\"schemaVersion\":999}\n";
        await File.WriteAllTextAsync(log.LogPath, unsupported);

        var result = await new FileMaintenanceService(options).CompressAsync(new FileCompressionOptions());

        result.Success.Should().BeFalse();
        result.RecoveryCopies.Should().BeEmpty();
        (await File.ReadAllTextAsync(file)).Should().Be("{}\n");
        (await File.ReadAllTextAsync(log.LogPath)).Should().Be(unsupported);
    }

    [Fact]
    public async Task MisconfiguredTargetInPortfolioStore_ProducesNoPlanAndKeepsTheSource()
    {
        var target = Path.Combine(TestDataRoot, "portfolios", "owned");
        var migration = new TierMigrationService(Options(TestDataRoot, target));
        var file = CreateTestFile("SPY/Trade/2024-01-02.jsonl", "{}\n");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddYears(-3));

        (await migration.PlanMigrationAsync(TimeSpan.Zero)).Actions.Should().BeEmpty();
        var result = await migration.MigrateAsync(file, StorageTier.Warm, new MigrationOptions(DeleteSource: true));
        result.Success.Should().BeFalse();
        File.Exists(file).Should().BeTrue();
        Directory.Exists(target).Should().BeFalse();
    }

    private StorageOptions Options(string hot, string warm) => new()
    {
        RootPath = TestDataRoot,
        Tiering = new TieringOptions
        {
            Enabled = true,
            Tiers =
            [
                new TierConfig { Name = "Hot", Path = hot, MaxAgeDays = 7 },
                new TierConfig { Name = "Warm", Path = warm }
            ]
        }
    };
}
