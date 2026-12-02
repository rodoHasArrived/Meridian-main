using FluentAssertions;
using Meridian.Platform.Diagnostics;
using Xunit;

namespace Meridian.Tests.Platform.Diagnostics;

public sealed class SystemHealthCheckerTests
{
    [Fact]
    public void GetMemoryInfo_ShouldReportCurrentProcessMemory()
    {
        using var checker = new SystemHealthChecker(new SystemHealthConfig
        {
            CheckIntervalSeconds = 3600,
            WarningMemoryMb = double.MaxValue,
            CriticalMemoryMb = double.MaxValue
        });

        var memory = checker.GetMemoryInfo();

        memory.WorkingSetMb.Should().BeGreaterThan(0);
        memory.PrivateMemoryMb.Should().BeGreaterThan(0);
        memory.Gen0Collections.Should().BeGreaterThanOrEqualTo(0);
        memory.IsWarning.Should().BeFalse();
        memory.IsCritical.Should().BeFalse();
    }

    [Fact]
    public void GetDiskSpaceInfo_ShouldIncludeRegisteredExistingPath()
    {
        using var checker = new SystemHealthChecker(new SystemHealthConfig
        {
            CheckIntervalSeconds = 3600,
            WarningDiskSpaceGb = 0,
            CriticalDiskSpaceGb = 0
        });
        var path = Path.GetTempPath();

        checker.AddMonitoredPath(path);

        var diskInfo = checker.GetDiskSpaceInfo();

        diskInfo.Should().Contain(disk => string.Equals(disk.Path, path, StringComparison.Ordinal));
        diskInfo.Should().OnlyContain(disk => disk.TotalSpaceGb > 0);
    }

    [Fact]
    public async Task AddMonitoredPath_AfterTheFirstSample_IsInTheSnapshotWithoutWaitingForTheNextInterval()
    {
        // The first sample is taken on the timer as soon as the checker is constructed, which can be
        // before the host registers its data root. A path added after that sample must still reach
        // the snapshot promptly, not one full CheckIntervalSeconds later.
        using var checker = new SystemHealthChecker(new SystemHealthConfig
        {
            CheckIntervalSeconds = 3600,
            WarningDiskSpaceGb = 0,
            CriticalDiskSpaceGb = 0
        });
        (await WaitForSnapshotAsync(checker, static snapshot => snapshot.Timestamp != default))
            .DiskInfo.Should().BeEmpty("no path was registered when the first sample was taken");
        var path = Path.GetTempPath();

        checker.AddMonitoredPath(path);

        var snapshot = await WaitForSnapshotAsync(
            checker,
            snapshot => snapshot.DiskInfo.Any(disk => string.Equals(disk.Path, path, StringComparison.Ordinal)));
        snapshot.DiskInfo.Should().Contain(disk => string.Equals(disk.Path, path, StringComparison.Ordinal),
            "adding a monitored path takes a fresh sample instead of waiting an hour for the next tick");
    }

    [Fact]
    public void GetCurrentWarnings_ShouldClassifyCriticalMemoryThresholds()
    {
        using var checker = new SystemHealthChecker(new SystemHealthConfig
        {
            CheckIntervalSeconds = 3600,
            WarningMemoryMb = 0,
            CriticalMemoryMb = 0
        });

        var warnings = checker.GetCurrentWarnings();

        warnings.Should().Contain(warning =>
            warning.Category == HealthWarningCategory.Memory &&
            warning.Severity == HealthWarningSeverity.Critical);
        checker.GetOverallStatus().Should().Be(SystemHealthStatus.Critical);
    }

    private static async Task<SystemHealthSnapshot> WaitForSnapshotAsync(
        SystemHealthChecker checker,
        Func<SystemHealthSnapshot, bool> predicate)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        var snapshot = checker.GetSnapshot();
        while (!predicate(snapshot) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
            snapshot = checker.GetSnapshot();
        }

        return snapshot;
    }
}
