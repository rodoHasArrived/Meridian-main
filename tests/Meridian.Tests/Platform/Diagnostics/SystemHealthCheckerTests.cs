using FluentAssertions;
using Meridian.Platform.Diagnostics;
using Meridian.Testing;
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
    public async Task AddMonitoredPath_AfterTheFirstSample_RefreshesTheSnapshotWithoutWaitingAnInterval()
    {
        // The host constructs the checker (whose first sample fires immediately) and registers the
        // data root afterwards. The snapshot feeds the disk metrics and the detailed health check,
        // so it must pick the path up now, not one check interval (here an hour) later.
        using var checker = new SystemHealthChecker(new SystemHealthConfig
        {
            CheckIntervalSeconds = 3600,
            WarningDiskSpaceGb = 0,
            CriticalDiskSpaceGb = 0
        });
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (checker.GetSnapshot().Timestamp == default && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        checker.GetSnapshot().DiskInfo.Should().BeEmpty("no path was registered for the first sample");

        var path = Path.GetTempPath();
        checker.AddMonitoredPath(path);

        deadline = DateTime.UtcNow.AddSeconds(5);
        while (checker.GetSnapshot().DiskInfo.Count == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        checker.GetSnapshot().DiskInfo.Should().Contain(disk => string.Equals(disk.Path, path, StringComparison.Ordinal));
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

    [Fact]
    public void AddMonitoredPath_WhileAnEarlierSampleIsInFlight_TheLastPublishedSnapshotIncludesThePath()
    {
        // UiServerDiagnosticsWiringTests flaked on main because an earlier tick that had already
        // read the path list published after the resample AddMonitoredPath requested, leaving the
        // data root out of the snapshot until the next interval. Hold one sample mid-read, register
        // another path, and let both ticks finish: the snapshot left behind must include both.
        using var root = TestArtifactDirectory.Create(nameof(SystemHealthCheckerTests));
        var first = Directory.CreateDirectory(Path.Combine(root.RootPath, "first")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(root.RootPath, "second")).FullName;
        using var holdNextRead = new ManualResetEventSlim(false);
        using var heldReadEntered = new ManualResetEventSlim(false);
        using var releaseHeldRead = new ManualResetEventSlim(false);
        var publications = 0;
        using var checker = new SystemHealthChecker(new SystemHealthConfig
        {
            CheckIntervalSeconds = 3600,
            WarningDiskSpaceGb = 0,
            CriticalDiskSpaceGb = 0,
            WarningMemoryMb = 0,
            CriticalMemoryMb = 0
        }, path =>
        {
            if (string.Equals(path, first, StringComparison.Ordinal) && holdNextRead.IsSet)
            {
                holdNextRead.Reset();
                heldReadEntered.Set();
                releaseHeldRead.Wait(TimeSpan.FromSeconds(30));
            }
            return new DriveInfo(Path.GetPathRoot(path)!);
        });
        // A zero memory threshold raises exactly one critical warning per sample, after it is published.
        checker.OnCriticalIssue += _ => Interlocked.Increment(ref publications);
        SpinWait.SpinUntil(() => Volatile.Read(ref publications) >= 1, TimeSpan.FromSeconds(10)).Should().BeTrue();

        holdNextRead.Set();
        checker.AddMonitoredPath(first);
        heldReadEntered.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("the resample for the first path reads it");
        checker.AddMonitoredPath(second);
        // Unserialized, the second resample publishes now, before the held one; serialized, it waits.
        SpinWait.SpinUntil(() => Volatile.Read(ref publications) >= 2, TimeSpan.FromSeconds(1));
        releaseHeldRead.Set();

        SpinWait.SpinUntil(() => Volatile.Read(ref publications) >= 3, TimeSpan.FromSeconds(10)).Should().BeTrue();
        checker.GetSnapshot().DiskInfo.Select(disk => disk.Path).Should().Contain(new[] { first, second });
    }
}
