using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Storage;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Maintenance;
using Meridian.Storage.Services;
using Meridian.Strategies.Models;
using Meridian.Strategies.Storage;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Storage.Lifecycle;

/// <summary>
/// Guards scheduled orphan cleanup. A <c>DELETED_</c> or <c>_temp</c> name and an age used to be
/// enough to delete a file anywhere under the data root, including ledger and strategy records, and
/// a <c>DELETED_</c> rename hid a symbol from its preservation holds and retained backtests. With a
/// disposition assessor the name only nominates a file; holds, dependents, coverage and scope
/// decide, and every deletion leaves receipts. All data is synthetic in an isolated root.
/// </summary>
public sealed class OrphanCleanupDispositionTests : IDisposable
{
    private static readonly DateOnly OldDay = new(2024, 1, 2);
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "meridian-tests", $"orphan-disposition-{Guid.NewGuid():N}");
    private readonly string _storageRoot;
    private readonly List<ScheduledArchiveMaintenanceService> _services = new();

    public OrphanCleanupDispositionTests()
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

    [Fact]
    public async Task GuardedCleanup_DeletesAnUnprotectedMarkedPartition_WithReceiptsBoundToItsContent()
    {
        var content = "{\"symbol\":\"QQQ\",\"price\":402.125,\"size\":300}\n";
        var file = WriteAged("DELETED_QQQ/Trade/2024-01-02.jsonl", content);

        var execution = await CreateCleanup([new FixedDependencySource([])])
            .ExecuteMaintenanceAsync(MaintenanceTaskType.Cleanup, CleanupOptions());

        File.Exists(file).Should().BeFalse();
        execution.Result!.Success.Should().BeTrue();
        execution.Result.IssuesResolved.Should().Be(1);
        var receipts = await new MarketDataDispositionReceiptLog(_storageRoot).ReadAllAsync();
        receipts.Select(static r => r.Phase).Should().Equal(
            MarketDataDispositionReceiptLog.IntentPhase, MarketDataDispositionReceiptLog.OutcomePhase);
        receipts.Should().OnlyContain(r => r.Policy.Authority == MarketDataRetentionPolicyAuthority.OrphanCleanup
            && !r.Policy.IsHostAttested && r.ExecutionId == execution.ExecutionId);
        receipts[1].Files.Should().ContainSingle(f => f.RelativePath == "DELETED_QQQ/Trade/2024-01-02.jsonl"
            && f.Outcome == "Deleted" && f.ContentSha256 == Sha256Digest.ComputeUtf8(content));
    }

    [Fact]
    public async Task GuardedCleanup_ARenameDoesNotEscapeAHoldOnTheOriginalSymbol()
    {
        var prices = "{\"symbol\":\"GLD\",\"price\":187.250001,\"quantity\":40}\n";
        var held = WriteAged("DELETED_GLD/Trade/2024-01-02.jsonl", prices);
        var holds = new FileMarketDataPreservationHoldStore(_storageRoot);
        var hold = await holds.PlaceAsync(new MarketDataPreservationHoldRequest("Price challenge", ["GLD"]), "reviewer");

        var execution = await CreateCleanup([new FixedDependencySource([])], holds)
            .ExecuteMaintenanceAsync(MaintenanceTaskType.Cleanup, CleanupOptions());

        (await File.ReadAllTextAsync(held)).Should().Be(prices, "the hold names GLD and the rename must not hide it");
        execution.Result!.IssuesResolved.Should().Be(0);
        execution.LogMessages.Should().Contain(m => m.Contains("DELETED_GLD/Trade", StringComparison.Ordinal)
            && m.Contains(nameof(MarketDataDispositionDecision.BlockedByPreservationHold), StringComparison.Ordinal)
            && m.Contains(hold.HoldId, StringComparison.Ordinal));
        File.Exists(MarketDataLifecyclePaths.DispositionReceiptsPath(_storageRoot)).Should().BeFalse("nothing was eligible, so no disposal was planned");
    }

    [Fact]
    public async Task GuardedCleanup_ARenameDoesNotEscapeARetainedBacktestOfTheOriginalSymbol()
    {
        // Fixture A: a retained backtest read SPY; an operator later renamed the folder.
        var backtested = WriteAged("DELETED_SPY/Trade/2024-01-02.jsonl");
        var runs = new StrategyRunStore();
        await runs.RecordRunAsync(CompletedBacktest("run-spy", new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 31), "SPY"));

        var execution = await CreateCleanup([new RetainedBacktestMarketDataDependencySource(runs)])
            .ExecuteMaintenanceAsync(MaintenanceTaskType.Cleanup, CleanupOptions());

        File.Exists(backtested).Should().BeTrue();
        execution.LogMessages.Should().Contain(m => m.Contains(nameof(MarketDataDispositionDecision.BlockedByRetainedDependency), StringComparison.Ordinal)
            && m.Contains("strategy-run:run-spy", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RetentionSweep_AlsoHonoursAHoldOnTheOriginalSymbolOfARenamedPartition()
    {
        var held = WriteAged("DELETED_GLD/Trade/2024-01-02.jsonl");
        var holds = new FileMarketDataPreservationHoldStore(_storageRoot);
        await holds.PlaceAsync(new MarketDataPreservationHoldRequest("Price challenge", ["GLD"]), "reviewer");
        var options = new StorageOptions { RootPath = _storageRoot, RetentionDays = 30 };

        await CreateService(options, new MarketDataDispositionAssessor(options, holds, [new FixedDependencySource([])]))
            .ExecuteMaintenanceAsync(MaintenanceTaskType.RetentionEnforcement);

        File.Exists(held).Should().BeTrue();
    }

    [Fact]
    public async Task GuardedCleanup_NeverDeletesFinancialRecordsThatCarryAnOrphanName()
    {
        var journal = WriteAged("ledger/DELETED_book-7/journal.jsonl", "{\"debit\":1250.00,\"credit\":0}\n");
        var runLedger = WriteAged("strategies/_temp/run-ledger.jsonl", "{\"cash\":-99.95}\n");
        var report = WriteAged("reporting/DELETED_q1/pack.parquet", "PAR1");

        var execution = await CreateCleanup([new FixedDependencySource([])])
            .ExecuteMaintenanceAsync(MaintenanceTaskType.Cleanup, CleanupOptions());

        File.Exists(journal).Should().BeTrue();
        File.Exists(runLedger).Should().BeTrue();
        File.Exists(report).Should().BeTrue();
        execution.Result!.IssuesFound.Should().Be(0, "orphan discovery never descends into fixed-path record stores");
        execution.Result.IssuesResolved.Should().Be(0);

        // Defence in depth: were a record store ever nominated, the assessor still refuses it.
        var options = new StorageOptions { RootPath = _storageRoot };
        var assessor = new MarketDataDispositionAssessor(options, new FileMarketDataPreservationHoldStore(_storageRoot), [new FixedDependencySource([])]);
        var basis = await assessor.CaptureBasisAsync();
        foreach (var path in new[] { journal, runLedger, report })
        {
            var orphan = new OrphanedFile(path, "symbol_marked_deleted", new FileInfo(path).Length, File.GetLastWriteTimeUtc(path));
            var assessment = assessor.AssessOrphan(orphan, basis, DateTime.UtcNow.AddDays(-7));
            assessment.IsEligible.Should().BeFalse();
            assessment.Assessment.Decision.Should().Be(MarketDataDispositionDecision.BlockedByUnidentifiedScope);
        }
    }

    [Fact]
    public async Task LegacyCleanup_WithoutAnAssessor_DisposesOfNoPartitionOrRecord()
    {
        // Without an assessor a name and an age cannot authorize disposal: the unguarded path is
        // limited to scratch files, so neither a marked partition nor a record store is touched.
        // Hosts composed by the maintenance feature registration always pass an assessor.
        var journal = WriteAged("ledger/DELETED_book-7/journal.jsonl");
        var partition = WriteAged("DELETED_QQQ/Trade/2024-01-02.jsonl");
        var options = new StorageOptions { RootPath = _storageRoot };

        await CreateService(options, assessor: null).ExecuteMaintenanceAsync(MaintenanceTaskType.Cleanup, CleanupOptions());

        File.Exists(journal).Should().BeTrue();
        File.Exists(partition).Should().BeTrue();
    }

    [Fact]
    public async Task GuardedCleanup_DeletesNothing_WhenDependencyCoverageIsIncomplete()
    {
        // Fixture B: no registered dependency source means dependents are unknown, not absent.
        var file = WriteAged("DELETED_MSFT/Bar/2024-01-02.jsonl");

        var execution = await CreateCleanup([]).ExecuteMaintenanceAsync(MaintenanceTaskType.Cleanup, CleanupOptions());

        File.Exists(file).Should().BeTrue();
        execution.LogMessages.Should().Contain(m => m.Contains(nameof(MarketDataDispositionDecision.BlockedByIncompleteCoverage), StringComparison.Ordinal));
    }

    [Fact]
    public async Task GuardedCleanup_RevalidatesSoADependentAddedAfterAssessmentStopsTheDelete()
    {
        // Fixture F: the dependent appears between the plan and the delete.
        var file = WriteAged("DELETED_TSLA/Trade/2024-01-02.jsonl");
        var source = new SequencedDependencySource(
            [],
            [new MarketDataDependency("strategy-run:late", "RetainedBacktest", "Started after the plan.", ["TSLA"], OldDay, OldDay)]);

        var execution = await CreateCleanup([source]).ExecuteMaintenanceAsync(MaintenanceTaskType.Cleanup, CleanupOptions());

        File.Exists(file).Should().BeTrue();
        execution.Result!.IssuesResolved.Should().Be(0);
        var outcome = (await new MarketDataDispositionReceiptLog(_storageRoot).ReadAllAsync()).Last();
        outcome.Phase.Should().Be(MarketDataDispositionReceiptLog.OutcomePhase);
        outcome.Files.Should().ContainSingle(f => f.Outcome == "Skipped"
            && f.Detail!.Contains(nameof(MarketDataDispositionDecision.BlockedByRetainedDependency), StringComparison.Ordinal));
    }

    [Fact]
    public async Task GuardedCleanup_KeepsRecentCandidatesQuarantineAndEverythingOnADryRun()
    {
        var recent = WriteAged("DELETED_IBM/Trade/2024-01-02.jsonl", daysOld: 1);
        var quarantined = WriteAged("_quarantine/DELETED_IBM/2024-01-03.jsonl");
        var aged = WriteAged("DELETED_AAPL/Trade/2024-01-02.jsonl");
        var cleanup = CreateCleanup([new FixedDependencySource([])]);

        var dryRun = await cleanup.ExecuteMaintenanceAsync(MaintenanceTaskType.Cleanup, CleanupOptions(dryRun: true));

        File.Exists(aged).Should().BeTrue("a dry run never deletes");
        File.Exists(MarketDataLifecyclePaths.DispositionReceiptsPath(_storageRoot)).Should().BeFalse();
        dryRun.LogMessages.Should().Contain(m => m.StartsWith("[DRY RUN] Would delete orphan:", StringComparison.Ordinal) && m.Contains("DELETED_AAPL", StringComparison.Ordinal));

        await cleanup.ExecuteMaintenanceAsync(MaintenanceTaskType.Cleanup, CleanupOptions());

        File.Exists(aged).Should().BeFalse();
        File.Exists(recent).Should().BeTrue("it was written within the orphan age");
        File.Exists(quarantined).Should().BeTrue("quarantine is retained recovery evidence");
    }

    [Fact]
    public async Task OrphanPreview_IsReadOnly_AndExplainsEachCandidate()
    {
        var eligible = WriteAged("DELETED_QQQ/Trade/2024-01-02.jsonl");
        var held = WriteAged("DELETED_GLD/Trade/2024-01-02.jsonl");
        var journal = WriteAged("ledger/_temp/journal.jsonl");
        var recent = WriteAged("DELETED_IBM/Trade/2024-01-02.jsonl", daysOld: 1);
        var holds = new FileMarketDataPreservationHoldStore(_storageRoot);
        await holds.PlaceAsync(new MarketDataPreservationHoldRequest("Audit", ["GLD"]), "reviewer");
        var options = new StorageOptions { RootPath = _storageRoot };
        var assessor = new MarketDataDispositionAssessor(options, holds, [new FixedDependencySource([])]);
        var orphans = await new FileMaintenanceService(options).FindOrphansAsync();
        orphans.OrphanedFiles.Should().NotContain(o => o.Path == journal, "discovery never descends into fixed-path record stores");
        // Nominate the record anyway: the preview must still explain why it is preserved.
        var nominated = orphans.OrphanedFiles
            .Append(new OrphanedFile(journal, "temporary_file", new FileInfo(journal).Length, File.GetLastWriteTimeUtc(journal)))
            .ToArray();

        var preview = await assessor.PreviewOrphansAsync(nominated, orphanAgeDays: 7);

        foreach (var path in new[] { eligible, held, journal, recent })
            File.Exists(path).Should().BeTrue("a preview changes nothing");
        preview.OrphanCount.Should().Be(4);
        preview.EligibleCount.Should().Be(1);
        preview.PreservedCount.Should().Be(3);
        preview.DependencyCoverageComplete.Should().BeTrue();
        Item(preview, "DELETED_QQQ").IsEligible.Should().BeTrue();
        Item(preview, "DELETED_QQQ").Assessment.Scope.Symbol.Should().Be("DELETED_QQQ", "the stored scope is reported as found, not rewritten");
        Item(preview, "DELETED_GLD").Assessment.Decision.Should().Be(MarketDataDispositionDecision.BlockedByPreservationHold);
        Item(preview, "ledger/").Assessment.Decision.Should().Be(MarketDataDispositionDecision.BlockedByUnidentifiedScope);
        Item(preview, "DELETED_IBM").MeetsAgeThreshold.Should().BeFalse();
        Item(preview, "DELETED_IBM").IsEligible.Should().BeFalse();
        preview.Limitations.Should().Contain(l => l.StartsWith("Preview only", StringComparison.Ordinal));
        File.Exists(MarketDataLifecyclePaths.DispositionReceiptsPath(_storageRoot)).Should().BeFalse();
    }

    private static MarketDataOrphanAssessment Item(MarketDataOrphanDispositionPreview preview, string pathPrefix) =>
        preview.Items.Single(item => item.Assessment.RelativePath.StartsWith(pathPrefix, StringComparison.Ordinal));

    private static MaintenanceTaskOptions CleanupOptions(bool dryRun = false) => new()
    {
        DeleteOrphans = true,
        DeleteTemporaryFiles = false,
        OrphanAgeDays = 7,
        DryRun = dryRun
    };

    private ScheduledArchiveMaintenanceService CreateCleanup(
        IReadOnlyList<IMarketDataDependencySource> sources,
        IMarketDataPreservationHoldStore? holds = null)
    {
        var options = new StorageOptions { RootPath = _storageRoot };
        return CreateService(options, new MarketDataDispositionAssessor(options, holds ?? new FileMarketDataPreservationHoldStore(_storageRoot), sources));
    }

    private ScheduledArchiveMaintenanceService CreateService(StorageOptions options, MarketDataDispositionAssessor? assessor)
    {
        var manager = new ArchiveMaintenanceScheduleManager(
            NullLogger<ArchiveMaintenanceScheduleManager>.Instance, Path.Combine(_tempRoot, $"manager-{Guid.NewGuid():N}"));
        var service = assessor is null
            ? new ScheduledArchiveMaintenanceService(NullLogger<ScheduledArchiveMaintenanceService>.Instance, manager,
                new FileMaintenanceService(options), Substitute.For<ITierMigrationService>(), options)
            : new ScheduledArchiveMaintenanceService(NullLogger<ScheduledArchiveMaintenanceService>.Instance, manager,
                new FileMaintenanceService(options), Substitute.For<ITierMigrationService>(), options, assessor);
        _services.Add(service);
        return service;
    }

    private string WriteAged(string relativePath, string? content = null, int daysOld = 400)
    {
        var path = Path.Combine(_storageRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content ?? "{\"price\":101.25}\n");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-daysOld));
        return path;
    }

    private static StrategyRunEntry CompletedBacktest(string runId, DateOnly from, DateOnly to, params string[] symbols)
    {
        var result = new BacktestResult(
            new BacktestRequest(from, to, symbols),
            new HashSet<string>(symbols, StringComparer.OrdinalIgnoreCase),
            [], [], [], null!, null!, TimeSpan.Zero, 0);
        return new StrategyRunEntry(runId, "strategy-1", "Synthetic momentum", RunType.Backtest,
            new DateTimeOffset(2024, 6, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2024, 6, 1, 0, 5, 0, TimeSpan.Zero), result,
            TerminalStatus: StrategyRunStatus.Completed);
    }

    private sealed class FixedDependencySource(IReadOnlyList<MarketDataDependency> dependencies) : IMarketDataDependencySource
    {
        public string Name => "fixed";

        public Task<MarketDataDependencyScan> ScanAsync(CancellationToken ct = default) =>
            Task.FromResult(new MarketDataDependencyScan(Name, MarketDataDependencyCoverageStatus.Complete, dependencies.ToArray()));
    }

    /// <summary>Returns the first list on the first scan and the second list on every later scan.</summary>
    private sealed class SequencedDependencySource(
        IReadOnlyList<MarketDataDependency> first,
        IReadOnlyList<MarketDataDependency> later) : IMarketDataDependencySource
    {
        private int _scans;

        public string Name => "sequenced";

        public Task<MarketDataDependencyScan> ScanAsync(CancellationToken ct = default)
        {
            var scan = Interlocked.Increment(ref _scans);
            return Task.FromResult(new MarketDataDependencyScan(Name, MarketDataDependencyCoverageStatus.Complete, scan == 1 ? first : later));
        }
    }
}
