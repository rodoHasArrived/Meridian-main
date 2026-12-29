using System.IO.Compression;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Integrity;
using Meridian.Storage;
using AtomicFileWriter = Meridian.Storage.Archival.AtomicFileWriter;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Maintenance;
using Meridian.Storage.Policies;
using Meridian.Storage.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Storage.Lifecycle;

/// <summary>
/// Guards the identity and integrity of market data that tier migration moves. The failure modes
/// under guard: a partition moved to <c>{root}/warm/AAPL/...</c> being read as symbol "WARM", so the
/// holds and retained backtests that protect AAPL stop covering it and retention deletes it; a move
/// that removes its source without retained evidence; a failed move presented as an archive; and an
/// archived copy that silently changed. All data is synthetic and lives in an isolated temporary root.
/// </summary>
public sealed class MarketDataTierLifecycleTests : IDisposable
{
    private static readonly DateOnly OldDay = new(2024, 1, 2);
    private const string AaplPayload =
        "{\"symbol\":\"AAPL\",\"price\":185.6400,\"size\":100,\"ts\":\"2024-01-02T14:30:00Z\"}\n" +
        "{\"symbol\":\"AAPL\",\"price\":185.6500,\"size\":250,\"ts\":\"2024-01-02T14:30:01Z\"}\n";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-tests", $"tier-lifecycle-{Guid.NewGuid():N}");
    private readonly string _hot;
    private readonly string _warm;
    private readonly StorageOptions _options;
    private readonly List<ScheduledArchiveMaintenanceService> _services = new();

    public MarketDataTierLifecycleTests()
    {
        _hot = Path.Combine(_root, "hot");
        _warm = Path.Combine(_root, "warm");
        Directory.CreateDirectory(_hot);
        Directory.CreateDirectory(_warm);
        _options = new StorageOptions
        {
            RootPath = _root,
            RetentionDays = 30,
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
        foreach (var service in _services)
            service.Dispose();
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup of the synthetic root.
        }
    }

    [Fact]
    public void StorageLocation_ResolvesTheTierAndATierIndependentLogicalPath()
    {
        var inRoot = MarketDataStorageLocation.Resolve(_options, Path.Combine(_root, "AAPL", "Trade", "2024-01-02.jsonl"));
        var inHot = MarketDataStorageLocation.Resolve(_options, Path.Combine(_hot, "AAPL", "Trade", "2024-01-02.jsonl"));
        var inWarm = MarketDataStorageLocation.Resolve(_options, Path.Combine(_warm, "AAPL", "Trade", "2024-01-02.jsonl.gz"));

        inRoot.TierName.Should().BeNull();
        inRoot.LogicalPath.Should().Be("AAPL/Trade/2024-01-02.jsonl");
        inHot.TierName.Should().Be("Hot");
        inWarm.TierName.Should().Be("Warm");
        inWarm.TierRelativePath.Should().Be("AAPL/Trade/2024-01-02.jsonl.gz");
        new[] { inHot.LogicalPath, inWarm.LogicalPath }.Should().OnlyContain(path => path == inRoot.LogicalPath,
            "the same partition keeps one logical identity in every tier and compression");
    }

    [Fact]
    public void PartitionScope_OfATieredFile_IsItsMarketScope_NotTheTierFolder()
    {
        var policy = new JsonlStoragePolicy(_options);

        var scope = MarketDataPartitionScope.FromPath(_options, policy, Path.Combine(_warm, "AAPL", "Trade", "2024-01-02.jsonl.gz"));

        scope.Symbol.Should().Be("AAPL", "the tier folder is not a symbol");
        scope.EventType.Should().Be("Trade");
        scope.PeriodStart.Should().Be(OldDay);
        scope.PeriodEnd.Should().Be(OldDay);
    }

    [Fact]
    public async Task RetentionSweep_AfterTierMigration_StillPreservesDataARetainedBacktestRead()
    {
        // Fixture A across tiers: before tier-aware identity, the archived AAPL partition parsed as
        // symbol "WARM", the AAPL backtest no longer covered it, and retention deleted it.
        var aapl = await ArchiveToWarmAsync("AAPL", AaplPayload);
        var msft = await ArchiveToWarmAsync("MSFT", "{\"symbol\":\"MSFT\",\"price\":372.1000}\n");
        var backtest = new MarketDataDependency("strategy-run:run-aapl", "RetainedBacktest", "Read AAPL in January 2024",
            ["AAPL"], new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 31));
        var sut = CreateSweep([new FixedDependencySource([backtest])]);

        var execution = await sut.ExecuteMaintenanceAsync(MaintenanceTaskType.RetentionEnforcement);

        File.Exists(aapl).Should().BeTrue("the retained backtest read AAPL, wherever the partition now lives");
        File.Exists(msft).Should().BeFalse("no hold or dependent covers MSFT");
        execution.LogMessages.Should().Contain(message =>
            message.Contains("warm/AAPL/Trade", StringComparison.Ordinal) &&
            message.Contains("strategy-run:run-aapl", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PreservationHold_CoversTheArchivedCopyOfAPartition()
    {
        var archived = await ArchiveToWarmAsync("NVDA", "{\"symbol\":\"NVDA\",\"price\":495.2200}\n");
        var holds = new FileMarketDataPreservationHoldStore(_root);
        await holds.PlaceAsync(new MarketDataPreservationHoldRequest("Pricing dispute", ["NVDA"], new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 31)), "ops-lead");
        var assessor = new MarketDataDispositionAssessor(_options, holds, [new FixedDependencySource([])]);

        var item = assessor.Assess(new FileInfo(archived), await assessor.CaptureBasisAsync());

        item.Decision.Should().Be(MarketDataDispositionDecision.BlockedByPreservationHold);
        item.Scope.Symbol.Should().Be("NVDA");
    }

    [Fact]
    public async Task RootSweepAndExplicitMigration_LeaveReceiptHistoryInPlace()
    {
        var receipts = MarketDataLifecyclePaths.TierTransitionReceiptsPath(_root);
        Directory.CreateDirectory(Path.GetDirectoryName(receipts)!);
        await File.WriteAllTextAsync(receipts, "retained evidence");
        var options = new MigrationOptions(DeleteSource: true, VerifyChecksum: true);
        var migration = Migration();

        (await migration.MigrateAsync(receipts, StorageTier.Warm, options)).Success.Should().BeFalse();
        (await migration.MigrateAsync(_root, StorageTier.Warm, options)).FilesProcessed.Should().Be(0);
        (await File.ReadAllTextAsync(receipts)).Should().Be("retained evidence");
        Directory.Exists(Path.Combine(_warm, MarketDataLifecyclePaths.DirectoryName)).Should().BeFalse();
    }

    [Fact]
    public async Task VerifiedMove_RetainsAReceipt_AndTheArchiveReproducesTheOriginalValues()
    {
        // Fixture C: archive, verify, retrieve, compare representative financial values.
        var source = WriteHotPartition("AAPL", AaplPayload);
        var originalSha = Sha256Digest.Compute(Encoding.UTF8.GetBytes(AaplPayload));
        var originalPrices = Prices(AaplPayload);

        var result = await Migration().MigrateAsync(source, StorageTier.Warm, new MigrationOptions(DeleteSource: true, VerifyChecksum: true));

        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        File.Exists(source).Should().BeFalse();
        var target = Path.Combine(_warm, "AAPL", "Trade", "2024-01-02.jsonl.gz");
        File.Exists(target).Should().BeTrue();

        var receipt = (await new MarketDataTierTransitionLog(_root).ReadAllAsync()).Should().ContainSingle().Subject;
        receipt.Outcome.Should().Be(MarketDataTierTransitionOutcome.Moved);
        receipt.LogicalPath.Should().Be("AAPL/Trade/2024-01-02.jsonl");
        receipt.SourceTier.Should().Be("Hot");
        receipt.SourceRelativePath.Should().Be("hot/AAPL/Trade/2024-01-02.jsonl");
        receipt.TargetTier.Should().Be("Warm");
        receipt.TargetRelativePath.Should().Be("warm/AAPL/Trade/2024-01-02.jsonl.gz");
        receipt.LogicalPayloadSha256.Should().Be(originalSha);
        receipt.Scope.Symbol.Should().Be("AAPL");

        // Independent retrieval: decompress outside the production reader and compare values.
        var restored = await ReadGzipAsync(target);
        Sha256Digest.Compute(Encoding.UTF8.GetBytes(restored)).Should().Be(originalSha);
        Prices(restored).Should().Equal(originalPrices);
        Prices(restored).Sum().Should().Be(371.2900m, "decimal precision survives archival");

        var report = await new MarketDataArchiveIntegrityChecker(_root).CheckAsync();
        report.VerifiedCount.Should().Be(1);
        report.Items.Should().ContainSingle(item => item.LogicalPath == receipt.LogicalPath && item.Status == MarketDataArchiveIntegrityStatus.Verified);
        report.FailedTransitions.Should().BeEmpty();
    }

    [Fact]
    public async Task InterruptedMove_KeepsTheSource_AndIsNotPresentedAsAnArchive()
    {
        // Fixture D: the target cannot be published (a directory occupies its name), so the move
        // fails after the copy was staged.
        var source = WriteHotPartition("IBM", "{\"symbol\":\"IBM\",\"price\":161.0500}\n");
        var blockedTarget = Path.Combine(_warm, "IBM", "Trade", "2024-01-02.jsonl.gz");
        Directory.CreateDirectory(blockedTarget);

        var result = await Migration().MigrateAsync(source, StorageTier.Warm, new MigrationOptions(DeleteSource: true, VerifyChecksum: true));

        result.Success.Should().BeFalse();
        File.Exists(source).Should().BeTrue("a failed transfer must never remove the source");
        File.Exists(blockedTarget).Should().BeFalse();

        var receipt = (await new MarketDataTierTransitionLog(_root).ReadAllAsync()).Should().ContainSingle().Subject;
        receipt.Outcome.Should().Be(MarketDataTierTransitionOutcome.Failed);
        receipt.SourceRetained.Should().BeTrue();
        receipt.TargetRelativePath.Should().BeNull();
        receipt.LogicalPayloadSha256.Should().BeNull();

        var report = await new MarketDataArchiveIntegrityChecker(_root).CheckAsync();
        report.ArchivedPartitionCount.Should().Be(0);
        report.Items.Should().BeEmpty();
        report.FailedTransitions.Should().ContainSingle(failed => failed.LogicalPath == "IBM/Trade/2024-01-02.jsonl" && failed.SourceRetained);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Move_WhenReceiptDirectorySyncFails_RetainsSource(bool lifecycle)
    {
        var source = WriteHotPartition("IBM", "{}\n");
        var directory = lifecycle ? Path.Combine(_root, MarketDataLifecyclePaths.DirectoryName) : _root;
        var previous = AtomicFileWriter.DirectorySyncFaultInjector.Value;
        try
        {
            AtomicFileWriter.DirectorySyncFaultInjector.Value = path => path == directory ? ("fsync", 5) : null;
            var result = await Migration().MigrateAsync(source, StorageTier.Warm, new MigrationOptions(DeleteSource: true, VerifyChecksum: true));
            result.Success.Should().BeFalse();
            File.Exists(source).Should().BeTrue();
        }
        finally
        {
            AtomicFileWriter.DirectorySyncFaultInjector.Value = previous;
        }
    }

    [Fact]
    public async Task MoveWhoseReceiptCannotBeRetained_KeepsTheSource()
    {
        var source = WriteHotPartition("TSLA", "{\"symbol\":\"TSLA\",\"price\":248.4800}\n");
        await File.WriteAllTextAsync(Path.Combine(_root, MarketDataLifecyclePaths.DirectoryName), "not a directory");

        var result = await Migration().MigrateAsync(source, StorageTier.Warm, new MigrationOptions(DeleteSource: true, VerifyChecksum: true));

        result.Success.Should().BeFalse();
        File.Exists(source).Should().BeTrue("evidence comes first: no receipt, no deletion");
    }

    [Fact]
    public async Task MoveWhoseReceiptDirectoryCannotBeConfirmedDurable_KeepsTheSource()
    {
        var source = WriteHotPartition("XLE", "{\"symbol\":\"XLE\",\"price\":86.4300}\n");
        var lifecycleDirectory = Path.GetFullPath(Path.Combine(_root, MarketDataLifecyclePaths.DirectoryName));
        Meridian.Storage.Archival.AtomicFileWriter.DirectorySyncFaultInjector.Value = directory =>
            string.Equals(Path.GetFullPath(directory), lifecycleDirectory, StringComparison.Ordinal) ? ("fsync", 5) : null;
        try
        {
            var result = await Migration().MigrateAsync(source, StorageTier.Warm, new MigrationOptions(DeleteSource: true, VerifyChecksum: true));

            result.Success.Should().BeFalse();
            File.Exists(source).Should().BeTrue("the receipt's directory entry was not confirmed durable");
        }
        finally
        {
            Meridian.Storage.Archival.AtomicFileWriter.DirectorySyncFaultInjector.Value = null;
        }
    }

    [Fact]
    public async Task IntegrityCheck_ReportsAnAlteredOrMissingArchive()
    {
        var altered = await ArchiveToWarmAsync("AMD", "{\"symbol\":\"AMD\",\"price\":138.5800}\n");
        var missing = await ArchiveToWarmAsync("INTC", "{\"symbol\":\"INTC\",\"price\":50.2500}\n");

        await using (var stream = File.Create(altered))
        await using (var gzip = new GZipStream(stream, CompressionLevel.Fastest))
            await gzip.WriteAsync(Encoding.UTF8.GetBytes("{\"symbol\":\"AMD\",\"price\":999.9900}\n"));
        File.Delete(missing);

        var report = await new MarketDataArchiveIntegrityChecker(_root).CheckAsync();

        report.AlteredCount.Should().Be(1);
        report.MissingCount.Should().Be(1);
        report.VerifiedCount.Should().Be(0);
        report.Items.Should().ContainSingle(item => item.LogicalPath == "AMD/Trade/2024-01-02.jsonl" && item.Status == MarketDataArchiveIntegrityStatus.Altered);
        report.Items.Should().ContainSingle(item => item.LogicalPath == "INTC/Trade/2024-01-02.jsonl"
            && item.Status == MarketDataArchiveIntegrityStatus.Missing
            && !item.SourceStillPresent
            && item.Explanation.Contains("independent backup", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnverifiedCopy_KeepsTheSource_AndCannotBeVerifiedLater()
    {
        var source = WriteHotPartition("QQQ", "{\"symbol\":\"QQQ\",\"price\":409.5200}\n");

        var result = await Migration().MigrateAsync(source, StorageTier.Warm, new MigrationOptions(DeleteSource: false, VerifyChecksum: false));

        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        File.Exists(source).Should().BeTrue();
        var receipt = (await new MarketDataTierTransitionLog(_root).ReadAllAsync()).Should().ContainSingle().Subject;
        receipt.Outcome.Should().Be(MarketDataTierTransitionOutcome.CopiedUnverified);
        receipt.LogicalPayloadSha256.Should().BeNull();

        var report = await new MarketDataArchiveIntegrityChecker(_root).CheckAsync();
        report.Items.Should().ContainSingle(item => item.Status == MarketDataArchiveIntegrityStatus.Unverifiable && item.SourceStillPresent);
    }

    [Fact]
    public async Task ReceiptLog_WithAnUnsupportedSchema_IsRefusedNotReinterpreted()
    {
        // Fixture I: a receipt from a future schema is not read under today's meaning.
        await ArchiveToWarmAsync("SPY", "{\"symbol\":\"SPY\",\"price\":472.6500}\n");
        var log = new MarketDataTierTransitionLog(_root);
        var json = await File.ReadAllTextAsync(log.LogPath);
        await File.WriteAllTextAsync(log.LogPath, json.Replace("\"schemaVersion\":1", "\"schemaVersion\":2", StringComparison.Ordinal));

        var read = () => new MarketDataArchiveIntegrityChecker(_root).CheckAsync();

        (await read.Should().ThrowAsync<InvalidDataException>()).WithMessage("*schema version 2*");
    }

    [Fact]
    public void StorageLocation_IgnoresATierFolderConfiguredAboveTheStorageRoot()
    {
        var parentTier = new StorageOptions
        {
            RootPath = _root,
            Tiering = new TieringOptions { Tiers = [new TierConfig { Name = "Hot", Path = Path.GetDirectoryName(_root)! }] }
        };

        var location = MarketDataStorageLocation.Resolve(parentTier, Path.Combine(_root, "AAPL", "Trade", "2024-01-02.jsonl"));

        location.TierName.Should().BeNull();
        location.LogicalPath.Should().Be("AAPL/Trade/2024-01-02.jsonl");
        MarketDataPartitionScope.FromPath(parentTier, new JsonlStoragePolicy(parentTier), Path.Combine(_root, "AAPL", "Trade", "2024-01-02.jsonl"))
            .Symbol.Should().Be("AAPL");
    }

    [Fact]
    public async Task ParallelMigration_RetainsOneReceiptPerFile()
    {
        var sources = Enumerable.Range(0, 24).Select(i => WriteHotPartition($"SYM{i:00}", $"{{\"symbol\":\"SYM{i:00}\",\"price\":{i}.5000}}\n")).ToArray();

        var result = await Migration().MigrateAsync(_hot, StorageTier.Warm, new MigrationOptions(DeleteSource: true, VerifyChecksum: true, ParallelFiles: 6));

        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        sources.Should().OnlyContain(path => !File.Exists(path));
        var receipts = await new MarketDataTierTransitionLog(_root).ReadAllAsync();
        receipts.Should().HaveCount(24).And.OnlyContain(receipt => receipt.Outcome == MarketDataTierTransitionOutcome.Moved);
        receipts.Select(static receipt => receipt.LogicalPath).Should().OnlyHaveUniqueItems();
        (await new MarketDataArchiveIntegrityChecker(_root).CheckAsync()).VerifiedCount.Should().Be(24);
    }

    [Fact]
    public async Task ReceiptLog_SkipsATornFinalLineThatWasNeverAcknowledged()
    {
        await ArchiveToWarmAsync("DIA", "{\"symbol\":\"DIA\",\"price\":376.8100}\n");
        var log = new MarketDataTierTransitionLog(_root);
        await File.AppendAllTextAsync(log.LogPath, "{\"schemaVersion\":1,\"receiptId\":\"torn");

        (await log.ReadAllAsync()).Should().ContainSingle(receipt => receipt.LogicalPath == "DIA/Trade/2024-01-02.jsonl");

        await ArchiveToWarmAsync("XLF", "{\"symbol\":\"XLF\",\"price\":38.1200}\n");
        (await log.ReadAllAsync()).Select(static receipt => receipt.LogicalPath)
            .Should().Equal("DIA/Trade/2024-01-02.jsonl", "XLF/Trade/2024-01-02.jsonl");
    }

    [Fact]
    public async Task RootWideMove_LeavesTheTransitionLogAndOtherSystemFilesInPlace()
    {
        // A migration over the whole storage root must not move (and delete) its own receipt log.
        await ArchiveToWarmAsync("SPY", "{\"symbol\":\"SPY\",\"price\":472.6500}\n");
        var log = new MarketDataTierTransitionLog(_root);
        var wal = Path.Combine(_root, "_wal", "segment-0001.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(wal)!);
        await File.WriteAllTextAsync(wal, "{\"seq\":1}\n");
        var source = WriteHotPartition("QQQ", "{\"symbol\":\"QQQ\",\"price\":409.5200}\n");

        await Migration().MigrateAsync(_root, StorageTier.Warm, new MigrationOptions(DeleteSource: true, VerifyChecksum: true));

        File.Exists(source).Should().BeFalse("market data under the root still moves");
        File.Exists(log.LogPath).Should().BeTrue();
        File.Exists(wal).Should().BeTrue();
        Directory.Exists(Path.Combine(_warm, MarketDataLifecyclePaths.DirectoryName)).Should().BeFalse();
        Directory.Exists(Path.Combine(_warm, "_wal")).Should().BeFalse();
        var receipts = await log.ReadAllAsync();
        receipts.Should().Contain(receipt => receipt.LogicalPath == "SPY/Trade/2024-01-02.jsonl" && receipt.Outcome == MarketDataTierTransitionOutcome.Moved);
        receipts.Should().Contain(receipt => receipt.LogicalPath == "QQQ/Trade/2024-01-02.jsonl" && receipt.Outcome == MarketDataTierTransitionOutcome.Moved);
        (await new MarketDataArchiveIntegrityChecker(_root).CheckAsync()).Items
            .Should().Contain(item => item.LogicalPath == "SPY/Trade/2024-01-02.jsonl" && item.Status == MarketDataArchiveIntegrityStatus.Verified);
    }

    [Fact]
    public async Task ExplicitMoveOfTheTransitionLog_IsRefused()
    {
        await ArchiveToWarmAsync("IWM", "{\"symbol\":\"IWM\",\"price\":198.1100}\n");
        var log = new MarketDataTierTransitionLog(_root);
        var before = await File.ReadAllTextAsync(log.LogPath);

        var result = await Migration().MigrateAsync(log.LogPath, StorageTier.Warm, new MigrationOptions(DeleteSource: true, VerifyChecksum: true));

        result.Success.Should().BeFalse();
        result.Errors.Should().ContainSingle(error => error.Contains("system directories", StringComparison.Ordinal));
        File.Exists(log.LogPath).Should().BeTrue();
        (await File.ReadAllTextAsync(log.LogPath)).Should().StartWith(before, "existing receipts are kept");
        Directory.Exists(Path.Combine(_warm, MarketDataLifecyclePaths.DirectoryName)).Should().BeFalse();
    }

    [Fact]
    public async Task EndToEnd_ArchiveDiscoverProtectVerifyAndRetrieve()
    {
        // 1-2. A synthetic dataset with a logical identity.
        var source = WriteHotPartition("AAPL", AaplPayload);
        var logical = MarketDataStorageLocation.Resolve(_options, source).LogicalPath;

        // 3. A retained research dependency on it.
        var dependency = new MarketDataDependency("strategy-run:e2e", "RetainedBacktest", "E2E backtest", ["AAPL"], OldDay, OldDay);

        // 4-5. Archive it (verified move) and find it by logical identity in the receipts.
        (await Migration().MigrateAsync(source, StorageTier.Warm, new MigrationOptions(DeleteSource: true, VerifyChecksum: true)))
            .Success.Should().BeTrue();
        var receipt = (await new MarketDataTierTransitionLog(_root).ReadAllAsync()).Single(r => r.LogicalPath == logical);
        var archived = Path.Combine(_root, receipt.TargetRelativePath!);
        File.SetLastWriteTimeUtc(archived, DateTime.UtcNow.AddDays(-400));

        // 6-7. A disposition preview of the archived copy names the dependent.
        var assessor = new MarketDataDispositionAssessor(_options, new FileMarketDataPreservationHoldStore(_root), [new FixedDependencySource([dependency])]);
        var preview = await assessor.PreviewAsync(new MarketDataRetentionPolicyBasis(30, MarketDataRetentionPolicyAuthority.OperatorWhatIf, "what-if"));
        preview.Items.Should().ContainSingle(item => item.RelativePath == "warm/AAPL/Trade/2024-01-02.jsonl.gz"
            && item.Decision == MarketDataDispositionDecision.BlockedByRetainedDependency
            && item.BlockingReferences.Contains("strategy-run:e2e"));

        // 8-11. Verify integrity and retrieve equivalent values.
        (await new MarketDataArchiveIntegrityChecker(_root).CheckAsync()).Items
            .Should().ContainSingle(item => item.LogicalPath == logical && item.Status == MarketDataArchiveIntegrityStatus.Verified);
        Prices(await ReadGzipAsync(archived)).Should().Equal(Prices(AaplPayload));

        // 12. Prohibited disposal stays blocked through the guarded sweep.
        await CreateSweep([new FixedDependencySource([dependency])]).ExecuteMaintenanceAsync(MaintenanceTaskType.RetentionEnforcement);
        File.Exists(archived).Should().BeTrue();
    }

    private TierMigrationService Migration() => new(_options);

    private string WriteHotPartition(string symbol, string content)
    {
        var path = Path.Combine(_hot, symbol, "Trade", $"{OldDay:yyyy-MM-dd}.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-400));
        return path;
    }

    private async Task<string> ArchiveToWarmAsync(string symbol, string content)
    {
        var source = WriteHotPartition(symbol, content);
        var result = await Migration().MigrateAsync(source, StorageTier.Warm, new MigrationOptions(DeleteSource: true, VerifyChecksum: true));
        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        var target = Path.Combine(_warm, symbol, "Trade", $"{OldDay:yyyy-MM-dd}.jsonl.gz");
        File.SetLastWriteTimeUtc(target, DateTime.UtcNow.AddDays(-400));
        return target;
    }

    private ScheduledArchiveMaintenanceService CreateSweep(IReadOnlyList<IMarketDataDependencySource> sources)
    {
        var service = new ScheduledArchiveMaintenanceService(
            NullLogger<ScheduledArchiveMaintenanceService>.Instance,
            new ArchiveMaintenanceScheduleManager(NullLogger<ArchiveMaintenanceScheduleManager>.Instance, Path.Combine(_root, $"_manager-{Guid.NewGuid():N}")),
            Substitute.For<IFileMaintenanceService>(),
            Substitute.For<ITierMigrationService>(),
            _options,
            new MarketDataDispositionAssessor(_options, new FileMarketDataPreservationHoldStore(_root), sources));
        _services.Add(service);
        return service;
    }

    private static async Task<string> ReadGzipAsync(string path)
    {
        await using var stream = File.OpenRead(path);
        await using var gzip = new GZipStream(stream, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }

    private static decimal[] Prices(string jsonl) => jsonl
        .Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(line => JsonDocument.Parse(line).RootElement.GetProperty("price").GetDecimal())
        .ToArray();

    private sealed class FixedDependencySource(IReadOnlyList<MarketDataDependency> dependencies) : IMarketDataDependencySource
    {
        public string Name => "fixed";

        public Task<MarketDataDependencyScan> ScanAsync(CancellationToken ct = default) =>
            Task.FromResult(new MarketDataDependencyScan(Name, MarketDataDependencyCoverageStatus.Complete, dependencies.ToArray()));
    }
}
