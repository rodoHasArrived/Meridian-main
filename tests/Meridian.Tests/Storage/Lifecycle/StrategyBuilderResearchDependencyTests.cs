using FluentAssertions;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Storage;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Maintenance;
using Meridian.Storage.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Storage.Lifecycle;

/// <summary>
/// Retained Strategy Builder research re-runs against stored market data but writes no strategy-run
/// history, so before this source retention could delete the data a recorded result needs. The
/// failure modes under guard: retention disposing of data a retained research record read, and an
/// unreadable record being read as "no dependents". All data is synthetic, in an isolated root.
/// </summary>
public sealed class StrategyBuilderResearchDependencyTests : IDisposable
{
    private static readonly DateOnly Day = new(2024, 1, 2);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-tests", $"builder-dependency-{Guid.NewGuid():N}");
    private readonly List<ScheduledArchiveMaintenanceService> _services = new();
    private static int _next;

    public StrategyBuilderResearchDependencyTests() => Directory.CreateDirectory(_root);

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
    public async Task RetentionSweep_PreservesDataRetainedResearchRead_AndDisposesOfTheRest()
    {
        var spy = WriteExpiredPartition("SPY");
        var tlt = WriteExpiredPartition("TLT");
        var msft = WriteExpiredPartition("MSFT");
        var store = new StrategyBuilderEvidenceStore(_root);
        (await store.AppendEvidenceAsync("tenant", "company", Record(new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 31)))).Should().BeTrue();

        var execution = await Sweep(new StrategyBuilderResearchMarketDataDependencySource(store))
            .ExecuteMaintenanceAsync(MaintenanceTaskType.RetentionEnforcement);

        File.Exists(spy).Should().BeTrue("the retained research read SPY in January 2024");
        File.Exists(tlt).Should().BeTrue("it read TLT too");
        File.Exists(msft).Should().BeFalse("no retained record read MSFT");
        execution.LogMessages.Should().Contain(message =>
            message.Contains("SPY/Trade", StringComparison.Ordinal) &&
            message.Contains("strategy-builder-research:trend/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Scan_ReportsEachRecordsInstrumentsAndDates_AndResearchOutsideTheRangeDoesNotBlock()
    {
        var store = new StrategyBuilderEvidenceStore(_root);
        await store.AppendEvidenceAsync("tenant", "company", Record(new DateOnly(2023, 1, 3), new DateOnly(2023, 6, 30)));
        await store.AppendEvidenceAsync("other-tenant", "company", Record(new DateOnly(2023, 7, 3), new DateOnly(2023, 12, 29)));
        var source = new StrategyBuilderResearchMarketDataDependencySource(store);

        var scan = await source.ScanAsync();

        scan.Status.Should().Be(MarketDataDependencyCoverageStatus.Complete);
        scan.Dependencies.Should().HaveCount(2, "research of every tenant and company is retained data");
        scan.Dependencies.Should().OnlyContain(dependency =>
            dependency.Kind == StrategyBuilderResearchMarketDataDependencySource.DependencyKind &&
            dependency.Symbols!.SequenceEqual(new[] { "SPY", "TLT" }));
        var assessor = Assessor(source);
        assessor.Assess(new FileInfo(WriteExpiredPartition("SPY")), await assessor.CaptureBasisAsync()).Decision
            .Should().Be(MarketDataDispositionDecision.Eligible, "January 2024 is after both records' ranges");
    }

    [Fact]
    public async Task AnUnreadableRecord_MakesCoverageUnavailable_SoNothingIsDeleted()
    {
        var file = WriteExpiredPartition("MSFT");
        var store = new StrategyBuilderEvidenceStore(_root);
        var record = Record(new DateOnly(2023, 1, 3), new DateOnly(2023, 6, 30));
        await store.AppendEvidenceAsync("tenant", "company", record);
        var path = Directory.EnumerateFiles(Path.Combine(_root, "strategies", "builder-research"), "evidence-*.json", SearchOption.AllDirectories).Single();
        await File.WriteAllTextAsync(path, "{ not json");
        var source = new StrategyBuilderResearchMarketDataDependencySource(store);

        var scan = await source.ScanAsync();
        await Sweep(source).ExecuteMaintenanceAsync(MaintenanceTaskType.RetentionEnforcement);

        scan.Status.Should().Be(MarketDataDependencyCoverageStatus.Unavailable);
        scan.Detail.Should().Contain("1 Strategy Builder research record(s)");
        File.Exists(file).Should().BeTrue("the unreadable record could have read MSFT");
    }

    [Fact]
    public async Task NoRetainedResearch_IsCompleteCoverage_WithNoDependents()
    {
        var scan = await new StrategyBuilderResearchMarketDataDependencySource(new StrategyBuilderEvidenceStore(_root)).ScanAsync();

        scan.Status.Should().Be(MarketDataDependencyCoverageStatus.Complete);
        scan.Dependencies.Should().BeEmpty();
    }

    [Fact]
    public void StrategyBuilderRegistration_AddsTheSourceOnce_BesideOtherSources()
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<IMarketDataDependencySource>(
            services, new FixedSource());

        Meridian.Backtesting.BacktestingServiceCollectionExtensions.AddMeridianStrategyBuilder(services, _ => _root);
        Meridian.Backtesting.BacktestingServiceCollectionExtensions.AddMeridianStrategyBuilder(services, _ => _root);

        var registered = services.Where(static descriptor => descriptor.ServiceType == typeof(IMarketDataDependencySource)).ToArray();
        registered.Should().HaveCount(2);
        registered.Should().ContainSingle(static descriptor =>
            descriptor.ImplementationType == typeof(StrategyBuilderResearchMarketDataDependencySource));
    }

    private sealed class FixedSource : IMarketDataDependencySource
    {
        public string Name => "fixed";

        public Task<MarketDataDependencyScan> ScanAsync(CancellationToken ct = default) =>
            Task.FromResult(new MarketDataDependencyScan(Name, MarketDataDependencyCoverageStatus.Complete, []));
    }

    private static StrategyBuilderEvidenceRecord Record(DateOnly from, DateOnly to)
    {
        var definition = StrategyDefinitionExamples.TrendAllocation("SPY", "TLT");
        var at = new DateTimeOffset(2024, 6, 1, 0, 0, 0, TimeSpan.Zero);
        return new StrategyBuilderEvidenceRecord(
            $"{at.UtcDateTime:yyyyMMddHHmmssfff}-{Interlocked.Increment(ref _next):x8}",
            "trend",
            StrategyDefinitionStore.ComputeRevision(definition),
            StrategyDefinitionStore.ComputeEconomicFingerprint(definition),
            StrategyBuilderEvidenceKind.WalkForward,
            at,
            "researcher",
            new StrategyBuilderBacktestRequest(null, from, to),
            [],
            definition,
            WalkForward: new StrategyBuilderWalkForwardEvidence(
                120, 60, 0, false, StrategyBuilderObjective.RuleContribution, [new("entry_z", [2, 3])],
                3, 3, 200m, 100m, 5, 0.6, 300d, 50d));
    }

    private string WriteExpiredPartition(string symbol)
    {
        var path = Path.Combine(_root, symbol, "Trade", $"{Day:yyyy-MM-dd}.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, $"{{\"symbol\":\"{symbol}\",\"price\":101.25}}\n");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-400));
        return path;
    }

    private MarketDataDispositionAssessor Assessor(IMarketDataDependencySource source) =>
        new(new StorageOptions { RootPath = _root, RetentionDays = 30 }, new FileMarketDataPreservationHoldStore(_root), [source]);

    private ScheduledArchiveMaintenanceService Sweep(IMarketDataDependencySource source)
    {
        var options = new StorageOptions { RootPath = _root, RetentionDays = 30 };
        var service = new ScheduledArchiveMaintenanceService(
            NullLogger<ScheduledArchiveMaintenanceService>.Instance,
            new ArchiveMaintenanceScheduleManager(NullLogger<ArchiveMaintenanceScheduleManager>.Instance, Path.Combine(_root, $"_manager-{Guid.NewGuid():N}")),
            Substitute.For<IFileMaintenanceService>(),
            Substitute.For<ITierMigrationService>(),
            options,
            new MarketDataDispositionAssessor(options, new FileMarketDataPreservationHoldStore(_root), [source]));
        _services.Add(service);
        return service;
    }
}
