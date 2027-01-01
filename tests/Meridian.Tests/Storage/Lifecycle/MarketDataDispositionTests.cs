using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Composition;
using Meridian.Application.Composition.Features;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Storage;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Maintenance;
using Meridian.Storage.Operations;
using Meridian.Storage.Policies;
using Meridian.Storage.Services;
using Meridian.Storage.Sinks;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Storage;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Storage.Lifecycle;

/// <summary>
/// Guards dependency-aware market-data disposal. The failure modes under guard: retention deleting
/// data a retained backtest read, data under a preservation hold, or anything at all while the
/// evidence that would rule out a dependent is missing; and disposals that leave no evidence of what
/// was deleted. All data here is synthetic and lives in an isolated temporary root.
/// </summary>
public sealed class MarketDataDispositionTests : IDisposable
{
    private static readonly DateOnly OldDay = new(2024, 1, 2);
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "meridian-tests", $"disposition-{Guid.NewGuid():N}");
    private readonly string _storageRoot;
    private readonly List<ScheduledArchiveMaintenanceService> _services = new();

    public MarketDataDispositionTests()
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
    [InlineData(true)]
    [InlineData(false)]
    public async Task HostWriter_RestartPreservesHeldSealedAndBacktestedPartitions_AndReceiptsOnlyEligibleBytes(bool byAge)
    {
        var prices = "{\"price\":101.250001,\"quantity\":125}\n";
        var held = WriteExpiredPartition("GLD", "Trade", OldDay, prices);
        var sealedFile = WriteExpiredPartition("IWM", "Trade", OldDay, prices);
        var backtested = WriteExpiredPartition("SPY", "Trade", OldDay, prices);
        var eligible = WriteExpiredPartition("QQQ", "Trade", OldDay, prices);
        var options = new StorageOptions
        {
            RootPath = _storageRoot,
            RetentionDays = byAge ? 30 : null,
            MaxTotalBytes = byAge ? null : 1
        };

        var history = new FileOperationalCaseHistoryStore(_storageRoot);
        await new StrategyRunStore(history).RecordRunAsync(CompletedBacktest("run-spy", OldDay, OldDay, "SPY"));
        await new FileMarketDataPreservationHoldStore(_storageRoot).PlaceAsync(
            new MarketDataPreservationHoldRequest("Price challenge", ["GLD"]), "reviewer");
        var manifest = await new FileResearchWorkingSetStore(options).SealAsync(
            new ResearchWorkingSetRequest("Small cap", ["IWM"], OldDay, OldDay), "analyst");
        manifest.UsageRights.Should().Be(ResearchWorkingSetUsageRights.NotEstablished);

        // Compose fresh readers over the persisted evidence, including the run history chain.
        var services = new ServiceCollection();
        services.AddSingleton(options);
        new MaintenanceFeatureRegistration().Register(services, CompositionOptions.Default);
        new PipelineFeatureRegistration().Register(services, CompositionOptions.Default);
        services.AddSingleton<IMarketDataDependencySource>(
            new RetainedBacktestMarketDataDependencySource(new StrategyRunStore(new FileOperationalCaseHistoryStore(_storageRoot))));
        await using var host = services.BuildServiceProvider();
        var assessor = host.GetRequiredService<MarketDataDispositionAssessor>();
        var preview = await assessor.PreviewAsync(new MarketDataRetentionPolicyBasis(30, MarketDataRetentionPolicyAuthority.OperatorWhatIf, "test"));
        preview.CandidateCount.Should().Be(4);
        preview.EligibleCount.Should().Be(1);
        preview.Items.Single(item => item.Scope.Symbol == "SPY").BlockingReferences.Should().Contain("strategy-run:run-spy");
        preview.Items.Single(item => item.Scope.Symbol == "IWM").BlockingReferences.Should().Contain($"research-working-set:{manifest.WorkingSetId}");
        File.Exists(eligible).Should().BeTrue();

        await host.GetRequiredService<JsonlStorageSink>().RunRetentionCleanupAsync();

        File.Exists(eligible).Should().BeFalse();
        foreach (var path in new[] { held, sealedFile, backtested })
        {
            var retained = await File.ReadAllTextAsync(path);
            retained.Should().Be(prices);
            using var row = JsonDocument.Parse(retained);
            (row.RootElement.GetProperty("price").GetDecimal() * row.RootElement.GetProperty("quantity").GetInt32())
                .Should().Be(12656.250125m);
        }

        var verified = await host.GetRequiredService<IResearchWorkingSetStore>().VerifyAsync(manifest.WorkingSetId);
        verified!.Integrity.Should().Be(ResearchWorkingSetIntegrity.Intact);
        var receipts = await new MarketDataDispositionReceiptLog(_storageRoot).ReadAllAsync();
        receipts.Select(r => r.Phase).Should().Equal("Intent", "Outcome");
        receipts.Should().OnlyContain(r => r.Policy.IsHostAttested && r.Policy.MaxTotalBytes == options.MaxTotalBytes);
        receipts[1].Files.Should().ContainSingle(f => f.RelativePath == "QQQ/Trade/2024-01-02.jsonl"
            && f.ContentSha256 == Sha256Digest.ComputeUtf8(prices) && f.Outcome == "Deleted");
    }

    [Fact]
    public async Task Writer_WithNoAssessor_PreservesFilesDespiteAgeAndCapacityPressure()
    {
        var file = WriteExpiredPartition("SPY", "Trade", OldDay);
        var options = new StorageOptions { RootPath = _storageRoot, RetentionDays = 1, MaxTotalBytes = 1 };
        await using var sink = new JsonlStorageSink(options, new JsonlStoragePolicy(options));
        await sink.RunRetentionCleanupAsync();
        File.Exists(file).Should().BeTrue();
        File.Exists(MarketDataLifecyclePaths.DispositionReceiptsPath(_storageRoot)).Should().BeFalse();
    }

    [Fact]
    public async Task Writer_AChangedOldestPartitionInvalidatesTheCapacityPlan()
    {
        var first = WriteExpiredPartition("SPY", "Trade", OldDay, daysOld: 401);
        var second = WriteExpiredPartition("QQQ", "Trade", OldDay);
        var options = new StorageOptions { RootPath = _storageRoot, MaxTotalBytes = new FileInfo(second).Length };
        var source = new SequencedDependencySource([], [], onScan: scan =>
        {
            if (scan == 1)
                File.AppendAllText(first, "{\"late\":true}\n");
        });
        var assessor = new MarketDataDispositionAssessor(options, new FixedHoldStore(), [source]);
        await using var sink = new JsonlStorageSink(options, new JsonlStoragePolicy(options), JsonlBatchOptions.NoBatching, null, assessor);

        await sink.RunRetentionCleanupAsync();

        File.Exists(first).Should().BeTrue();
        File.Exists(second).Should().BeTrue();
        File.Exists(MarketDataLifecyclePaths.DispositionReceiptsPath(_storageRoot)).Should().BeFalse();
    }

    [Fact]
    public async Task ScheduledSweep_SameSizeCorrectionWithRestoredTimestamp_DoesNotMatchIntent()
    {
        var path = WriteExpiredPartition("TSLA", "Trade", OldDay, "{\"price\":123.45}\n");
        var stamp = File.GetLastWriteTimeUtc(path);
        var source = new SequencedDependencySource([], [], onScan: scan =>
        {
            if (scan == 2)
            {
                File.WriteAllText(path, "{\"price\":123.46}\n");
                File.SetLastWriteTimeUtc(path, stamp);
            }
        });

        var execution = await CreateSweep(30, [source]).ExecuteMaintenanceAsync(MaintenanceTaskType.RetentionEnforcement);

        execution.Result!.FilesProcessed.Should().Be(0);
        File.ReadAllText(path).Should().Contain("123.46");
        var outcome = (await new MarketDataDispositionReceiptLog(_storageRoot).ReadAllAsync()).Last();
        outcome.Files.Should().ContainSingle(f => f.Outcome == "Skipped" && f.Detail!.Contains("Content differs"));
    }

    [Fact]
    public async Task ActiveSealUnderEarlierLayout_BlocksMisidentifiedPartition()
    {
        var file = WriteExpiredPartition("SPY", "Trade", OldDay);
        var sets = new FileResearchWorkingSetStore(new StorageOptions { RootPath = _storageRoot });
        await sets.SealAsync(new ResearchWorkingSetRequest("Original layout", ["SPY"], OldDay, OldDay), "researcher");
        var changed = new StorageOptions { RootPath = _storageRoot, NamingConvention = FileNamingConvention.ByType };
        var assessor = new MarketDataDispositionAssessor(changed, new FixedHoldStore(),
            [new ResearchWorkingSetMarketDataDependencySource(sets, changed)]);

        var current = await assessor.RevalidateAsync(new FileInfo(file));

        current.Decision.Should().Be(MarketDataDispositionDecision.BlockedByIncompleteCoverage);
        File.Exists(file).Should().BeTrue();
    }

    [Fact]
    public async Task ResultWithoutRequest_CannotAttestCompleteCoverage()
    {
        var runs = new StrategyRunStore();
        var run = CompletedBacktest("partial", OldDay, OldDay, "SPY");
        await runs.RecordRunAsync(run with { Metrics = run.Metrics! with { Request = null! } });
        var scan = await new RetainedBacktestMarketDataDependencySource(runs).ScanAsync();
        scan.Status.Should().Be(MarketDataDependencyCoverageStatus.Unavailable);
        scan.Detail.Should().Contain("request");
    }

    [Theory]
    [InlineData("intact")]
    [InlineData("missing")]
    [InlineData("digest")]
    [InlineData("layout")]
    [InlineData("schema")]
    [InlineData("conflict")]
    public async Task RetiredSeal_RetainedRunStillProtectsCarryIn_AfterRestart(string scenario)
    {
        const string prices = "{\"price\":101.250001,\"quantity\":125}\n";
        var path = WriteExpiredPartition("SPY", "Trade", OldDay, prices);
        var unused = WriteExpiredPartition("QQQ", "Trade", OldDay);
        var day = OldDay.AddDays(1);
        var options = new StorageOptions { RootPath = _storageRoot };
        var sets = new FileResearchWorkingSetStore(options);
        var seal = await sets.SealAsync(new("Baseline", ["SPY"], day, day), "analyst");
        seal.Entries.Single().PeriodStart.Should().Be(OldDay);
        await sets.RetireAsync(seal.WorkingSetId, "Finished study", "analyst");
        var journal = new FileOperationalCaseHistoryStore(_storageRoot);
        var runs = new StrategyRunStore(journal);
        var source = new RetainedBacktestMarketDataDependencySource(runs, options, journal);
        var assessor = CreateAssessor([source, new ResearchWorkingSetMarketDataDependencySource(sets, options)],
            new FileMarketDataPreservationHoldStore(_storageRoot));
        (await assessor.RevalidateAsync(new FileInfo(path))).Decision.Should().Be(MarketDataDispositionDecision.Eligible);

        var id = scenario == "missing" ? $"ws-{new string('a', 32)}" : seal.WorkingSetId;
        var digest = scenario == "digest" ? new string('a', 64) : seal.DatasetIdentity;
        var run = CompletedBacktest("run-sealed", day, day, "SPY");
        var metrics = run.Metrics!;
        await runs.RecordRunAsync(run with
        {
            Metrics = metrics with
            {
                Request = metrics.Request with { ResearchWorkingSetId = id },
                ResearchWorkingSet = new(scenario == "conflict" ? $"ws-{new string('b', 32)}" : id,
                    "Baseline", digest, seal.SealedAtUtc, seal.SealedAtUtc, 1, [], "NotEstablished")
            }
        });

        if (scenario == "layout")
            options = options with { DatePartition = DatePartition.Monthly };
        if (scenario == "schema")
        {
            var manifest = Path.Combine(FileResearchWorkingSetStore.DirectoryFor(_storageRoot), $"{id}.json");
            await File.WriteAllTextAsync(manifest, "{\"schemaVersion\":999}");
        }

        var reopened = new FileOperationalCaseHistoryStore(_storageRoot);
        var reader = new RetainedBacktestMarketDataDependencySource(new StrategyRunStore(reopened), options, reopened);
        var scan = await reader.ScanAsync();
        scan.Dependencies.Should().Contain(d => d.DependencyId == "strategy-run:run-sealed" && d.From == day);
        var intact = scenario == "intact";
        scan.Status.Should().Be(intact ? MarketDataDependencyCoverageStatus.Complete
            : MarketDataDependencyCoverageStatus.Unavailable, scan.Detail);
        if (intact)
        {
            var refreshed = await assessor.RevalidateAsync(new FileInfo(path));
            refreshed.Decision.Should().Be(MarketDataDispositionDecision.BlockedByRetainedDependency);
            refreshed.BlockingReferences.Should().Contain($"retained-working-set:{id}");
            (await FileResearchWorkingSetStore.CheckReplayAsync(_storageRoot, id, ["SPY"], day, day))
                .Permitted.Should().BeFalse();
        }

        await CreateSweep(30, [reader]).ExecuteMaintenanceAsync(MaintenanceTaskType.RetentionEnforcement);
        (await File.ReadAllTextAsync(path)).Should().Be(prices);
        File.Exists(unused).Should().Be(!intact, "incomplete coverage must protect even unrelated candidates");
    }

    [Fact]
    public async Task RetentionSweep_PreservesDataReadByARetainedBacktest_AndDisposesOfTheRest()
    {
        // Fixture A: a retained backtest read SPY over January 2024; AAPL was never read.
        var spy = WriteExpiredPartition("SPY", "Trade", OldDay);
        var aapl = WriteExpiredPartition("AAPL", "Trade", OldDay);
        var runs = new StrategyRunStore();
        await runs.RecordRunAsync(CompletedBacktest("run-spy", new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 31), "SPY"));
        var sut = CreateSweep(retentionDays: 30, sources: [new RetainedBacktestMarketDataDependencySource(runs)]);

        var execution = await sut.ExecuteMaintenanceAsync(MaintenanceTaskType.RetentionEnforcement);

        File.Exists(spy).Should().BeTrue("the retained backtest run-spy read it");
        File.Exists(aapl).Should().BeFalse();
        execution.Status.Should().Be(MaintenanceExecutionStatus.Completed);
        execution.Result!.FilesProcessed.Should().Be(1);
        execution.Result.FilesSkipped.Should().Be(1);
        execution.LogMessages.Should().Contain(message =>
            message.Contains("SPY/Trade", StringComparison.Ordinal) &&
            message.Contains(nameof(MarketDataDispositionDecision.BlockedByRetainedDependency), StringComparison.Ordinal) &&
            message.Contains("strategy-run:run-spy", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RetentionSweep_DeletesNothing_WhenADependencySourceIsUnavailable()
    {
        // Fixture B: an unreadable authority means "unknown", never "no dependents".
        var file = WriteExpiredPartition("MSFT", "Bar", OldDay);
        var failing = Substitute.For<IStrategyRepository>();
        failing.GetAllRunsAsync(Arg.Any<CancellationToken>()).Returns(_ => ThrowingRuns());
        var sut = CreateSweep(retentionDays: 30, sources: [new RetainedBacktestMarketDataDependencySource(failing)]);

        var execution = await sut.ExecuteMaintenanceAsync(MaintenanceTaskType.RetentionEnforcement);

        File.Exists(file).Should().BeTrue();
        execution.Result!.FilesProcessed.Should().Be(0);
        execution.LogMessages.Should().Contain(message =>
            message.Contains(nameof(MarketDataDispositionDecision.BlockedByIncompleteCoverage), StringComparison.Ordinal) &&
            message.Contains("strategy-run-history unavailable", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RetentionSweep_DeletesNothing_WhenNoDependencySourceIsRegistered()
    {
        var file = WriteExpiredPartition("MSFT", "Bar", OldDay);
        var sut = CreateSweep(retentionDays: 30, sources: []);

        await sut.ExecuteMaintenanceAsync(MaintenanceTaskType.RetentionEnforcement);

        File.Exists(file).Should().BeTrue("with no dependency source registered, absence of dependents is unknown");
    }

    [Fact]
    public async Task RetentionSweep_RetainsIntentAndOutcomeReceipts_WithTheDeletedContentHash()
    {
        // Fixture C (evidence half): what was disposed of stays provable after it is gone.
        var file = WriteExpiredPartition("IBM", "Quote", OldDay, content: "{\"symbol\":\"IBM\",\"bid\":187.25,\"ask\":187.27}\n");
        var expectedSha = Sha256Digest.Compute(await File.ReadAllBytesAsync(file));
        var sut = CreateSweep(retentionDays: 30, sources: [new FixedDependencySource([])]);

        var execution = await sut.ExecuteMaintenanceAsync(MaintenanceTaskType.RetentionEnforcement);

        File.Exists(file).Should().BeFalse();
        var receipts = await new MarketDataDispositionReceiptLog(_storageRoot).ReadAllAsync();
        receipts.Select(static receipt => receipt.Phase).Should().Equal(
            MarketDataDispositionReceiptLog.IntentPhase, MarketDataDispositionReceiptLog.OutcomePhase);
        receipts.Select(static receipt => receipt.ReceiptId).Distinct().Should().ContainSingle();
        receipts.Should().OnlyContain(receipt => receipt.ExecutionId == execution.ExecutionId);
        receipts[0].Files.Should().ContainSingle(entry => entry.RelativePath == "IBM/Quote/2024-01-02.jsonl" && entry.Outcome == "Planned" && entry.ContentSha256 == expectedSha);
        receipts[1].Files.Should().ContainSingle(entry => entry.Outcome == "Deleted" && entry.ContentSha256 == expectedSha);
        receipts[1].Policy.Authority.Should().Be(MarketDataRetentionPolicyAuthority.HostConfiguration);
    }

    [Fact]
    public async Task RetentionSweep_DeletesNothing_WhenTheIntentReceiptCannotBeRetained()
    {
        // Fixture D analogue: evidence first; a failed evidence write leaves the source untouched.
        var file = WriteExpiredPartition("IBM", "Trade", OldDay);
        await File.WriteAllTextAsync(Path.Combine(_storageRoot, MarketDataLifecyclePaths.DirectoryName), "not a directory");
        var holds = new FixedHoldStore();
        var sut = CreateSweep(retentionDays: 30, sources: [new FixedDependencySource([])], holds: holds);

        var execution = await sut.ExecuteMaintenanceAsync(MaintenanceTaskType.RetentionEnforcement);

        File.Exists(file).Should().BeTrue();
        execution.Result!.Success.Should().BeFalse();
        execution.Result.FilesProcessed.Should().Be(0);
        execution.LogMessages.Should().Contain(message => message.StartsWith("No files deleted: the disposition intent receipt", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RetentionSweep_Revalidates_SoADependentCreatedAfterAssessmentStopsTheDelete()
    {
        // Fixture F: the dependent appears between assessment and deletion.
        var file = WriteExpiredPartition("TSLA", "Trade", OldDay);
        var source = new SequencedDependencySource(
            [],
            [new MarketDataDependency("strategy-run:late", "RetainedBacktest", "Started after the preview.", ["TSLA"], OldDay, OldDay)]);
        var sut = CreateSweep(retentionDays: 30, sources: [source]);

        var execution = await sut.ExecuteMaintenanceAsync(MaintenanceTaskType.RetentionEnforcement);

        File.Exists(file).Should().BeTrue();
        execution.Result!.FilesProcessed.Should().Be(0);
        var outcome = (await new MarketDataDispositionReceiptLog(_storageRoot).ReadAllAsync()).Last();
        outcome.Phase.Should().Be(MarketDataDispositionReceiptLog.OutcomePhase);
        outcome.Files.Should().ContainSingle(entry => entry.Outcome == "Skipped" && entry.Detail!.Contains(nameof(MarketDataDispositionDecision.BlockedByRetainedDependency)));
    }

    [Fact]
    public async Task RetentionSweep_Revalidates_SoAFileRewrittenAfterAssessmentIsKept()
    {
        var file = WriteExpiredPartition("TSLA", "Bar", OldDay);
        var source = new SequencedDependencySource([], [], onScan: scan =>
        {
            if (scan == 2)
            {
                File.AppendAllText(file, "{\"late\":true}\n");
                File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-400));
            }
        });
        var sut = CreateSweep(retentionDays: 30, sources: [source]);

        await sut.ExecuteMaintenanceAsync(MaintenanceTaskType.RetentionEnforcement);

        File.Exists(file).Should().BeTrue("the file changed after it was assessed and hashed");
    }

    [Fact]
    public async Task RetentionSweep_Cancelled_LeavesUnreachedFilesAndRecordsAnOutcome()
    {
        var first = WriteExpiredPartition("AAA", "Trade", OldDay);
        var second = WriteExpiredPartition("BBB", "Trade", OldDay);
        using var cts = new CancellationTokenSource();
        // Scan 1 = assessment, scan 2 = revalidation of the first file; cancel on that revalidation.
        var source = new SequencedDependencySource([], [], onScan: scan =>
        {
            if (scan == 2)
                cts.Cancel();
        });
        var sut = CreateSweep(retentionDays: 30, sources: [source]);

        var execution = await sut.ExecuteMaintenanceAsync(MaintenanceTaskType.RetentionEnforcement, ct: cts.Token);

        File.Exists(first).Should().BeTrue();
        File.Exists(second).Should().BeTrue();
        execution.Status.Should().NotBe(MaintenanceExecutionStatus.Completed);
        var outcome = (await new MarketDataDispositionReceiptLog(_storageRoot).ReadAllAsync()).Last();
        outcome.Phase.Should().Be(MarketDataDispositionReceiptLog.OutcomePhase);
        outcome.Files.Should().HaveCount(2).And.OnlyContain(entry => entry.Outcome == "NotAttempted");
    }

    [Fact]
    public async Task PreservationHold_BlocksDisposal_UntilReleased_AndTheReleasedHoldIsRetained()
    {
        var held = WriteExpiredPartition("NVDA", "Trade", OldDay);
        var holds = new FileMarketDataPreservationHoldStore(_storageRoot);
        var hold = await holds.PlaceAsync(new MarketDataPreservationHoldRequest("Pricing dispute review", ["nvda"], new DateOnly(2024, 1, 1), new DateOnly(2024, 1, 31)), "ops-lead");
        var sut = CreateSweep(retentionDays: 30, sources: [new FixedDependencySource([])], holds: holds);

        await sut.ExecuteMaintenanceAsync(MaintenanceTaskType.RetentionEnforcement);
        File.Exists(held).Should().BeTrue("an active hold covers it");

        var released = await holds.ReleaseAsync(hold.HoldId, "Dispute closed", "ops-lead");
        released!.IsActive.Should().BeFalse();
        await sut.ExecuteMaintenanceAsync(MaintenanceTaskType.RetentionEnforcement);

        File.Exists(held).Should().BeFalse();
        var register = await holds.ReadAsync();
        register.Revision.Should().Be(2);
        register.Holds.Should().ContainSingle(h => h.HoldId == hold.HoldId && h.ReleaseReason == "Dispute closed" && h.PlacedBy == "ops-lead");
    }

    [Fact]
    public async Task PreservationHold_OutsideItsScope_DoesNotBlock()
    {
        var holds = new FileMarketDataPreservationHoldStore(_storageRoot);
        await holds.PlaceAsync(new MarketDataPreservationHoldRequest("Q4 audit", ["NVDA"], new DateOnly(2024, 10, 1), new DateOnly(2024, 12, 31)), "auditor");
        var assessor = CreateAssessor([new FixedDependencySource([])], holds);
        var basis = await assessor.CaptureBasisAsync();

        assessor.Assess(new FileInfo(WriteExpiredPartition("NVDA", "Trade", OldDay)), basis).Decision
            .Should().Be(MarketDataDispositionDecision.Eligible, "January is outside the Q4 hold");
        assessor.Assess(new FileInfo(WriteExpiredPartition("NVDA", "Trade", new DateOnly(2024, 11, 5))), basis).Decision
            .Should().Be(MarketDataDispositionDecision.BlockedByPreservationHold);
    }

    [Fact]
    public async Task HoldRegister_WithAnUnsupportedSchemaOrABrokenHash_BlocksEverything()
    {
        // Fixture I: an unsupported retained schema is refused, never reinterpreted.
        var holds = new FileMarketDataPreservationHoldStore(_storageRoot);
        await holds.PlaceAsync(new MarketDataPreservationHoldRequest("Keep", ["SPY"]), "ops");
        var file = new FileInfo(WriteExpiredPartition("QQQ", "Trade", OldDay));
        var assessor = CreateAssessor([new FixedDependencySource([])], holds);

        var json = await File.ReadAllTextAsync(holds.RegisterPath);
        await File.WriteAllTextAsync(holds.RegisterPath, json.Replace("\"schemaVersion\":1", "\"schemaVersion\":2", StringComparison.Ordinal));
        var futureSchema = assessor.Assess(file, await assessor.CaptureBasisAsync());
        futureSchema.Decision.Should().Be(MarketDataDispositionDecision.BlockedByUnreadableHoldRegister);
        futureSchema.Explanation.Should().Contain("schema version 2");

        await File.WriteAllTextAsync(holds.RegisterPath, json.Replace("\"SPY\"", "\"QQQ\"", StringComparison.Ordinal));
        assessor.Assess(file, await assessor.CaptureBasisAsync()).Decision
            .Should().Be(MarketDataDispositionDecision.BlockedByUnreadableHoldRegister, "an edited register fails its content hash");
    }

    [Fact]
    public async Task Assessment_BlocksFilesWhoseScopeCannotBeIdentified()
    {
        var unidentified = Path.Combine(_storageRoot, "SPY", "Trade", "not-a-date.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(unidentified)!);
        await File.WriteAllTextAsync(unidentified, "{}\n");
        var assessor = CreateAssessor([new FixedDependencySource([])], new FixedHoldStore());

        assessor.Assess(new FileInfo(unidentified), await assessor.CaptureBasisAsync()).Decision
            .Should().Be(MarketDataDispositionDecision.BlockedByUnidentifiedScope);
    }

    [Fact]
    public async Task Preview_IsReadOnly_AndLabelsAWhatIfPeriodAsNotHostPolicy()
    {
        // Fixture H: a locally chosen period stays explicitly unattested.
        var spy = WriteExpiredPartition("SPY", "Trade", OldDay);
        var aapl = WriteExpiredPartition("AAPL", "Trade", OldDay);
        var fresh = WriteExpiredPartition("AAPL", "Trade", new DateOnly(2026, 12, 1), daysOld: 1);
        var before = Directory.EnumerateFiles(_storageRoot, "*", SearchOption.AllDirectories).Select(path => (path, File.GetLastWriteTimeUtc(path))).ToArray();
        var assessor = CreateAssessor(
            [new FixedDependencySource([new MarketDataDependency("strategy-run:r1", "RetainedBacktest", "reads SPY", ["SPY"], null, null)])],
            new FixedHoldStore());
        var policy = StorageLifecycleEndpoints.ResolvePolicy(new StorageOptions { RootPath = _storageRoot }, whatIfDays: 30);

        var preview = await assessor.PreviewAsync(policy);

        policy.Authority.Should().Be(MarketDataRetentionPolicyAuthority.OperatorWhatIf);
        policy.IsHostAttested.Should().BeFalse();
        preview.Limitations.Should().Contain(line => line.Contains("not host-attested", StringComparison.Ordinal));
        preview.CandidateCount.Should().Be(2, "the one-day-old file is inside retention");
        preview.EligibleCount.Should().Be(1);
        preview.Items.Should().ContainSingle(item => item.RelativePath == "SPY/Trade/2024-01-02.jsonl" && item.Decision == MarketDataDispositionDecision.BlockedByRetainedDependency);
        preview.DependencyCoverageComplete.Should().BeTrue();
        Directory.EnumerateFiles(_storageRoot, "*", SearchOption.AllDirectories).Select(path => (path, File.GetLastWriteTimeUtc(path)))
            .Should().BeEquivalentTo(before, "a preview changes nothing");
        new[] { spy, aapl, fresh }.Should().OnlyContain(path => File.Exists(path));
    }

    [Fact]
    public void PreviewPolicy_WithoutConfiguration_IsLabelledAsTheImplicitFallback()
    {
        var unconfigured = StorageLifecycleEndpoints.ResolvePolicy(new StorageOptions { RootPath = _storageRoot }, whatIfDays: null);
        var configured = StorageLifecycleEndpoints.ResolvePolicy(new StorageOptions { RootPath = _storageRoot, RetentionDays = 90 }, whatIfDays: null);

        unconfigured.Authority.Should().Be(MarketDataRetentionPolicyAuthority.ImplicitDefault);
        unconfigured.IsHostAttested.Should().BeFalse();
        configured.RetentionDays.Should().Be(90);
        configured.Authority.Should().Be(MarketDataRetentionPolicyAuthority.HostConfiguration);
        configured.IsHostAttested.Should().BeTrue();
    }

    [Fact]
    public async Task BasisFingerprint_ChangesWhenAHoldOrDependentAppears()
    {
        var holds = new FileMarketDataPreservationHoldStore(_storageRoot);
        var dependencies = new List<MarketDataDependency>();
        var assessor = CreateAssessor([new FixedDependencySource(dependencies)], holds);

        var first = (await assessor.CaptureBasisAsync()).Fingerprint;
        await holds.PlaceAsync(new MarketDataPreservationHoldRequest("Hold"), "ops");
        var second = (await assessor.CaptureBasisAsync()).Fingerprint;
        dependencies.Add(new MarketDataDependency("d1", "RetainedBacktest", "x", ["SPY"], OldDay, OldDay));
        var third = (await assessor.CaptureBasisAsync()).Fingerprint;

        new[] { first, second, third }.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void BacktestDependency_UsesRequestedSymbols_ThenTheReadUniverse_ThenEverything()
    {
        var from = new DateOnly(2024, 3, 1);
        var to = new DateOnly(2024, 3, 31);

        var requested = RetainedBacktestMarketDataDependencySource.ToDependency(CompletedBacktest("r1", from, to, "spy", "qqq"))!;
        requested.Symbols.Should().Equal("QQQ", "SPY");
        requested.From.Should().Be(from);
        requested.To.Should().Be(to);

        var universe = RetainedBacktestMarketDataDependencySource.ToDependency(CompletedBacktest("r2", from, to, requestSymbols: null, universe: ["IWM"]))!;
        universe.Symbols.Should().Equal("IWM");

        var everything = RetainedBacktestMarketDataDependencySource.ToDependency(CompletedBacktest("r3", from, to, requestSymbols: null, universe: []))!;
        everything.Symbols.Should().BeNull();
    }

    [Fact]
    public void BacktestDependency_InFlightRunCoversEverything_EndedRunWithoutResultIsNotADependent()
    {
        var running = new StrategyRunEntry("r-live", "s", "Momentum", RunType.Backtest, DateTimeOffset.UtcNow, null, null);
        var failed = running with { RunId = "r-failed", EndedAt = DateTimeOffset.UtcNow, TerminalStatus = StrategyRunStatus.Failed };

        var inFlight = RetainedBacktestMarketDataDependencySource.ToDependency(running)!;
        inFlight.Symbols.Should().BeNull();
        inFlight.From.Should().BeNull();
        inFlight.To.Should().BeNull();
        RetainedBacktestMarketDataDependencySource.ToDependency(failed).Should().BeNull();
    }

    [Fact]
    public async Task EndToEnd_DiscoverPreviewHoldSweepAndReceipt()
    {
        // Synthetic lifecycle: dataset -> retained backtest -> preview -> hold -> sweep -> receipts.
        var spyDay1 = WriteExpiredPartition("SPY", "Bar", new DateOnly(2024, 2, 1));
        var spyDay2 = WriteExpiredPartition("SPY", "Bar", new DateOnly(2024, 2, 2));
        var gld = WriteExpiredPartition("GLD", "Bar", new DateOnly(2024, 2, 1));
        var tlt = WriteExpiredPartition("TLT", "Bar", new DateOnly(2024, 2, 1));
        var runs = new StrategyRunStore();
        await runs.RecordRunAsync(CompletedBacktest("run-feb", new DateOnly(2024, 2, 1), new DateOnly(2024, 2, 1), "SPY"));
        var holds = new FileMarketDataPreservationHoldStore(_storageRoot);
        await holds.PlaceAsync(new MarketDataPreservationHoldRequest("Vendor price challenge", ["GLD"]), "controller");
        var sources = new IMarketDataDependencySource[] { new RetainedBacktestMarketDataDependencySource(runs) };
        var assessor = CreateAssessor(sources, holds);

        var preview = await assessor.PreviewAsync(new MarketDataRetentionPolicyBasis(30, MarketDataRetentionPolicyAuthority.HostConfiguration, "test"));
        preview.Items.ToDictionary(static item => item.RelativePath, static item => item.Decision).Should().BeEquivalentTo(new Dictionary<string, MarketDataDispositionDecision>
        {
            ["GLD/Bar/2024-02-01.jsonl"] = MarketDataDispositionDecision.BlockedByPreservationHold,
            ["SPY/Bar/2024-02-01.jsonl"] = MarketDataDispositionDecision.BlockedByRetainedDependency,
            ["SPY/Bar/2024-02-02.jsonl"] = MarketDataDispositionDecision.Eligible,
            ["TLT/Bar/2024-02-01.jsonl"] = MarketDataDispositionDecision.Eligible,
        });

        var sut = CreateSweep(retentionDays: 30, sources: sources, holds: holds);
        await sut.ExecuteMaintenanceAsync(MaintenanceTaskType.RetentionEnforcement);

        File.Exists(spyDay1).Should().BeTrue();
        File.Exists(gld).Should().BeTrue();
        File.Exists(spyDay2).Should().BeFalse();
        File.Exists(tlt).Should().BeFalse();
        var outcome = (await new MarketDataDispositionReceiptLog(_storageRoot).ReadAllAsync()).Last();
        outcome.PreservedCount.Should().Be(2);
        outcome.BasisFingerprint.Should().Be(preview.BasisFingerprint, "nothing changed between the preview and the sweep");
        outcome.Files.Where(static entry => entry.Outcome == "Deleted").Select(static entry => entry.RelativePath)
            .Should().BeEquivalentTo("SPY/Bar/2024-02-02.jsonl", "TLT/Bar/2024-02-01.jsonl");
    }

    [Fact]
    public async Task PublisherDuringFinalScan_PreservesBytesAndRecordsTheRace()
    {
        var file = WriteExpiredPartition("SPY", "Trade", OldDay);
        var holds = new FileMarketDataPreservationHoldStore(_storageRoot);
        var source = new SequencedDependencySource([], [], onScan: scan =>
        {
            // Holds for this scan were already captured. A second read of the source's
            // dependencies alone cannot detect this publication.
            if (scan == 3)
                holds.PlaceAsync(new MarketDataPreservationHoldRequest("Pending review", ["SPY"]), "controller")
                    .GetAwaiter().GetResult();
        });
        var execution = await CreateSweep(30, [source], holds).ExecuteMaintenanceAsync(MaintenanceTaskType.RetentionEnforcement);

        execution.Result!.FilesProcessed.Should().Be(0);
        File.Exists(file).Should().BeTrue();
        var outcome = (await new MarketDataDispositionReceiptLog(_storageRoot).ReadAllAsync()).Last();
        outcome.Files.Single().Outcome.Should().Be("Skipped");
        outcome.Files.Single().Detail.Should().Contain("publisher");
    }

    [Fact]
    public async Task CapacityAssessment_CountsProtectedBytesAndSidecarsOutsideTheAgeWindow()
    {
        var held = WriteExpiredPartition("GLD", "Trade", OldDay, "123.4501", daysOld: 1);
        File.WriteAllText(held + ".sha256", new string('a', 64));
        var available = WriteExpiredPartition("SPY", "Trade", OldDay, "1111", daysOld: 1);
        var holds = new FileMarketDataPreservationHoldStore(_storageRoot);
        await holds.PlaceAsync(new MarketDataPreservationHoldRequest("Investigation", ["GLD"]), "reviewer");
        var options = new StorageOptions { RootPath = _storageRoot, MaxTotalBytes = 10 };
        var assessor = new MarketDataDispositionAssessor(options, holds, [new FixedDependencySource([])]);

        var preview = await assessor.PreviewAsync(new(30, MarketDataRetentionPolicyAuthority.OperatorWhatIf, "Local preview"));

        preview.CandidateCount.Should().Be(0);
        preview.Capacity.Should().Be(new RetentionCapacityAssessment(10, 76, 72, 66, 62));
        preview.Limitations.Should().Contain(text => text.Contains("over budget"));
        File.Exists(available).Should().BeTrue();
        File.Exists(MarketDataLifecyclePaths.DispositionReceiptsPath(_storageRoot)).Should().BeFalse();
    }

    [Theory]
    [InlineData(FileNamingConvention.ByType, "SPY/Trade/2024-01-02.jsonl")]
    [InlineData(FileNamingConvention.BySymbol, "Trade/SPY/2024-01-02.jsonl")]
    [InlineData(FileNamingConvention.BySymbol, "BAR/Trade/2024-01-02.jsonl")]
    [InlineData(FileNamingConvention.BySymbol, "SPY/Trade/2024-01.jsonl")]
    [InlineData(FileNamingConvention.BySymbol, "SPY/Trade/2024-01-02-revision.jsonl")]
    [InlineData(FileNamingConvention.ByDate, "2024-01/SPY/Trade.jsonl")]
    [InlineData(FileNamingConvention.Flat, "SPY_Trade_2024-01.jsonl")]
    public async Task EarlierLayout_MustNotNarrowTheFinancialScope(FileNamingConvention naming, string relative)
    {
        var path = Path.Combine(_storageRoot, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "123.4501");
        var options = new StorageOptions { RootPath = _storageRoot, NamingConvention = naming };
        var assessor = new MarketDataDispositionAssessor(options, new FixedHoldStore(), [new FixedDependencySource([])]);
        var item = await assessor.RevalidateAsync(new FileInfo(path));
        item.Decision.Should().Be(MarketDataDispositionDecision.BlockedByUnidentifiedScope);
        item.Scope.IsIdentified.Should().BeFalse();
    }

    [Fact]
    public void MonthlyPartition_BindsTheFullObservationPeriod()
    {
        var options = new StorageOptions { RootPath = _storageRoot, DatePartition = DatePartition.Monthly };
        var path = Path.Combine(_storageRoot, "SPY", "Trade", "2024-02.jsonl.gz");
        var scope = MarketDataPartitionScope.FromPath(options, new JsonlStoragePolicy(options), path);
        scope.PeriodStart.Should().Be(new DateOnly(2024, 2, 1));
        scope.PeriodEnd.Should().Be(new DateOnly(2024, 2, 29));
    }

    [Fact]
    public async Task RelativeHostRoot_IdentifiesTheActualSymbolAndBlocksExtraLayoutSegments()
    {
        var file = WriteExpiredPartition("Trade", "SPY", OldDay);
        var options = new StorageOptions
        {
            RootPath = Path.GetRelativePath(Environment.CurrentDirectory, _storageRoot),
            NamingConvention = FileNamingConvention.ByType
        };
        var holds = new FileMarketDataPreservationHoldStore(_storageRoot);
        await holds.PlaceAsync(new MarketDataPreservationHoldRequest("Pricing challenge", ["SPY"]), "ops");
        var assessor = new MarketDataDispositionAssessor(options, holds, [new FixedDependencySource([])]);

        var decision = await assessor.RevalidateAsync(new FileInfo(file));
        decision.Scope.Symbol.Should().Be("SPY");
        decision.Decision.Should().Be(MarketDataDispositionDecision.BlockedByPreservationHold);
        var ambiguous = WriteExpiredPartition("older/Trade", "NVDA", OldDay);
        (await assessor.RevalidateAsync(new FileInfo(ambiguous))).Scope.IsIdentified.Should().BeFalse();
    }

    [Fact]
    public async Task BuilderEvidenceAppearingAfterStartup_RequiresItsMissingAuthority()
    {
        var file = new FileInfo(WriteExpiredPartition("SPY", "Trade", OldDay));
        var assessor = CreateAssessor([new FixedDependencySource([])], new FixedHoldStore());
        (await assessor.RevalidateAsync(file)).Decision.Should().Be(MarketDataDispositionDecision.Eligible);
        Directory.CreateDirectory(Path.Combine(_storageRoot, "strategies", "builder-research"));
        var blocked = await assessor.RevalidateAsync(file);
        blocked.Decision.Should().Be(MarketDataDispositionDecision.BlockedByIncompleteCoverage);
        blocked.Explanation.Should().Contain("strategy-builder-research");
    }

    [Fact]
    public async Task HostCoverage_RequiresTheSameDurableStrategyHistoryAndRoot()
    {
        var options = new StorageOptions { RootPath = _storageRoot };
        var journal = new FileOperationalCaseHistoryStore(_storageRoot);
        var other = new FileOperationalCaseHistoryStore(Path.Combine(_tempRoot, "other"));
        foreach (var source in new[]
        {
            new RetainedBacktestMarketDataDependencySource(new StrategyRunStore(other), options, other),
            new RetainedBacktestMarketDataDependencySource(new StrategyRunStore(), options, journal),
            new RetainedBacktestMarketDataDependencySource(new StrategyRunStore(other), options, journal)
        })
            (await source.ScanAsync()).Status.Should().Be(MarketDataDependencyCoverageStatus.Unavailable);
        var matched = new RetainedBacktestMarketDataDependencySource(new StrategyRunStore(journal), options, journal);
        (await matched.ScanAsync()).Status.Should().Be(MarketDataDependencyCoverageStatus.Complete);
    }

    [Fact]
    public async Task LegacyConstruction_WithoutAnAssessor_RefusesAgeOnlyDeletion()
    {
        var file = WriteExpiredPartition("SPY", "Trade", OldDay);
        var service = new ScheduledArchiveMaintenanceService(
            NullLogger<ScheduledArchiveMaintenanceService>.Instance,
            new ArchiveMaintenanceScheduleManager(NullLogger<ArchiveMaintenanceScheduleManager>.Instance, Path.Combine(_tempRoot, "manager-legacy")),
            Substitute.For<IFileMaintenanceService>(),
            Substitute.For<ITierMigrationService>(),
            new StorageOptions { RootPath = _storageRoot, RetentionDays = 30 });
        _services.Add(service);

        var execution = await service.ExecuteMaintenanceAsync(MaintenanceTaskType.RetentionEnforcement);

        execution.Result!.Success.Should().BeFalse();
        execution.Result.Summary.Should().Contain("without host dependency");
        File.Exists(file).Should().BeTrue();
        File.Exists(MarketDataLifecyclePaths.DispositionReceiptsPath(_storageRoot)).Should().BeFalse();
    }

    private ScheduledArchiveMaintenanceService CreateSweep(
        int retentionDays,
        IReadOnlyList<IMarketDataDependencySource> sources,
        IMarketDataPreservationHoldStore? holds = null)
    {
        var options = new StorageOptions { RootPath = _storageRoot, RetentionDays = retentionDays };
        var service = new ScheduledArchiveMaintenanceService(
            NullLogger<ScheduledArchiveMaintenanceService>.Instance,
            new ArchiveMaintenanceScheduleManager(NullLogger<ArchiveMaintenanceScheduleManager>.Instance, Path.Combine(_tempRoot, $"manager-{Guid.NewGuid():N}")),
            Substitute.For<IFileMaintenanceService>(),
            Substitute.For<ITierMigrationService>(),
            options,
            new MarketDataDispositionAssessor(options, holds ?? new FileMarketDataPreservationHoldStore(_storageRoot), sources));
        _services.Add(service);
        return service;
    }

    private MarketDataDispositionAssessor CreateAssessor(IReadOnlyList<IMarketDataDependencySource> sources, IMarketDataPreservationHoldStore holds) =>
        new(new StorageOptions { RootPath = _storageRoot }, holds, sources);

    private string WriteExpiredPartition(string symbol, string eventType, DateOnly day, string? content = null, int daysOld = 400)
    {
        var path = Path.Combine(_storageRoot, symbol, eventType, $"{day:yyyy-MM-dd}.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content ?? $"{{\"symbol\":\"{symbol}\",\"price\":101.25,\"day\":\"{day:yyyy-MM-dd}\"}}\n");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-daysOld));
        return path;
    }

    private static StrategyRunEntry CompletedBacktest(string runId, DateOnly from, DateOnly to, params string[] requestSymbols) =>
        CompletedBacktest(runId, from, to, requestSymbols, universe: requestSymbols);

    private static StrategyRunEntry CompletedBacktest(string runId, DateOnly from, DateOnly to, string[]? requestSymbols, string[] universe)
    {
        var result = new BacktestResult(
            new BacktestRequest(from, to, requestSymbols),
            new HashSet<string>(universe, StringComparer.OrdinalIgnoreCase),
            [], [], [], null!, null!, TimeSpan.Zero, 0);
        return new StrategyRunEntry(runId, "strategy-1", "Synthetic momentum", RunType.Backtest,
            new DateTimeOffset(2024, 6, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2024, 6, 1, 0, 5, 0, TimeSpan.Zero), result,
            TerminalStatus: StrategyRunStatus.Completed);
    }

    private static async IAsyncEnumerable<StrategyRunEntry> ThrowingRuns()
    {
        await Task.Yield();
        throw new InvalidDataException("Strategy run history sequence 7 has an unsupported snapshot schema.");
#pragma warning disable CS0162 // Unreachable: the iterator needs a yield to be an iterator.
        yield break;
#pragma warning restore CS0162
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
        IReadOnlyList<MarketDataDependency> later,
        Action<int>? onScan = null) : IMarketDataDependencySource
    {
        private int _scans;

        public string Name => "sequenced";

        public Task<MarketDataDependencyScan> ScanAsync(CancellationToken ct = default)
        {
            var scan = Interlocked.Increment(ref _scans);
            onScan?.Invoke(scan);
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new MarketDataDependencyScan(Name, MarketDataDependencyCoverageStatus.Complete, scan == 1 ? first : later));
        }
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
