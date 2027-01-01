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
    public async Task LegacyStudies_KeepSharedRetiredSeal_AndRefreshTheRegisterOnEachScan()
    {
        var spy = WriteExpiredPartition("SPY");
        WriteExpiredPartition("TLT");
        var options = new StorageOptions { RootPath = _root };
        var sets = new FileResearchWorkingSetStore(options);
        var start = Day.AddDays(1);
        var end = start.AddDays(365);
        var seal = await sets.SealAsync(new("Training", ["SPY", "TLT"], start, end), "analyst");
        var store = new StrategyBuilderEvidenceStore(_root);
        var source = new StrategyBuilderResearchMarketDataDependencySource(store, options);
        for (var i = 0; i < 2; i++)
        {
            var study = Record(start.AddDays(120), end);
            var bound = study with { Assumptions = study.Assumptions with { WorkingSetId = seal.WorkingSetId } };
            (await store.AppendEvidenceAsync("tenant", "company", bound)).Should().BeTrue();
        }

        await sets.RetireAsync(seal.WorkingSetId, "Complete", "analyst");
        var scan = await source.ScanAsync();
        scan.Status.Should().Be(MarketDataDependencyCoverageStatus.Complete, scan.Detail);
        scan.Dependencies.Should().ContainSingle(d => d.DependencyId == $"retained-working-set:{seal.WorkingSetId}" && d.From == Day);
        scan.Dependencies.Count(d => d.From == start).Should().Be(2);
        var assessor = Assessor(source);
        (await assessor.RevalidateAsync(new FileInfo(spy))).Decision.Should().Be(MarketDataDispositionDecision.BlockedByRetainedDependency);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.ScanAsync(cancelled.Token));
        var path = Path.Combine(FileResearchWorkingSetStore.DirectoryFor(_root), $"{seal.WorkingSetId}.json");
        File.Delete(path);
        (await assessor.RevalidateAsync(new FileInfo(spy))).Decision.Should().Be(MarketDataDispositionDecision.BlockedByIncompleteCoverage);
        File.Exists(spy).Should().BeTrue();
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
    public async Task HostReadLeases_AreVisibleAcrossAssessorsAndBlockRemovalUntilTheLastLeaseEnds()
    {
        var original = WriteExpiredPartition("MSFT");
        var source = new FixedSource();
        (await Assessor(source).CaptureBasisAsync()).DependencyCoverageComplete.Should().BeTrue();
        File.Exists(Path.Combine(_root, ".market-data-readers.lock")).Should().BeFalse();
        using (await MarketDataEvidenceLock.AcquireReadLeaseAsync(_root, CancellationToken.None))
        {
            using (await MarketDataEvidenceLock.AcquireReadLeaseAsync(_root, CancellationToken.None))
            {
                (await Assessor(source).CaptureBasisAsync()).DependencyCoverageComplete.Should().BeFalse();
            }
            await Sweep(source).ExecuteMaintenanceAsync(MaintenanceTaskType.RetentionEnforcement);
            File.Exists(original).Should().BeTrue();
        }

        (await Assessor(source).CaptureBasisAsync()).DependencyCoverageComplete.Should().BeTrue();
        await Sweep(source).ExecuteMaintenanceAsync(MaintenanceTaskType.RetentionEnforcement);
        File.Exists(original).Should().BeFalse();
    }

    [Fact]
    public async Task ResearchInProgress_BlocksDisposalAcrossStoresUntilTheLastReaderPublishesOrExits()
    {
        var original = WriteExpiredPartition("MSFT");
        var first = new StrategyBuilderEvidenceStore(_root);
        var second = new StrategyBuilderEvidenceStore(_root);
        var source = new StrategyBuilderResearchMarketDataDependencySource(second);
        using (await first.BeginResearchAsync(CancellationToken.None))
        {
            using (await second.BeginResearchAsync(CancellationToken.None))
            {
                (await source.ScanAsync()).Status.Should().Be(MarketDataDependencyCoverageStatus.Unavailable);
                await Sweep(source).ExecuteMaintenanceAsync(MaintenanceTaskType.RetentionEnforcement);
                File.Exists(original).Should().BeTrue();
            }
            (await source.ScanAsync()).Status.Should().Be(MarketDataDependencyCoverageStatus.Unavailable);
            await first.AppendEvidenceAsync("tenant", "company", Record(Day, Day));
        }

        var scan = await source.ScanAsync();
        scan.Status.Should().Be(MarketDataDependencyCoverageStatus.Complete);
        scan.Dependencies.Should().ContainSingle();
    }

    [Theory]
    [InlineData("folder")]
    [InlineData("index")]
    [InlineData("marker")]
    [InlineData("truncated")]
    [InlineData("bytes")]
    public async Task MissingOrChangedEvidenceAfterRestart_BlocksDisposal(string defect)
    {
        var file = WriteExpiredPartition("MSFT");
        var store = new StrategyBuilderEvidenceStore(_root);
        await store.AppendEvidenceAsync("tenant", "company", Record(Day, Day));
        var index = Path.Combine(_root, "_lifecycle", "strategy-builder-research", "membership");
        var research = Path.Combine(_root, "strategies", "builder-research");
        switch (defect)
        {
            case "folder":
                Directory.Move(research, Path.Combine(_root, "_disconnected"));
                break;
            case "index":
                File.Delete(index);
                break;
            case "marker":
                File.Delete(Path.Combine(research, ".membership-required"));
                break;
            case "truncated":
                await File.AppendAllTextAsync(index, "torn");
                break;
            case "bytes":
                var path = Directory.EnumerateFiles(research, "evidence-*.json", SearchOption.AllDirectories).Single();
                await File.AppendAllTextAsync(path, " "); // Still valid JSON, no longer the committed bytes.
                break;
        }

        var source = new StrategyBuilderResearchMarketDataDependencySource(new StrategyBuilderEvidenceStore(_root));
        (await source.ScanAsync()).Status.Should().Be(MarketDataDependencyCoverageStatus.Unavailable);
        await Sweep(source).ExecuteMaintenanceAsync(MaintenanceTaskType.RetentionEnforcement);
        File.Exists(file).Should().BeTrue();
    }

    [Fact]
    public async Task SameEvidenceInTwoScopes_LosingOneStillReportsTheOther_AndExactRetryRepairsThePendingMember()
    {
        var store = new StrategyBuilderEvidenceStore(_root);
        var evidence = Record(Day, Day);
        await store.AppendEvidenceAsync("first", "company", evidence);
        await store.AppendEvidenceAsync("second", "company", evidence);
        var path = Path.Combine(_root, "strategies", "builder-research",
            StrategyDefinitionStore.ScopeKey("second", "company"), "trend", $"evidence-{evidence.EvidenceId}.json");
        File.Delete(path);
        var reopened = new StrategyBuilderEvidenceStore(_root);
        var source = new StrategyBuilderResearchMarketDataDependencySource(reopened);
        var partial = await source.ScanAsync();
        partial.Status.Should().Be(MarketDataDependencyCoverageStatus.Unavailable);
        partial.Dependencies.Should().ContainSingle();

        await reopened.AppendEvidenceAsync("second", "company", evidence);
        var repaired = await source.ScanAsync();
        repaired.Status.Should().Be(MarketDataDependencyCoverageStatus.Complete);
        repaired.Dependencies.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LegacyEvidence_ScanIsReadOnly_FirstWriteOrDisposalAnchorsTheOlderEvidence(bool append)
    {
        var legacy = Record(Day, Day);
        var directory = Directory.CreateDirectory(Path.Combine(_root, "strategies", "builder-research",
            StrategyDefinitionStore.ScopeKey("tenant", "company"), "trend"));
        var path = Path.Combine(directory.FullName, $"evidence-{legacy.EvidenceId}.json");
        var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            legacy, StrategyBuilderJsonContext.Default.StrategyBuilderEvidenceRecord);
        byte[] withPreamble = [.. System.Text.Encoding.UTF8.GetPreamble(), .. bytes];
        await File.WriteAllBytesAsync(path, withPreamble);
        var store = new StrategyBuilderEvidenceStore(_root);
        var source = new StrategyBuilderResearchMarketDataDependencySource(store);
        (await source.ScanAsync()).Status.Should().Be(MarketDataDependencyCoverageStatus.Complete);
        Directory.Exists(Path.Combine(_root, "_lifecycle")).Should().BeFalse();

        if (append)
            await store.AppendEvidenceAsync("tenant", "company", Record(Day, Day));
        else
        {
            var unrelated = WriteExpiredPartition("MSFT");
            await Sweep(source).ExecuteMaintenanceAsync(MaintenanceTaskType.RetentionEnforcement);
            File.Exists(unrelated).Should().BeFalse();
        }
        (await source.ScanAsync()).Status.Should().Be(MarketDataDependencyCoverageStatus.Complete);
        File.Delete(path);
        (await source.ScanAsync()).Status.Should().Be(MarketDataDependencyCoverageStatus.Unavailable);
    }

    [Fact]
    public async Task DifferentRootAndWrongDirectoryType_CannotAttestAnEmptyHistory()
    {
        var store = new StrategyBuilderEvidenceStore(_root);
        var wrongRoot = new StrategyBuilderResearchMarketDataDependencySource(
            store, new StorageOptions { RootPath = Path.Combine(_root, "another") });
        (await wrongRoot.ScanAsync()).Status.Should().Be(MarketDataDependencyCoverageStatus.Unavailable);

        await File.WriteAllTextAsync(Path.Combine(_root, "strategies"), "not a directory");
        var source = new StrategyBuilderResearchMarketDataDependencySource(store);
        (await source.ScanAsync()).Status.Should().Be(MarketDataDependencyCoverageStatus.Unavailable);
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

    [Fact]
    public async Task RetentionSweep_PreservesTheEarlierPricesAStudyReplayedToWarmUp()
    {
        // The study opens in March and trains for 120 days, so its first window read January prices.
        var spy = WriteExpiredPartition("SPY");
        var store = new StrategyBuilderEvidenceStore(_root);
        await store.AppendEvidenceAsync("tenant", "company", Record(new DateOnly(2024, 3, 1), new DateOnly(2024, 6, 30)));

        await Sweep(new StrategyBuilderResearchMarketDataDependencySource(store)).ExecuteMaintenanceAsync(MaintenanceTaskType.RetentionEnforcement);

        File.Exists(spy).Should().BeTrue("running the study again needs those prices");
    }

    [Fact]
    public async Task RetainedScope_StartsAtTheFirstDayRead_NotAtTheWindow()
    {
        var store = new StrategyBuilderEvidenceStore(_root);
        var from = new DateOnly(2024, 3, 1);
        var plain = Record(from, new DateOnly(2024, 6, 30));
        var warmed = Record(from, new DateOnly(2024, 6, 30));
        warmed = warmed with { Assumptions = warmed.Assumptions with { WarmupFrom = from.AddDays(-10) } };
        await store.AppendEvidenceAsync("tenant", "company", plain);
        await store.AppendEvidenceAsync("tenant", "company", warmed);

        var records = (await store.ScanRetainedScopesAsync()).Records;

        records.Single(record => record.EvidenceId == plain.EvidenceId).From.Should().Be(from.AddDays(-120));
        records.Single(record => record.EvidenceId == warmed.EvidenceId).From.Should().Be(from.AddDays(-130));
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

    [Fact]
    public async Task ExactRetryAfterAnotherPublication_RestoresTheEarlierMemberWithoutDuplicatingItsIndexRow()
    {
        var first = Record(Day, Day);
        var second = Record(Day.AddDays(1), Day.AddDays(1));
        var store = new StrategyBuilderEvidenceStore(_root);
        (await store.AppendEvidenceAsync("tenant", "company", first)).Should().BeTrue();
        var path = Directory.EnumerateFiles(Path.Combine(_root, "strategies", "builder-research"),
            "evidence-*.json", SearchOption.AllDirectories).Single();
        var original = await File.ReadAllBytesAsync(path);
        File.Delete(path); // Simulate interruption after the membership row reached disk.

        (await store.AppendEvidenceAsync("tenant", "company", second)).Should().BeTrue();
        var index = Path.Combine(_root, "_lifecycle", "strategy-builder-research", "membership");
        var beforeRetry = await File.ReadAllBytesAsync(index);
        var reopened = new StrategyBuilderEvidenceStore(_root);
        var source = new StrategyBuilderResearchMarketDataDependencySource(reopened);
        (await source.ScanAsync()).Status.Should().Be(MarketDataDependencyCoverageStatus.Unavailable);

        (await reopened.AppendEvidenceAsync("tenant", "company", first)).Should().BeTrue();

        (await File.ReadAllBytesAsync(path)).Should().Equal(original);
        (await File.ReadAllBytesAsync(index)).Should().Equal(beforeRetry);
        var restored = await source.ScanAsync();
        restored.Status.Should().Be(MarketDataDependencyCoverageStatus.Complete);
        restored.Dependencies.Should().HaveCount(2);
    }
}
