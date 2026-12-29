using FluentAssertions;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Operations;
using Meridian.Storage;
using Meridian.Storage.Lifecycle;
using Meridian.Storage.Operations;
using Meridian.Strategies.Models;
using Meridian.Strategies.Storage;
using Meridian.Tests.Infrastructure;
using Meridian.Ui.Shared.Services;
using Xunit;

namespace Meridian.Tests.Storage.Lifecycle;

public sealed class MarketDataEvidenceContinuityTests : TempDirectoryTestBase
{
    private static readonly DateOnly Day = new(2024, 1, 2);
    private static readonly MarketDataRetentionPolicyBasis Policy =
        new(30, MarketDataRetentionPolicyAuthority.HostConfiguration, "Synthetic host");
    private readonly StorageOptions _options;
    private readonly string _trade;

    public MarketDataEvidenceContinuityTests()
    {
        _options = new StorageOptions { RootPath = TestDataRoot };
        _trade = CreateTestFile(Path.Combine("SPY", "Trade", "2024-01-02.jsonl"), "{\"symbol\":\"SPY\",\"price\":101.250001}\n");
        File.SetLastWriteTimeUtc(_trade, new DateTime(2024, 1, 2, 15, 30, 0, DateTimeKind.Utc));
    }

    [Fact]
    public async Task PreviewOfFreshRoot_CreatesNoRegistersOrCheckpoints()
    {
        var preview = await Restart().PreviewAsync(Policy);

        preview.DependencyCoverageComplete.Should().BeTrue();
        preview.Items.Single().Decision.Should().Be(MarketDataDispositionDecision.Eligible);
        Directory.EnumerateFiles(TestDataRoot, "*", SearchOption.AllDirectories).Should().Equal(_trade);
        Directory.Exists(Path.Combine(TestDataRoot, "operations")).Should().BeFalse();
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("rollback")]
    [InlineData("corrupt-checkpoint")]
    public async Task HoldEvidenceLoss_BlocksDisposalAndCannotBeOverwritten(string failure)
    {
        var holds = new FileMarketDataPreservationHoldStore(TestDataRoot);
        await holds.PlaceAsync(new("Unrelated", ["QQQ"]), "operator");
        var old = await File.ReadAllBytesAsync(holds.RegisterPath);
        await holds.PlaceAsync(new("Retain SPY", ["SPY"]), "operator");
        var pin = Path.Combine(TestDataRoot, MarketDataEvidenceContinuity.Holds);
        if (failure == "missing")
            Directory.Delete(Path.GetDirectoryName(holds.RegisterPath)!, recursive: true);
        else if (failure == "rollback")
            await File.WriteAllBytesAsync(holds.RegisterPath, old);
        else
            await File.WriteAllTextAsync(pin, "truncated");
        var retained = await File.ReadAllBytesAsync(pin);

        var preview = await Restart().PreviewAsync(Policy);

        preview.Items.Single().Decision.Should().Be(MarketDataDispositionDecision.BlockedByUnreadableHoldRegister);
        preview.HoldRegisterProblem.Should().Contain("continuity");
        var reopened = new FileMarketDataPreservationHoldStore(TestDataRoot);
        await FluentActions.Awaiting(() => reopened.PlaceAsync(new("New", ["GLD"]), "operator"))
            .Should().ThrowAsync<InvalidDataException>();
        (await File.ReadAllBytesAsync(pin)).Should().Equal(retained);
    }

    [Fact]
    public async Task MissingOneOfTwoManifests_PreservesRemainingReferencesAndRefusesNewSealUntilRestored()
    {
        var sets = new FileResearchWorkingSetStore(_options);
        var original = await sets.SealAsync(new("Original", ["SPY"], Day, Day), "researcher");
        var surviving = await sets.SealAsync(new("Second", ["SPY"], Day, Day), "researcher");
        var path = Path.Combine(FileResearchWorkingSetStore.DirectoryFor(TestDataRoot), $"{original.WorkingSetId}.json");
        var saved = await File.ReadAllBytesAsync(path);
        File.Delete(path);

        var preview = await Restart().PreviewAsync(Policy);

        preview.Items.Single().Decision.Should().Be(MarketDataDispositionDecision.BlockedByIncompleteCoverage);
        preview.Items.Single().BlockingReferences.Should().ContainSingle().Which.Should().Contain(surviving.WorkingSetId);
        await FluentActions.Awaiting(() => sets.SealAsync(new("New", ["SPY"], Day, Day), "researcher"))
            .Should().ThrowAsync<InvalidDataException>();
        await File.WriteAllBytesAsync(path, saved);
        var restored = await Restart().PreviewAsync(Policy);
        restored.DependencyCoverageComplete.Should().BeTrue();
        restored.Items.Single().BlockingReferences.Should().HaveCount(2);
    }

    [Fact]
    public async Task RollbackToAnEarlierValidManifest_DoesNotRestoreCoverage()
    {
        var sets = new FileResearchWorkingSetStore(_options);
        var original = await sets.SealAsync(new("Original", ["SPY"], Day, Day), "researcher");
        var path = Path.Combine(FileResearchWorkingSetStore.DirectoryFor(TestDataRoot), $"{original.WorkingSetId}.json");
        var saved = await File.ReadAllBytesAsync(path);
        await sets.RetireAsync(original.WorkingSetId, "Finished", "reviewer");
        (await Restart().PreviewAsync(Policy)).EligibleCount.Should().Be(1);
        await File.WriteAllBytesAsync(path, saved);

        (await Restart().PreviewAsync(Policy)).DependencyCoverageComplete.Should().BeFalse();
        await Assert.ThrowsAsync<InvalidDataException>(() => sets.GetAsync(original.WorkingSetId));
        await Assert.ThrowsAsync<InvalidDataException>(() => sets.VerifyAsync(original.WorkingSetId));
        var replay = await FileResearchWorkingSetStore.CheckReplayAsync(TestDataRoot, original.WorkingSetId, ["SPY"], Day, Day);
        replay.Permitted.Should().BeFalse();
        replay.Reason.Should().Contain("continuity");
    }

    [Fact]
    public async Task ManifestLinkToIdenticalBytes_RefusesAuthoritativeReadsAndReportsTheDamagedMember()
    {
        var sets = new FileResearchWorkingSetStore(_options);
        var original = await sets.SealAsync(new("Original", ["SPY"], Day, Day), "researcher");
        var fileName = $"{original.WorkingSetId}.json";
        var path = Path.Combine(FileResearchWorkingSetStore.DirectoryFor(TestDataRoot), fileName);
        var target = Path.Combine(TestOutputDir, fileName);
        File.Move(path, target);
        File.CreateSymbolicLink(path, target);
        try
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => sets.GetAsync(original.WorkingSetId));
            await Assert.ThrowsAsync<InvalidDataException>(() => sets.VerifyAsync(original.WorkingSetId));
            (await sets.ListAsync()).Problems.Should().ContainSingle().Which.FileName.Should().Be(fileName);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("operations")]
    [InlineData("case-history.jsonl")]
    [InlineData("case-history.jsonl.lock")]
    [InlineData("case-history.jsonl.head")]
    public async Task CaseHistoryLinks_RefuseReadsAndWritesBeforeTakingALock(string name)
    {
        var store = new FileOperationalCaseHistoryStore(TestDataRoot);
        var folder = Path.GetDirectoryName(store.HistoryPath)!;
        var directory = name == "operations";
        var path = directory ? folder : Path.Combine(folder, name);
        var target = Path.Combine(TestOutputDir, "outside");
        if (directory)
        {
            Directory.CreateSymbolicLink(path, TestOutputDir);
        }
        else
        {
            Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(target, "unrelated");
            File.CreateSymbolicLink(path, target);
        }

        try
        {
            var request = new OperationalCaseHistoryAppendRequest
            {
                CaseId = "strategy-run-1",
                CaseType = StrategyRunStore.CaseType,
                HistoryEventId = "started",
                EventType = "Started",
                OccurredAtUtc = new DateTimeOffset(2024, 3, 1, 12, 30, 0, TimeSpan.Zero),
                ActorId = "researcher",
                Reason = "Start run",
                CorrelationId = "synthetic",
                InputHashSha256 = Sha256Digest.ComputeUtf8("synthetic")
            };
            await Assert.ThrowsAsync<InvalidDataException>(() => store.ReadAsync(new OperationalCaseHistoryQuery()).AsTask());
            await Assert.ThrowsAsync<InvalidDataException>(() => store.AppendAsync(request).AsTask());
            (await Restart().PreviewAsync(Policy)).DependencyCoverageComplete.Should().BeFalse();
            File.Exists(Path.Combine(TestDataRoot, ".market-data-evidence.lock")).Should().BeFalse();
            if (directory)
                Directory.EnumerateFileSystemEntries(TestOutputDir).Should().BeEmpty();
            else
                (await File.ReadAllTextAsync(target)).Should().Be("unrelated");
        }
        finally
        {
            if (directory)
                Directory.Delete(path);
            else
                File.Delete(path);
        }
    }

    [Fact]
    public async Task TierIndex_EmptyCacheCannotHideANewSealWhoseDirectoryDisappeared()
    {
        var index = new ResearchWorkingSetSealedPartitions(_options);
        (await index.ReadAsync()).IsComplete.Should().BeTrue();
        await new FileResearchWorkingSetStore(_options).SealAsync(new("Original", ["SPY"], Day, Day), "researcher");
        Directory.Delete(FileResearchWorkingSetStore.DirectoryFor(TestDataRoot), recursive: true);
        (await index.ReadAsync()).IsComplete.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StrategyHistoryLoss_BlocksWarmAndColdReadsEvenWhenTheLocalHeadIsAlsoLost(bool wholeDirectory)
    {
        var history = new FileOperationalCaseHistoryStore(TestDataRoot);
        var writer = new StrategyRunStore(history);
        await writer.RecordRunAsync(Running("first"));
        var journal = await File.ReadAllBytesAsync(history.HistoryPath);
        var head = await File.ReadAllBytesAsync(history.ChainHeadPath);
        await writer.RecordRunAsync(Running("second"));
        var warm = Restart();
        (await warm.PreviewAsync(Policy)).Items.Single().BlockingReferences.Should().HaveCount(2);
        if (wholeDirectory)
        {
            Directory.Delete(Path.GetDirectoryName(history.HistoryPath)!, recursive: true);
        }
        else
        {
            await File.WriteAllBytesAsync(history.HistoryPath, journal);
            await File.WriteAllBytesAsync(history.ChainHeadPath, head);
        }

        foreach (var assessor in new[] { warm, Restart() })
        {
            var preview = await assessor.PreviewAsync(Policy);
            preview.Items.Single().Decision.Should().Be(MarketDataDispositionDecision.BlockedByIncompleteCoverage);
            preview.Coverage.Single(source => source.SourceName == MarketDataDependencyCoverage.StrategyRunHistory)
                .Detail.Should().Contain("continuity");
        }
        if (wholeDirectory)
            Directory.Exists(Path.GetDirectoryName(history.HistoryPath)!).Should().BeFalse();
    }

    [Fact]
    public async Task LegacyRegisters_RemainReadableAndAreCheckpointedByEnforcementOnly()
    {
        await new FileMarketDataPreservationHoldStore(TestDataRoot).PlaceAsync(new("Keep", ["QQQ"]), "reviewer");
        await new FileResearchWorkingSetStore(_options).SealAsync(new("Hold", ["SPY"], Day, Day), "researcher");
        await new StrategyRunStore(new FileOperationalCaseHistoryStore(TestDataRoot)).RecordRunAsync(Running("run"));
        var pins = new[]
        {
            MarketDataEvidenceContinuity.Holds, MarketDataEvidenceContinuity.WorkingSets, MarketDataEvidenceContinuity.StrategyRuns
        }.Select(name => Path.Combine(TestDataRoot, name)).ToArray();
        foreach (var pin in pins)
            File.Delete(pin);

        var lockPath = new FileOperationalCaseHistoryStore(TestDataRoot).HistoryPath + ".lock";
        File.Delete(lockPath);
        (await Restart().PreviewAsync(Policy)).DependencyCoverageComplete.Should().BeTrue();
        File.Exists(lockPath).Should().BeFalse();
        pins.Should().OnlyContain(path => !File.Exists(path));
        await using (var lease = await MarketDataEvidenceLock.EnterAsync(TestDataRoot, CancellationToken.None))
            await MarketDataEvidenceContinuity.EnsureAsync(_options, CancellationToken.None);
        pins.Should().OnlyContain(path => File.Exists(path));
        var checkpointed = await Restart().PreviewAsync(Policy);
        checkpointed.HoldRegisterProblem.Should().BeNull();
        checkpointed.DependencyCoverageComplete.Should().BeTrue();
        checkpointed.Items.Single().BlockingReferences.Should().HaveCount(2);

        Directory.Delete(Path.Combine(TestDataRoot, MarketDataLifecyclePaths.DirectoryName), recursive: true);
        var lost = await Restart().PreviewAsync(Policy);
        lost.HoldRegisterProblem.Should().Contain("continuity");
        lost.DependencyCoverageComplete.Should().BeFalse();
    }

    [Fact]
    public async Task SeparateHoldWriters_PreserveBothUpdatesAndAdvanceEvidenceGeneration()
    {
        var first = new FileMarketDataPreservationHoldStore(TestDataRoot);
        var second = new FileMarketDataPreservationHoldStore(TestDataRoot);
        Guid before;
        await using (var lease = await MarketDataEvidenceLock.EnterAsync(TestDataRoot, CancellationToken.None))
            before = MarketDataEvidenceLock.Revision(lease);

        await Task.WhenAll(first.PlaceAsync(new("Hold A", ["SPY"]), "ops"), second.PlaceAsync(new("Hold B", ["GLD"]), "ops"));

        await using (var lease = await MarketDataEvidenceLock.EnterAsync(TestDataRoot, CancellationToken.None))
            MarketDataEvidenceLock.Revision(lease).Should().NotBe(before);
        var after = await new FileMarketDataPreservationHoldStore(TestDataRoot).ReadAsync();
        after.Revision.Should().Be(2);
        after.ActiveHolds.Should().HaveCount(2);
    }

    private MarketDataDispositionAssessor Restart() =>
        new(_options, new FileMarketDataPreservationHoldStore(TestDataRoot),
        [
            new ResearchWorkingSetMarketDataDependencySource(new FileResearchWorkingSetStore(_options), _options),
            new RetainedBacktestMarketDataDependencySource(new StrategyRunStore(new FileOperationalCaseHistoryStore(TestDataRoot)))
        ]);

    private static StrategyRunEntry Running(string id) =>
        new(id, "strategy-id", "Synthetic strategy", RunType.Backtest,
            new DateTimeOffset(2024, 3, 1, 12, 30, 0, TimeSpan.Zero), null, null);
}
