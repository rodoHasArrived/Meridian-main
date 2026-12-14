using FluentAssertions;
using Meridian.Storage;
using Meridian.Storage.Services;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Storage;

public sealed class LifecyclePolicyEngineTests : IDisposable
{
    private readonly string _tempDir;
    private readonly StorageOptions _options;
    private readonly ITierMigrationService _tierMigrationMock;
    private readonly IFileMaintenanceService _maintenanceMock;
    private readonly ILogger<LifecyclePolicyEngine> _loggerMock;
    private readonly LifecyclePolicyEngine _engine;

    public LifecyclePolicyEngineTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"mdc_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);

        _options = new StorageOptions
        {
            RootPath = _tempDir,
            Policies = new Dictionary<string, StoragePolicyConfig>
            {
                ["Trade"] = new StoragePolicyConfig
                {
                    Classification = DataClassification.Standard,
                    HotTierDays = 7,
                    WarmTierDays = 30,
                    ColdTierDays = 90
                },
                ["HistoricalBar"] = new StoragePolicyConfig
                {
                    Classification = DataClassification.Critical,
                    HotTierDays = 7,
                    WarmTierDays = 90,
                    ColdTierDays = 365,
                    ArchiveTier = "perpetual"
                }
            }
        };

        _tierMigrationMock = Substitute.For<ITierMigrationService>();
        _maintenanceMock = Substitute.For<IFileMaintenanceService>();
        _loggerMock = Substitute.For<ILogger<LifecyclePolicyEngine>>();

        _engine = new LifecyclePolicyEngine(
            _options,
            _tierMigrationMock,
            _maintenanceMock,
            _loggerMock);
    }

    public void Dispose()
    {
        try
        { Directory.Delete(_tempDir, recursive: true); }
        catch { /* Best effort cleanup */ }
    }

    [Fact]
    public void ResolvePolicy_ShouldReturnMatchingPolicy()
    {
        var policy = _engine.ResolvePolicy(Path.Combine(_tempDir, "AAPL", "Trade", "2024-01-15.jsonl"));

        policy.HotTierDays.Should().Be(7);
        policy.WarmTierDays.Should().Be(30);
    }

    [Fact]
    public void ResolvePolicy_ShouldReturnDefaultForUnknownPath()
    {
        var policy = _engine.ResolvePolicy(Path.Combine(_tempDir, "unknown", "data.jsonl"));

        policy.Classification.Should().Be(DataClassification.Standard);
        policy.HotTierDays.Should().Be(7);
    }

    [Fact]
    public async Task EvaluateAsync_ShouldIdentifyMigrationActions()
    {
        // Create a "hot" file that's old enough to migrate to warm
        var tradeDir = Path.Combine(_tempDir, "AAPL", "Trade");
        Directory.CreateDirectory(tradeDir);
        var oldFile = Path.Combine(tradeDir, "2024-01-01.jsonl");
        await File.WriteAllTextAsync(oldFile, "{\"test\":true}");
        File.SetLastWriteTimeUtc(oldFile, DateTime.UtcNow.AddDays(-15));

        var result = await _engine.EvaluateAsync();

        result.FilesEvaluated.Should().BeGreaterThan(0);
        result.Actions.Should().Contain(a => a.ActionType == LifecycleActionType.TierMigration);
    }

    [Fact]
    public async Task EvaluateAsync_ShouldNotDeleteCriticalData()
    {
        // Create a critical data file that's very old
        var barDir = Path.Combine(_tempDir, "SPY", "HistoricalBar");
        Directory.CreateDirectory(barDir);
        var oldFile = Path.Combine(barDir, "2020-01-01.jsonl");
        await File.WriteAllTextAsync(oldFile, "{\"test\":true}");
        File.SetLastWriteTimeUtc(oldFile, DateTime.UtcNow.AddDays(-1000));

        var result = await _engine.EvaluateAsync();

        // Critical data should never be marked for deletion
        result.Actions.Should().NotContain(a =>
            a.FilePath == oldFile && a.ActionType == LifecycleActionType.Delete);
    }

    [Fact]
    public async Task EvaluateAsync_ShouldReturnEmptyForNonExistentDirectory()
    {
        var engine = new LifecyclePolicyEngine(
            new StorageOptions { RootPath = "/nonexistent" },
            _tierMigrationMock,
            _maintenanceMock,
            _loggerMock);

        var result = await engine.EvaluateAsync();

        result.FilesEvaluated.Should().Be(0);
        result.Actions.Should().BeEmpty();
    }

    [Fact]
    public async Task ExecuteAsync_DryRun_ShouldNotModifyFiles()
    {
        var actions = new List<LifecycleAction>
        {
            new(
                FilePath: Path.Combine(_tempDir, "test.jsonl"),
                ActionType: LifecycleActionType.TierMigration,
                CurrentTier: StorageTier.Hot,
                TargetTier: StorageTier.Warm,
                Reason: "test",
                EstimatedSizeBytes: 1000)
        };

        var result = await _engine.ExecuteAsync(actions, dryRun: true);

        result.DryRun.Should().BeTrue();
        result.ActionsExecuted.Should().Be(1);
        _ = _tierMigrationMock.DidNotReceive().MigrateAsync(Arg.Any<string>(), Arg.Any<StorageTier>(), Arg.Any<MigrationOptions>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(LifecycleActionType.TierMigration)]
    [InlineData(LifecycleActionType.Archive)]
    public async Task ExecuteAsync_MigrationThatReportsFailure_IsCountedAsFailedNotExecuted(LifecycleActionType actionType)
    {
        // MigrateAsync reports per-file failures in its result instead of throwing. Counting such a
        // result as executed told operators the data had moved when the source was still in place.
        _tierMigrationMock.MigrateAsync(Arg.Any<string>(), Arg.Any<StorageTier>(), Arg.Any<MigrationOptions>(), Arg.Any<CancellationToken>())
            .Returns(new MigrationResult(
                Success: false, FilesProcessed: 0, FilesFailed: 1, BytesProcessed: 0, BytesSaved: 0,
                Duration: TimeSpan.Zero, Errors: ["test.jsonl: Refusing to migrate and delete a file that is open for writing"]));
        var actions = new List<LifecycleAction>
        {
            new(
                FilePath: Path.Combine(_tempDir, "test.jsonl"),
                ActionType: actionType,
                CurrentTier: StorageTier.Hot,
                TargetTier: StorageTier.Cold,
                Reason: "test",
                EstimatedSizeBytes: 1000)
        };

        var result = await _engine.ExecuteAsync(actions, dryRun: false);

        result.ActionsExecuted.Should().Be(0);
        result.ActionsFailed.Should().Be(1);
        result.BytesMigrated.Should().Be(0);
        result.Errors.Should().ContainSingle(error => error.Contains("open for writing"));
    }

    [Fact]
    public async Task ExecuteAsync_SuccessfulMigration_IsCountedAsExecuted()
    {
        _tierMigrationMock.MigrateAsync(Arg.Any<string>(), Arg.Any<StorageTier>(), Arg.Any<MigrationOptions>(), Arg.Any<CancellationToken>())
            .Returns(new MigrationResult(true, 1, 0, 1000, 0, TimeSpan.Zero, []));
        var actions = new List<LifecycleAction>
        {
            new(Path.Combine(_tempDir, "test.jsonl"), LifecycleActionType.TierMigration, StorageTier.Hot, StorageTier.Warm, "test", 1000)
        };

        var result = await _engine.ExecuteAsync(actions, dryRun: false);

        result.ActionsExecuted.Should().Be(1);
        result.ActionsFailed.Should().Be(0);
        result.BytesMigrated.Should().Be(1000);
    }

    [Fact]
    public async Task ExecuteAsync_Delete_IsRefused_AndKeepsTheFile()
    {
        var filePath = Path.Combine(_tempDir, "to_delete.jsonl");
        await File.WriteAllTextAsync(filePath, "test data");

        var actions = new List<LifecycleAction>
        {
            new(
                FilePath: filePath,
                ActionType: LifecycleActionType.Delete,
                CurrentTier: StorageTier.Hot,
                TargetTier: null,
                Reason: "expired",
                EstimatedSizeBytes: 100)
        };

        var result = await _engine.ExecuteAsync(actions, dryRun: false);

        // The engine cannot see preservation holds or retained dependents, so disposal runs only
        // through the guarded RetentionEnforcement sweep.
        result.ActionsExecuted.Should().Be(0);
        result.ActionsFailed.Should().Be(1);
        result.BytesDeleted.Should().Be(0);
        result.Errors.Should().ContainSingle(error => error.Contains(LifecyclePolicyEngine.DeleteRefusal, StringComparison.Ordinal));
        File.Exists(filePath).Should().BeTrue();
    }

    [Fact]
    public void GetTierStatistics_ShouldReturnEmptyForNewEngine()
    {
        var stats = _engine.GetTierStatistics();

        stats.Should().BeEmpty();
    }
}
