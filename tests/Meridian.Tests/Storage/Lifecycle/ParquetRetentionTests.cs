using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Integrity;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Archival;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Maintenance;
using Meridian.Storage.Policies;
using Meridian.Storage.Services;
using Meridian.Storage.Sinks;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Parquet;
using Xunit;

namespace Meridian.Tests.Storage.Lifecycle;

/// <summary>
/// Guards data-pipeline-014: Parquet day files were invisible to market-data retention, so a
/// composite JSONL + Parquet store kept every Parquet file past its age limit and outside its byte
/// budget. The Parquet day files here are written by the real sink, so the name and directory the
/// assessor identifies are the ones production writes. All data is synthetic.
/// </summary>
public sealed class ParquetRetentionTests : IDisposable
{
    private static readonly DateOnly OldDay = new(2024, 1, 2);
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "meridian-tests", $"parquet-retention-{Guid.NewGuid():N}");
    private readonly string _storageRoot;
    private readonly List<ScheduledArchiveMaintenanceService> _services = new();

    public ParquetRetentionTests()
    {
        _storageRoot = Path.Combine(_tempRoot, "data");
        Directory.CreateDirectory(_storageRoot);
    }

    public void Dispose()
    {
        foreach (var service in _services)
            service.Dispose();
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup of the synthetic root.
        }
    }

    [Theory]
    [InlineData(FileNamingConvention.Flat, DatePartition.Daily, "SPY")]
    [InlineData(FileNamingConvention.Flat, DatePartition.Daily, "BRK/B")]
    [InlineData(FileNamingConvention.BySymbol, DatePartition.Daily, "SPY")]
    [InlineData(FileNamingConvention.BySymbol, DatePartition.Monthly, "SPY")]
    [InlineData(FileNamingConvention.BySymbol, DatePartition.Daily, "brk.b")]
    [InlineData(FileNamingConvention.ByDate, DatePartition.Daily, "SPY")]
    [InlineData(FileNamingConvention.ByDate, DatePartition.Monthly, "SPY")]
    [InlineData(FileNamingConvention.ByType, DatePartition.Daily, "SPY")]
    [InlineData(FileNamingConvention.BySource, DatePartition.Daily, "SPY")]
    [InlineData(FileNamingConvention.ByAssetClass, DatePartition.Daily, "SPY")]
    [InlineData(FileNamingConvention.Hierarchical, DatePartition.Daily, "SPY")]
    [InlineData(FileNamingConvention.Canonical, DatePartition.Daily, "SPY")]
    public async Task ParquetDayFile_WrittenBySink_IsIdentifiedAsItsOneDayPartition(
        FileNamingConvention convention, DatePartition partition, string symbol)
    {
        var options = new StorageOptions { RootPath = _storageRoot, NamingConvention = convention, DatePartition = partition };

        var file = await WriteParquetBarAsync(options, symbol, OldDay);

        var scope = MarketDataPartitionScope.FromPath(options, new JsonlStoragePolicy(options), file);
        scope.Should().Be(new MarketDataPartitionScope(symbol.ToUpperInvariant(), "HistoricalBar", OldDay, OldDay));
    }

    [Fact]
    public async Task ParquetStreamingDayFile_CompactedFromParts_IsIdentified()
    {
        var options = new StorageOptions { RootPath = _storageRoot };
        var timestamp = new DateTimeOffset(2024, 1, 2, 15, 30, 0, TimeSpan.Zero);
        await using (var sink = new ParquetStorageSink(options, new ParquetStorageOptions { CompressionMethod = CompressionMethod.None }))
        {
            await sink.AppendAsync(MarketEvent.Trade(timestamp, "SPY",
                new Trade(timestamp, "SPY", 101.25m, 10L, AggressorSide.Buy, SequenceNumber: 1L), seq: 1, source: "fixture"));
        }

        var file = Directory.GetFiles(_storageRoot, "*.parquet", SearchOption.AllDirectories).Should().ContainSingle().Which;
        MarketDataPartitionScope.FromPath(options, new JsonlStoragePolicy(options), file)
            .Should().Be(new MarketDataPartitionScope("SPY", "Trade", OldDay, OldDay));
    }

    [Theory]
    [InlineData("exports/SPY_trade_20240102.parquet", "an export outside the layout depth")]
    [InlineData("QQQ/Trade/SPY_trade_20240102.parquet", "the directory belongs to another symbol")]
    [InlineData("SPY/BboQuote/SPY_trade_20240102.parquet", "the directory belongs to another event type")]
    [InlineData("SPY/Trade/SPY_trade_v2_extra_20240102.parquet", "the name has too many fields")]
    [InlineData("SPY/Trade/SPY_trade_2024-01-02.parquet", "the date is not yyyyMMdd")]
    [InlineData("SPY/Trade/SPY_unknown_20240102.parquet", "the event type is not a market event")]
    [InlineData("SPY/Trade/report.parquet", "the name is not a day file")]
    public void ParquetFile_OutsideTheLayout_IsNotIdentified(string relativePath, string because)
    {
        var options = new StorageOptions { RootPath = _storageRoot };

        var scope = MarketDataPartitionScope.FromPath(options, new JsonlStoragePolicy(options),
            Path.Combine(_storageRoot, relativePath));

        scope.IsIdentified.Should().BeFalse(because);
    }

    [Fact]
    public void ParquetDayFile_OutsideTheJsonlMonth_IsNotIdentified()
    {
        var options = new StorageOptions { RootPath = _storageRoot, NamingConvention = FileNamingConvention.ByDate, DatePartition = DatePartition.Monthly };

        var scope = MarketDataPartitionScope.FromPath(options, new JsonlStoragePolicy(options),
            Path.Combine(_storageRoot, "2024-02", "SPY", "SPY_trade_20240102.parquet"));

        scope.IsIdentified.Should().BeFalse("a February directory cannot hold a January day file");
    }

    [Fact]
    public void SealedRevisionOfAParquetDayFile_KeepsThePartition()
    {
        var options = new StorageOptions { RootPath = _storageRoot };

        var scope = MarketDataPartitionScope.FromPath(options, new JsonlStoragePolicy(options),
            Path.Combine(_storageRoot, "SPY", "Trade", "SPY_trade_20240102.revision-000001.parquet"));

        scope.Should().Be(new MarketDataPartitionScope("SPY", "Trade", OldDay, OldDay));
    }

    [Fact]
    public async Task RetentionSweep_DeletesAnExpiredParquetDayFile_AndReceiptsIt()
    {
        var options = new StorageOptions { RootPath = _storageRoot, RetentionDays = 30 };
        var parquet = await WriteParquetBarAsync(options, "SPY", OldDay, daysOld: 400);
        var expectedSha = Sha256Digest.Compute(await File.ReadAllBytesAsync(parquet));

        var execution = await CreateSweep(options, [new FixedDependencySource([])])
            .ExecuteMaintenanceAsync(MaintenanceTaskType.RetentionEnforcement);

        File.Exists(parquet).Should().BeFalse();
        execution.Result!.FilesProcessed.Should().Be(1);
        var outcome = (await new MarketDataDispositionReceiptLog(_storageRoot).ReadAllAsync()).Last();
        outcome.Files.Should().ContainSingle(f => f.Outcome == "Deleted" && f.ContentSha256 == expectedSha
            && f.RelativePath.EndsWith("SPY_historicalbar_v2_20240102.parquet", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RetentionSweep_PreservesAParquetDayFileARetainedBacktestRead()
    {
        var options = new StorageOptions { RootPath = _storageRoot, RetentionDays = 30 };
        var spy = await WriteParquetBarAsync(options, "SPY", OldDay, daysOld: 400);
        var aapl = await WriteParquetBarAsync(options, "AAPL", OldDay, daysOld: 400);
        var backtest = new MarketDataDependency("strategy-run:run-spy", "RetainedBacktest", "Read SPY in January 2024",
            ["SPY"], new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 31));

        await CreateSweep(options, [new FixedDependencySource([backtest])])
            .ExecuteMaintenanceAsync(MaintenanceTaskType.RetentionEnforcement);

        File.Exists(spy).Should().BeTrue("the retained backtest read it");
        File.Exists(aapl).Should().BeFalse();
    }

    [Fact]
    public async Task RetentionSweep_PreservesAParquetDayFileWhileItsWriterHoldsTheLock()
    {
        var options = new StorageOptions { RootPath = _storageRoot, RetentionDays = 30 };
        var parquet = await WriteParquetBarAsync(options, "SPY", OldDay, daysOld: 400);

        // The Parquet sink holds this shared lock for the whole rewrite of a day file.
        await using (await JsonlWriterLock.AcquireSharedAsync(parquet, TimeSpan.FromSeconds(5), CancellationToken.None))
        {
            var execution = await CreateSweep(options, [new FixedDependencySource([])])
                .ExecuteMaintenanceAsync(MaintenanceTaskType.RetentionEnforcement);

            execution.Result!.FilesProcessed.Should().Be(0);
            File.Exists(parquet).Should().BeTrue("a day file being rewritten must not be deleted under its writer");
        }
    }

    [Fact]
    public async Task ByteBudget_CountsParquet_AndRemovesTheOldestEligibleParquetDayFile()
    {
        var options = new StorageOptions { RootPath = _storageRoot };
        var oldest = await WriteParquetBarAsync(options, "SPY", OldDay, daysOld: 401);
        var newer = await WriteParquetBarAsync(options, "QQQ", OldDay, daysOld: 400);
        var budgeted = new StorageOptions { RootPath = _storageRoot, MaxTotalBytes = new FileInfo(newer).Length };
        var assessor = new MarketDataDispositionAssessor(budgeted, new FixedHoldStore(), [new FixedDependencySource([])]);
        await using var jsonl = new JsonlStorageSink(budgeted, new JsonlStoragePolicy(budgeted), JsonlBatchOptions.NoBatching, null, assessor);

        await jsonl.RunRetentionCleanupAsync();

        File.Exists(oldest).Should().BeFalse("Parquet bytes count toward the market-data budget");
        File.Exists(newer).Should().BeTrue();
    }

    private async Task<string> WriteParquetBarAsync(StorageOptions options, string symbol, DateOnly day, int? daysOld = null)
    {
        var before = Directory.GetFiles(_storageRoot, "*.parquet", SearchOption.AllDirectories).ToHashSet(StringComparer.Ordinal);
        await using (var sink = new ParquetStorageSink(options, new ParquetStorageOptions { CompressionMethod = CompressionMethod.None }))
        {
            var bar = new HistoricalBar(symbol, day, 100, 101, 99, 100, 1_000, "fixture", PriceBasis: HistoricalPriceBasis.SplitAdjusted);
            await sink.AppendAsync(MarketEvent.HistoricalBar(bar.ToTimestampUtc(), bar.Symbol, bar, bar.Source));
            await sink.FlushAsync();
        }

        var file = Directory.GetFiles(_storageRoot, "*.parquet", SearchOption.AllDirectories)
            .Where(path => !before.Contains(path)).Should().ContainSingle().Which;
        if (daysOld is { } age)
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-age));
        return file;
    }

    private ScheduledArchiveMaintenanceService CreateSweep(StorageOptions options, IReadOnlyList<IMarketDataDependencySource> sources)
    {
        var service = new ScheduledArchiveMaintenanceService(
            NullLogger<ScheduledArchiveMaintenanceService>.Instance,
            new ArchiveMaintenanceScheduleManager(NullLogger<ArchiveMaintenanceScheduleManager>.Instance, Path.Combine(_tempRoot, $"manager-{Guid.NewGuid():N}")),
            Substitute.For<IFileMaintenanceService>(),
            Substitute.For<ITierMigrationService>(),
            options,
            new MarketDataDispositionAssessor(options, new FixedHoldStore(), sources));
        _services.Add(service);
        return service;
    }

    private sealed class FixedDependencySource(IReadOnlyList<MarketDataDependency> dependencies) : IMarketDataDependencySource
    {
        public string Name => "fixed";

        public Task<MarketDataDependencyScan> ScanAsync(CancellationToken ct = default) =>
            Task.FromResult(new MarketDataDependencyScan(Name, MarketDataDependencyCoverageStatus.Complete, dependencies.ToArray()));
    }

    private sealed class FixedHoldStore : IMarketDataPreservationHoldStore
    {
        public Task<MarketDataPreservationHoldSnapshot> ReadAsync(CancellationToken ct = default) =>
            Task.FromResult(new MarketDataPreservationHoldSnapshot(0, []));

        public Task<MarketDataPreservationHold> PlaceAsync(MarketDataPreservationHoldRequest request, string actor, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<MarketDataPreservationHold?> ReleaseAsync(string holdId, string reason, string actor, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
