using FluentAssertions;
using Meridian.Application.Composition;
using Meridian.Application.Composition.Features;
using Meridian.Storage;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Maintenance;
using Meridian.Storage.Services;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Storage;
using Meridian.Tests.Infrastructure;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Storage.Lifecycle;

public sealed class HostRetentionCoverageTests : TempDirectoryTestBase
{
    private static readonly MarketDataRetentionPolicyBasis Policy =
        new(30, MarketDataRetentionPolicyAuthority.HostConfiguration, "Synthetic host policy");

    [Fact]
    public async Task MaintenanceWithoutWorkstation_PreservesExpiredDataAndReportsMissingHistory()
    {
        var file = WriteExpiredTrade();
        using var host = BuildHost();
        var assessor = host.GetRequiredService<MarketDataDispositionAssessor>();

        var preview = await assessor.PreviewAsync(Policy);

        preview.DependencyCoverageComplete.Should().BeFalse();
        preview.Coverage.Should().Contain(report => report.SourceName == MarketDataDependencyCoverage.ResearchWorkingSets &&
            report.Status == MarketDataDependencyCoverageStatus.Complete);
        preview.Coverage.Should().Contain(report => report.SourceName == MarketDataDependencyCoverage.StrategyRunHistory &&
            report.Status == MarketDataDependencyCoverageStatus.Unavailable);
        preview.Items.Single().Decision.Should().Be(MarketDataDispositionDecision.BlockedByIncompleteCoverage);
        Directory.Exists(Path.Combine(TestDataRoot, MarketDataLifecyclePaths.DirectoryName)).Should().BeFalse();

        var service = host.GetRequiredService<ScheduledArchiveMaintenanceService>();
        var execution = await service.ExecuteMaintenanceAsync(MaintenanceTaskType.RetentionEnforcement);
        execution.Result!.FilesSkipped.Should().Be(1);
        execution.Result.FilesProcessed.Should().Be(0);
        File.Exists(file).Should().BeTrue();
        File.Exists(MarketDataLifecyclePaths.DispositionReceiptsPath(TestDataRoot)).Should().BeFalse();
    }

    [Fact]
    public async Task BothSourcesReadSuccessfully_ThenAnUnreadableManifestBlocksRevalidationAndKeepsKnownDependencies()
    {
        var file = WriteExpiredTrade();
        using var host = BuildHost(new RetainedBacktestMarketDataDependencySource(new StrategyRunStore()));
        var assessor = host.GetRequiredService<MarketDataDispositionAssessor>();
        var preview = await assessor.PreviewAsync(Policy);
        preview.DependencyCoverageComplete.Should().BeTrue();
        preview.Items.Single().Decision.Should().Be(MarketDataDispositionDecision.Eligible);

        var store = host.GetRequiredService<IResearchWorkingSetStore>();
        var day = new DateOnly(2024, 1, 2);
        var manifest = await store.SealAsync(new ResearchWorkingSetRequest("Synthetic study", ["SPY"], day, day), "researcher");
        var directory = FileResearchWorkingSetStore.DirectoryFor(TestDataRoot);
        Directory.CreateDirectory(Path.Combine(directory, "broken.json"));

        var basis = await assessor.CaptureBasisAsync();
        basis.DependencyCoverageComplete.Should().BeFalse();
        basis.Fingerprint.Should().NotBe(preview.BasisFingerprint);
        var scan = basis.Scans.Single(source => source.SourceName == MarketDataDependencyCoverage.ResearchWorkingSets);
        scan.Status.Should().Be(MarketDataDependencyCoverageStatus.Unavailable);
        scan.Dependencies.Single().DependencyId.Should().Be($"research-working-set:{manifest.WorkingSetId}");
        (await assessor.RevalidateAsync(new FileInfo(file))).Decision.Should().Be(MarketDataDispositionDecision.BlockedByIncompleteCoverage);
    }

    [Fact]
    public async Task RegisterPathsWithWrongTypes_AreNotInterpretedAsEmptyRegisters()
    {
        WriteExpiredTrade();
        using var host = BuildHost(new RetainedBacktestMarketDataDependencySource(new StrategyRunStore()));
        var assessor = host.GetRequiredService<MarketDataDispositionAssessor>();
        Directory.CreateDirectory(new FileMarketDataPreservationHoldStore(TestDataRoot).RegisterPath);
        await File.WriteAllTextAsync(FileResearchWorkingSetStore.DirectoryFor(TestDataRoot), "not a directory");

        var preview = await assessor.PreviewAsync(Policy);

        preview.HoldRegisterProblem.Should().NotBeNullOrWhiteSpace();
        preview.DependencyCoverageComplete.Should().BeFalse();
        preview.Items.Single().Decision.Should().Be(MarketDataDispositionDecision.BlockedByUnreadableHoldRegister);
        preview.EligibleBytes.Should().Be(0);
    }

    [Fact]
    public async Task StrategyRepositoryWithCompatibilityDefault_CannotCertifyAnEmptyHistory()
    {
        WriteExpiredTrade();
        using var host = BuildHost(new RetainedBacktestMarketDataDependencySource(new LegacyRepository()));
        var preview = await host.GetRequiredService<MarketDataDispositionAssessor>().PreviewAsync(Policy);

        preview.DependencyCoverageComplete.Should().BeFalse();
        preview.Items.Single().Decision.Should().Be(MarketDataDispositionDecision.BlockedByIncompleteCoverage);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DuplicateOrMislabeledStrategySource_CannotCertifyCoverage(bool duplicate)
    {
        WriteExpiredTrade();
        var source = Substitute.For<IMarketDataDependencySource>();
        source.Name.Returns(MarketDataDependencyCoverage.StrategyRunHistory);
        source.ScanAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(new MarketDataDependencyScan(
            duplicate ? MarketDataDependencyCoverage.StrategyRunHistory : "unrelated", MarketDataDependencyCoverageStatus.Complete, [])));
        using var host = duplicate ? BuildHost(source, source) : BuildHost(source);

        var preview = await host.GetRequiredService<MarketDataDispositionAssessor>().PreviewAsync(Policy);

        preview.DependencyCoverageComplete.Should().BeFalse();
        preview.Items.Single().Decision.Should().Be(MarketDataDispositionDecision.BlockedByIncompleteCoverage);
    }

    private ServiceProvider BuildHost(params IMarketDataDependencySource[] sources)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new StorageOptions { RootPath = TestDataRoot, RetentionDays = Policy.RetentionDays });
        new MaintenanceFeatureRegistration().Register(services, CompositionOptions.Default);
        foreach (var source in sources)
            services.AddSingleton(source);

        services.AddSingleton(new ArchiveMaintenanceScheduleManager(NullLogger<ArchiveMaintenanceScheduleManager>.Instance, TestOutputDir));
        services.AddSingleton(Substitute.For<IFileMaintenanceService>());
        services.AddSingleton(Substitute.For<ITierMigrationService>());
        return services.BuildServiceProvider();
    }

    private string WriteExpiredTrade()
    {
        var path = Path.Combine(TestDataRoot, "SPY", "Trade", "2024-01-02.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{\"symbol\":\"SPY\",\"price\":101.250001}\n");
        File.SetLastWriteTimeUtc(path, new DateTime(2024, 1, 2, 14, 30, 0, DateTimeKind.Utc));
        return path;
    }

    private sealed class LegacyRepository : IStrategyRepository
    {
        public Task RecordRunAsync(StrategyRunEntry entry, CancellationToken ct = default) => throw new NotSupportedException();
        public IAsyncEnumerable<StrategyRunEntry> GetRunsAsync(string strategyId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<StrategyRunEntry?> GetLatestRunAsync(string strategyId, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
