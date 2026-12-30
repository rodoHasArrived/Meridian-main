using FluentAssertions;
using Meridian.Contracts.Catalog;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;
using Meridian.Storage;
using Meridian.Storage.Interfaces;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Policies;
using Meridian.Storage.Services;
using Meridian.Storage.Sinks;
using Xunit;

namespace Meridian.Tests.Storage;

public sealed partial class ParquetStorageSinkTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recovery_PreservesUnknownHistoryAndAdvancesCompatibleRows(bool daily)
    {
        _sink = CreateSink();
        var trade = CreateTradeEvent("SPY");
        await _sink.AppendAsync(trade);
        await _sink.FlushAsync();
        if (daily)
            await CloseHourAsync();
        var extension = daily ? ".parquet" : ParquetStorageSink.PartFileExtension;
        var original = Directory.GetFiles(TestDataRoot, "*" + extension, SearchOption.AllDirectories).Single();
        await WriteUnversionedFileAsync(original, "LegacyPrice");
        var retained = File.ReadAllBytes(original);
        for (var i = 0; i < 2; i++)
        {
            await _sink.AppendAsync(trade);
            await _sink.FlushAsync();
            await CloseHourAsync();
        }

        var result = Directory.GetFiles(TestDataRoot, "*.parquet", SearchOption.AllDirectories)
            .Single(path => path != original);
        (await CountRowsAsync(result)).Should().Be(2);
        (await ReadCustomMetadataAsync(result))["meridian.schema-id"].Should().Be("trade/typed");
        File.ReadAllBytes(original).Should().Equal(retained);
        _sink.RecoveryStatus.UnresolvedParts.Should().Be(daily ? 0 : 1);
        Directory.GetFiles(TestDataRoot, "*.corrupt-*", SearchOption.AllDirectories).Should().BeEmpty();
        if (daily)
        {
            result.Should().Contain(".schema-");
            ParquetStorageSink.LogicalDay(result).Should().Be(original);
            var catalog = new StorageCatalogService(TestDataRoot, new StorageOptions { RootPath = TestDataRoot });
            await catalog.InitializeAsync();
            (await catalog.RebuildCatalogAsync()).Success.Should().BeTrue();
            var date = trade.Timestamp.UtcDateTime.Date;
            catalog.SearchFiles(new CatalogSearchCriteria
            {
                Symbols = ["SPY"],
                EventTypes = ["Trade"],
                StartDate = date,
                EndDate = date
            }).Select(entry => entry.FileName).Should().Contain(Path.GetFileName(result));
        }
    }

    [Fact]
    public async Task Recovery_RestartAfterRedirectBeforeDelete_UsesExactWalMembership()
    {
        var original = await WriteDayFileAsync();
        await WriteUnversionedFileAsync(original, "LegacyPrice");
        await using var wal = new Meridian.Storage.Archival.WriteAheadLog(Path.Combine(TestDataRoot, "wal"));
        await wal.InitializeAsync();
        await _sink!.InitializeWindowAsync(wal, default);
        var trade = CreateTradeEvent("SPY");
        foreach (long sequence in new long[] { 101, 103, 107 })
        {
            var row = trade with { };
            _sink.TrackSequence(row, sequence);
            await _sink.AppendAsync(row);
        }
        await _sink.FlushAsync();
        var part = Directory.GetFiles(TestDataRoot, "*.parquet-part", SearchOption.AllDirectories).Single();
        var bytes = File.ReadAllBytes(part);
        await CloseHourAsync();
        File.Exists(part).Should().BeFalse();
        await _sink.DisposeAsync();

        // First recover using only the published generation, then adopt the crash remnant.
        _sink = CreateSink();
        await _sink.InitializeWindowAsync(wal, default);
        var recovery = (IRecoveredEventSink)_sink;
        foreach (long sequence in new long[] { 101, 102, 103, 104, 105, 106, 107 })
        {
            var row = trade with { };
            _sink.TrackSequence(row, sequence);
            (await recovery.HoldsSinceCheckpointAsync(row, static _ => null, default))
                .Should().Be(sequence is 101 or 103 or 107);
        }
        recovery.EndRecovery();
        File.WriteAllBytes(part, bytes);
        File.SetLastWriteTimeUtc(part, DateTime.UtcNow.AddHours(-3));
        await _sink.FlushAsync();
        File.Exists(part).Should().BeFalse();
        var file = Directory.GetFiles(TestDataRoot, "*.schema-*.parquet", SearchOption.AllDirectories).Single();
        (await CountRowsAsync(file)).Should().Be(3);
    }

    [Fact]
    public async Task Recovery_WalRangeDisagreementCannotSuppressReplay()
    {
        await using var wal = new Meridian.Storage.Archival.WriteAheadLog(Path.Combine(TestDataRoot, "wal"));
        await wal.InitializeAsync();
        _sink = CreateSink();
        await _sink.InitializeWindowAsync(wal, default);
        var trade = CreateTradeEvent("SPY");
        _sink.TrackSequence(trade, 101);
        await _sink.AppendAsync(trade);
        await _sink.FlushAsync();
        var part = Directory.GetFiles(TestDataRoot, "*.parquet-part", SearchOption.AllDirectories).Single();
        var altered = part.Replace(".101-101.parquet-part", ".101-107.parquet-part", StringComparison.Ordinal);
        File.Move(part, altered);
        try
        {
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                ((IRecoveredEventSink)_sink).HoldsSinceCheckpointAsync(trade, static _ => null, default).AsTask());
            File.Exists(altered).Should().BeTrue();
        }
        finally
        {
            File.Move(altered, part);
        }
    }

    [Fact]
    public async Task Recovery_ConcurrentCompactorsPreserveBothBatches()
    {
        _sink = CreateSink();
        await using var second = CreateSink();
        var trade = CreateTradeEvent("SPY");
        await _sink.AppendAsync(trade);
        await second.AppendAsync(trade);
        await Task.WhenAll(_sink.FlushAsync(), second.FlushAsync());
        _clock.Advance(TimeSpan.FromHours(1));
        await Task.WhenAll(_sink.FlushAsync(), second.FlushAsync());
        var day = Directory.GetFiles(TestDataRoot, "*.parquet", SearchOption.AllDirectories).Single();
        (await CountRowsAsync(day)).Should().Be(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Performance")]
    public async Task Recovery_ThroughputProbe_ReconcilesPublishedRows(bool redirect)
    {
        var day = await WriteDayFileAsync();
        if (redirect)
            await WriteUnversionedFileAsync(day, "LegacyPrice");
        var trade = CreateTradeEvent("SPY");
        var count = int.TryParse(Environment.GetEnvironmentVariable("MERIDIAN_PARQUET_PROBE_ROWS"), out var size)
            && size is 100000 or 1000000 ? size : 10000;
        var allocated = GC.GetTotalAllocatedBytes();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < count; i++)
            await _sink!.AppendAsync(trade);
        await _sink!.FlushAsync();
        await CloseHourAsync();
        timer.Stop();
        var bytes = GC.GetTotalAllocatedBytes() - allocated;
        var result = redirect ? Directory.GetFiles(TestDataRoot, "*.schema-*.parquet", SearchOption.AllDirectories).Single() : day;
        (await CountRowsAsync(result)).Should().Be(count + (redirect ? 0L : 1L));
        Console.WriteLine($"redirect={redirect} rows={count} elapsed_ms={timer.Elapsed.TotalMilliseconds:F2} allocated_process={bytes}");
    }

    [Fact]
    public async Task Recovery_BarPriceBasisSurvivesRedirectionAndSecondConflictBlocks()
    {
        _sink = CreateSink();
        var bar = new HistoricalBar("SPY", new DateOnly(2026, 1, 5), 100, 101, 99, 100, 1000,
            "fixture", PriceBasis: HistoricalPriceBasis.SplitAdjusted);
        var item = MarketEvent.HistoricalBar(bar.ToTimestampUtc(), bar.Symbol, bar, bar.Source);
        await _sink.AppendAsync(item);
        await _sink.FlushAsync();
        var primary = Directory.GetFiles(TestDataRoot, "*.parquet", SearchOption.AllDirectories).Single();
        await WriteUnversionedFileAsync(primary, "LegacyPrice");
        var original = File.ReadAllBytes(primary);
        await _sink.AppendAsync(item);
        await _sink.FlushAsync();
        var sibling = Directory.GetFiles(TestDataRoot, "*.schema-*.parquet", SearchOption.AllDirectories).Single();
        (await ReadStringColumnAsync(sibling, "PriceBasis")).Should().Equal("SplitAdjusted");
        var compatible = File.ReadAllBytes(sibling);
        await WriteUnversionedFileAsync(sibling, "OtherPrice");
        var conflict = File.ReadAllBytes(sibling);
        await _sink.AppendAsync(item);
        await Assert.ThrowsAsync<InvalidDataException>(() => _sink.FlushAsync());
        File.ReadAllBytes(sibling).Should().Equal(conflict);
        File.ReadAllBytes(primary).Should().Equal(original);
        File.WriteAllBytes(sibling, compatible);
        await _sink.FlushAsync();
        await _sink.FlushAsync();
        (await CountRowsAsync(sibling)).Should().Be(2);
    }

    [Fact]
    public void Recovery_SealedRevisionPreservesFlatPartitionScope()
    {
        var options = new StorageOptions
        {
            RootPath = TestDataRoot,
            NamingConvention = FileNamingConvention.Flat,
            DatePartition = DatePartition.Daily
        };
        var policy = new JsonlStoragePolicy(options);
        var original = Path.Combine(TestDataRoot, "SPY_trade_20260105.parquet");
        var rotated = Path.ChangeExtension(original, $"schema-{new string('a', 64)}.revision-000001.parquet");
        var scope = MarketDataPartitionScope.FromPath(options, policy, rotated);
        scope.Should().Be(MarketDataPartitionScope.FromPath(options, policy, original));
        scope.PeriodStart.Should().Be(new DateOnly(2026, 1, 5));
        scope.Symbol.Should().Be("SPY");
    }
}
