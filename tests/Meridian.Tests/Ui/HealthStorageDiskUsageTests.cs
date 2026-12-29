using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Platform.Diagnostics;
using Meridian.Ui.Shared.Endpoints;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// Covers how <c>/api/health/storage</c> picks the disk-space reading for the data root's volume.
/// </summary>
public sealed class HealthStorageDiskUsageTests
{
    private static readonly string RootPath = Path.Combine(Path.GetTempPath(), "meridian-data");
    private static readonly string Volume = Path.GetPathRoot(Path.GetFullPath(RootPath))!;

    [Fact]
    public void ApplyDataRootDisk_CopiesTheReadingForTheRootsVolume()
    {
        var response = new StorageHealthResponse();
        var disks = new[]
        {
            Disk(OtherVolume(), totalGb: 100, freeGb: 1, usedPercent: 99),
            Disk(Volume, totalGb: 500, freeGb: 125, usedPercent: 75),
        };

        HealthEndpoints.ApplyDataRootDisk(response, RootPath, disks);

        response.DiskTotalBytes.Should().Be(500L * 1024 * 1024 * 1024);
        response.DiskAvailableBytes.Should().Be(125L * 1024 * 1024 * 1024);
        response.DiskUsedPercent.Should().Be(75);
    }

    [Fact]
    public void ApplyDataRootDisk_WithNoReadingForTheRootsVolume_LeavesDiskFieldsUnset()
    {
        var response = new StorageHealthResponse();

        HealthEndpoints.ApplyDataRootDisk(response, RootPath, new[] { Disk(OtherVolume(), 100, 50, 50) });

        response.DiskTotalBytes.Should().BeNull();
        response.DiskAvailableBytes.Should().BeNull();
        response.DiskUsedPercent.Should().BeNull();
    }

    [Fact]
    public void ApplyDataRootDisk_WithLiveChecker_ReportsTheRootsVolume()
    {
        var root = Path.GetTempPath();
        using var checker = new SystemHealthChecker(new SystemHealthConfig { CheckIntervalSeconds = 3600 });
        checker.AddMonitoredPath(root);
        var response = new StorageHealthResponse();

        HealthEndpoints.ApplyDataRootDisk(response, root, checker.GetDiskSpaceInfo());

        response.DiskTotalBytes.Should().BeGreaterThan(0);
        response.DiskAvailableBytes.Should().BeInRange(0, response.DiskTotalBytes!.Value);
        response.DiskUsedPercent.Should().BeInRange(0, 100);
    }

    private static DiskSpaceInfo Disk(string driveName, double totalGb, double freeGb, double usedPercent) =>
        new(
            Path: driveName,
            DriveName: driveName,
            TotalSpaceGb: totalGb,
            FreeSpaceGb: freeGb,
            UsedSpaceGb: totalGb - freeGb,
            UsedPercent: usedPercent,
            IsCritical: false,
            IsWarning: false);

    private static string OtherVolume() =>
        !OperatingSystem.IsWindows() ? "/not-the-root-volume/"
        : Volume.StartsWith('Z') ? "Y:\\"
        : "Z:\\";
}
