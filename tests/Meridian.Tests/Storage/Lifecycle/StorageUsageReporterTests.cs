using FluentAssertions;
using Meridian.Storage;
using Meridian.Storage.Lifecycle;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Meridian.Tests.Storage.Lifecycle;

/// <summary>
/// Storage use by information class over a synthetic tiered root with known file sizes: financial
/// records are never counted as market data, a partition in two tiers is one logical partition with
/// its extra copy reported, and the measurement changes nothing.
/// </summary>
public sealed class StorageUsageReporterTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-tests", $"storage-usage-{Guid.NewGuid():N}");
    private readonly string _outsideTier;
    private readonly StorageOptions _options;

    public StorageUsageReporterTests()
    {
        _outsideTier = Path.Combine(Path.GetTempPath(), "meridian-tests", $"storage-usage-cold-{Guid.NewGuid():N}");
        _options = new StorageOptions
        {
            RootPath = _root,
            Tiering = new TieringOptions
            {
                Tiers =
                [
                    new TierConfig { Name = "Hot", Path = Path.Combine(_root, "hot") },
                    new TierConfig { Name = "Warm", Path = Path.Combine(_root, "warm") },
                    new TierConfig { Name = "Cold", Path = _outsideTier }
                ]
            }
        };
    }

    public void Dispose()
    {
        foreach (var directory in new[] { _root, _outsideTier })
        {
            try
            {
                if (Directory.Exists(directory))
                    Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup.
            }
        }
    }

    [Fact]
    public async Task Measure_SeparatesInformationClasses_AndCountsAMultiTierPartitionOnce()
    {
        Write(Path.Combine(_root, "hot", "AAPL", "Trade", "2024-01-02.jsonl"), 100, ageDays: 2);
        Write(Path.Combine(_root, "warm", "AAPL", "Trade", "2024-01-02.jsonl.gz"), 40, ageDays: 400);
        Write(Path.Combine(_root, "hot", "AAPL", "Quote", "2024-01-02.jsonl"), 60, ageDays: 30);
        Write(Path.Combine(_outsideTier, "MSFT", "Trade", "2023-06-01.jsonl.gz"), 25, ageDays: 500);
        Write(Path.Combine(_root, "ledger", "journal.jsonl"), 70, ageDays: 1);
        Write(Path.Combine(_root, "execution", "fills.jsonl"), 30, ageDays: 1);
        Write(Path.Combine(_root, "_lifecycle", "market-data-tier-transitions.jsonl"), 12, ageDays: 1);
        Write(Path.Combine(_root, "_lifecycle", "research-working-sets", "ws-1.json"), 8, ageDays: 1);
        Write(Path.Combine(_root, "_wal", "segment-1.wal"), 50, ageDays: 0);
        Write(Path.Combine(_root, "_catalog", "catalog.json"), 5, ageDays: 0);
        Write(Path.Combine(_root, "hot", "AAPL", "Trade", "2024-01-02.jsonl.sha256"), 3, ageDays: 2);
        var before = Snapshot();

        var report = await new StorageUsageReporter(_options, new FakeTimeProvider(Now)).MeasureAsync();

        report.TotalFiles.Should().Be(11);
        report.TotalBytes.Should().Be(403);
        report.Truncated.Should().BeFalse();
        Class(report, StoredInformationClass.MarketData).Bytes.Should().Be(225);
        Class(report, StoredInformationClass.FinancialAndOperationalRecords).Bytes.Should().Be(100, "ledger and execution records are not market data");
        Class(report, StoredInformationClass.FinancialAndOperationalRecords).Contributors.Select(static c => c.Name).Should().Equal("ledger", "execution");
        Class(report, StoredInformationClass.LifecycleEvidence).Contributors.Should().Contain(c => c.Name == "research-working-sets" && c.Bytes == 8);
        Class(report, StoredInformationClass.WriteAheadLog).Bytes.Should().Be(50);
        Class(report, StoredInformationClass.SystemState).Bytes.Should().Be(5);
        Class(report, StoredInformationClass.Unclassified).Contributors.Should().ContainSingle(c => c.Name == ".sha256" && c.Bytes == 3);

        var market = report.MarketData;
        market.LogicalPartitions.Should().Be(3, "the hot and warm AAPL trade files are one partition");
        market.MultiTierPartitions.Should().Be(1);
        market.AdditionalCopyBytes.Should().Be(40);
        market.MultiTierExamples.Should().Equal("AAPL/Trade/2024-01-02.jsonl");
        market.ByTier.Should().BeEquivalentTo(new[]
        {
            new StorageUsageBucket("Hot", 160, 2),
            new StorageUsageBucket("Warm", 40, 1),
            new StorageUsageBucket("Cold", 25, 1)
        });
        market.ByEventType.Should().Contain(new StorageUsageBucket("Trade", 165, 3));
        market.ByAge.Select(static b => b.Bytes).Should().Equal(100, 60, 0, 65);

        Snapshot().Should().Equal(before, "measurement is read-only");
    }

    [Fact]
    public async Task Measure_ReportsArchivedAndUndeliveredWalSegmentsSeparately()
    {
        Write(Path.Combine(_root, "_wal", "collector", "segment-3.wal"), 50, ageDays: 0);
        Write(Path.Combine(_root, "_wal", "collector", "archive", "segment-1.wal.gz"), 20, ageDays: 1);
        Write(Path.Combine(_root, "_wal", "collector", "undelivered", "parquet", "segment-1.wal"), 7, ageDays: 0);

        var report = await new StorageUsageReporter(_options, new FakeTimeProvider(Now)).MeasureAsync();

        Class(report, StoredInformationClass.WriteAheadLog).Contributors.Should().Equal(
            new StorageUsageBucket("_wal", 50, 1),
            new StorageUsageBucket("_wal archive", 20, 1),
            new StorageUsageBucket("_wal undelivered to a sink", 7, 1));
    }

    [Fact]
    public async Task Measure_StopsAtTheFileLimit_AndSaysTotalsAreLowerBounds()
    {
        for (var i = 0; i < 5; i++)
            Write(Path.Combine(_root, "hot", "SPY", "Trade", $"2024-01-0{i + 1}.jsonl"), 10, ageDays: 1);

        var report = await new StorageUsageReporter(_options, new FakeTimeProvider(Now), maxFiles: 3).MeasureAsync();

        report.Truncated.Should().BeTrue();
        report.TotalFiles.Should().Be(3);
        report.Limitations.Should().Contain(line => line.Contains("lower bounds", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Measure_OfAMissingRoot_IsEmpty()
    {
        var report = await new StorageUsageReporter(_options, new FakeTimeProvider(Now)).MeasureAsync();

        report.TotalFiles.Should().Be(0);
        report.MarketData.LogicalPartitions.Should().Be(0);
    }

    private static StorageUsageClass Class(StorageUsageReport report, StoredInformationClass informationClass) =>
        report.Classes.Single(c => c.InformationClass == informationClass);

    private static void Write(string path, int bytes, int ageDays)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
        File.SetLastWriteTimeUtc(path, Now.UtcDateTime.AddDays(-ageDays).AddHours(-1));
    }

    private string[] Snapshot() => new[] { _root, _outsideTier }
        .Where(Directory.Exists)
        .SelectMany(directory => Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        .Select(static file => $"{file}|{new FileInfo(file).Length}|{File.GetLastWriteTimeUtc(file).Ticks}")
        .Order(StringComparer.Ordinal)
        .ToArray();
}
