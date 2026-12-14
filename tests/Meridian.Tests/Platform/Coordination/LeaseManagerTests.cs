using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Coordination;
using Meridian.Core.Config;
using Meridian.Platform.Coordination;
using Meridian.Storage.Coordination;
using Xunit;

namespace Meridian.Tests.Platform.Coordination;

public sealed class LeaseManagerTests
{
    [Fact]
    public async Task LeaseManager_RenewReleaseAndReacquire_WorkAcrossInstances()
    {
        var tempDir = CreateTempDir();
        try
        {
            var config = CreateConfig(tempDir, leaseTtlSeconds: 5, renewIntervalSeconds: 30, takeoverDelaySeconds: 1);
            var clock = new ManualClock(new DateTimeOffset(2026, 11, 4, 15, 0, 0, TimeSpan.Zero));
            var store1 = new SharedStorageCoordinationStore(config, tempDir, clock);
            var store2 = new SharedStorageCoordinationStore(config, tempDir, clock);

            await using var manager1 = new LeaseManager(config with { InstanceId = "instance-a" }, store1);
            await using var manager2 = new LeaseManager(config with { InstanceId = "instance-b" }, store2);

            const string resourceId = "symbols/polygon/trades/SPY";

            var acquired = await manager1.TryAcquireAsync(resourceId);
            acquired.Acquired.Should().BeTrue();

            var initialLease = await store1.GetLeaseAsync(resourceId);
            initialLease.Should().NotBeNull();

            clock.Advance(TimeSpan.FromSeconds(1.1));
            var renewed = await manager1.RenewAsync(resourceId);
            renewed.Should().BeTrue();

            var renewedLease = await store1.GetLeaseAsync(resourceId);
            renewedLease.Should().NotBeNull();
            renewedLease!.ExpiresAtUtc.Should().BeAfter(initialLease!.ExpiresAtUtc);

            var denied = await manager2.TryAcquireAsync(resourceId);
            denied.Acquired.Should().BeFalse();
            denied.CurrentOwner.Should().Be("instance-a");

            var released = await manager1.ReleaseAsync(resourceId);
            released.Should().BeTrue();

            var reacquired = await manager2.TryAcquireAsync(resourceId);
            reacquired.Acquired.Should().BeTrue();
            reacquired.TakenOver.Should().BeFalse();
        }
        finally
        {
            DeleteTempDir(tempDir);
        }
    }

    [Fact]
    public async Task SharedStorageStore_AllowsTakeoverAfterExpiryAndDelay()
    {
        var tempDir = CreateTempDir();
        try
        {
            var config = CreateConfig(tempDir, leaseTtlSeconds: 1, renewIntervalSeconds: 30, takeoverDelaySeconds: 1);
            var clock = new ManualClock(new DateTimeOffset(2026, 11, 4, 15, 0, 0, TimeSpan.Zero));
            var store = new SharedStorageCoordinationStore(config, tempDir, clock);
            const string resourceId = "jobs/job-123";

            var first = await store.TryAcquireLeaseAsync(
                resourceId,
                "instance-a",
                TimeSpan.FromSeconds(config.LeaseTtlSeconds),
                TimeSpan.FromSeconds(config.TakeoverDelaySeconds));

            first.Acquired.Should().BeTrue();

            clock.Advance(TimeSpan.FromSeconds(config.LeaseTtlSeconds + config.TakeoverDelaySeconds + 1));

            var takeover = await store.TryAcquireLeaseAsync(
                resourceId,
                "instance-b",
                TimeSpan.FromSeconds(config.LeaseTtlSeconds),
                TimeSpan.FromSeconds(config.TakeoverDelaySeconds));

            takeover.Acquired.Should().BeTrue();
            takeover.TakenOver.Should().BeTrue();
            takeover.CurrentOwner.Should().Be("instance-a");
        }
        finally
        {
            DeleteTempDir(tempDir);
        }
    }

    [Fact]
    public async Task SharedStorageStore_ReportsAndRecoversCorruptedLeaseFiles()
    {
        var tempDir = CreateTempDir();
        try
        {
            var config = CreateConfig(tempDir, leaseTtlSeconds: 5, renewIntervalSeconds: 30, takeoverDelaySeconds: 1);
            var store = new SharedStorageCoordinationStore(config, tempDir);
            const string resourceId = "symbols/polygon/depth/MSFT";

            var leasePath = Path.Combine(
                store.RootPath,
                "symbols",
                "polygon",
                "depth",
                "MSFT.lease.json");

            Directory.CreateDirectory(Path.GetDirectoryName(leasePath)!);
            await File.WriteAllTextAsync(leasePath, "{ not-valid-json");

            var corrupted = await store.GetCorruptedLeaseFilesAsync();
            corrupted.Should().Contain(leasePath);

            var recovered = await store.TryAcquireLeaseAsync(
                resourceId,
                "instance-b",
                TimeSpan.FromSeconds(config.LeaseTtlSeconds),
                TimeSpan.FromSeconds(config.TakeoverDelaySeconds));

            recovered.Acquired.Should().BeTrue();

            var remainingCorrupted = await store.GetCorruptedLeaseFilesAsync();
            remainingCorrupted.Should().NotContain(leasePath);

            var lease = await store.GetLeaseAsync(resourceId);
            lease.Should().NotBeNull();
            lease!.InstanceId.Should().Be("instance-b");
        }
        finally
        {
            DeleteTempDir(tempDir);
        }
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("../outside")]
    [InlineData(@"jobs\..\outside")]
    [InlineData("jobs//outside")]
    [InlineData("/absolute")]
    [InlineData(@"C:\absolute")]
    public async Task TryAcquireLeaseAsync_InvalidResourcePath_RejectsWithoutCreatingLease(string resourceId)
    {
        var tempDir = CreateTempDir();
        try
        {
            var config = CreateConfig(tempDir, leaseTtlSeconds: 5, renewIntervalSeconds: 30, takeoverDelaySeconds: 1);
            var store = new SharedStorageCoordinationStore(config, tempDir);

            var act = () => store.TryAcquireLeaseAsync(
                resourceId,
                "instance-contained",
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(1));

            await act.Should().ThrowAsync<ArgumentException>();
            Directory.EnumerateFiles(store.RootPath, "*", SearchOption.AllDirectories).Should().BeEmpty();
        }
        finally
        {
            DeleteTempDir(tempDir);
        }
    }

    [Fact]
    public async Task ReleaseLeaseAsync_SiblingPrefixTraversal_CannotDeleteOutsideLease()
    {
        var tempDir = CreateTempDir();
        try
        {
            var config = CreateConfig(tempDir, leaseTtlSeconds: 5, renewIntervalSeconds: 30, takeoverDelaySeconds: 1);
            var store = new SharedStorageCoordinationStore(config, tempDir);
            var outsideDirectory = Path.Combine(tempDir, "_coordination-sibling");
            Directory.CreateDirectory(outsideDirectory);
            var outsidePath = Path.Combine(outsideDirectory, "sentinel.lease.json");
            var outsideLease = new LeaseRecord(
                "../_coordination-sibling/sentinel",
                "outside-owner",
                LeaseVersion: 1,
                AcquiredAtUtc: DateTimeOffset.UtcNow,
                ExpiresAtUtc: DateTimeOffset.UtcNow.AddMinutes(1),
                LastRenewedAtUtc: DateTimeOffset.UtcNow);
            var outsideJson = JsonSerializer.Serialize(outsideLease);
            await File.WriteAllTextAsync(outsidePath, outsideJson);

            var act = () => store.ReleaseLeaseAsync(
                "../_coordination-sibling/sentinel",
                "outside-owner");

            await act.Should().ThrowAsync<ArgumentException>();
            File.Exists(outsidePath).Should().BeTrue();
            (await File.ReadAllTextAsync(outsidePath)).Should().Be(outsideJson);
        }
        finally
        {
            DeleteTempDir(tempDir);
        }
    }

    [Fact]
    public async Task TryAcquireLeaseAsync_ExistingDirectoryLink_CannotWriteOutsideRoot()
    {
        var tempDir = CreateTempDir();
        try
        {
            var config = CreateConfig(tempDir, leaseTtlSeconds: 5, renewIntervalSeconds: 30, takeoverDelaySeconds: 1);
            var store = new SharedStorageCoordinationStore(config, tempDir);
            var outsideDirectory = Path.Combine(tempDir, "outside-root");
            Directory.CreateDirectory(outsideDirectory);
            var jobsLink = Path.Combine(store.RootPath, "jobs");
            if (!TryCreateDirectoryLink(jobsLink, outsideDirectory))
                return;

            try
            {
                var act = () => store.TryAcquireLeaseAsync(
                    "jobs/job-1",
                    "instance-contained",
                    TimeSpan.FromSeconds(5),
                    TimeSpan.FromSeconds(1));

                await act.Should().ThrowAsync<InvalidOperationException>();
                Directory.EnumerateFiles(outsideDirectory, "*", SearchOption.AllDirectories).Should().BeEmpty();
            }
            finally
            {
                if (Directory.Exists(jobsLink))
                    Directory.Delete(jobsLink);
            }
        }
        finally
        {
            DeleteTempDir(tempDir);
        }
    }

    [Fact]
    public async Task LeaseManager_RemovesHeldLease_WhenRenewThrowsInBackgroundLoop()
    {
        var config = new CoordinationConfig(
            Enabled: true,
            Mode: CoordinationMode.SharedStorage,
            InstanceId: "instance-a",
            LeaseTtlSeconds: 30,
            RenewIntervalSeconds: 1,
            TakeoverDelaySeconds: 1,
            RootPath: Path.Combine(Path.GetTempPath(), $"meridian_coord_{Guid.NewGuid():N}"));
        var store = new ThrowingRenewStore();

        await using var manager = new LeaseManager(config, store);
        const string resourceId = "leader/cluster-coordinator";

        var acquired = await manager.TryAcquireAsync(resourceId);
        acquired.Acquired.Should().BeTrue();
        manager.HoldsLease(resourceId).Should().BeTrue();

        // The renew loop runs every second; a fixed two-second sleep raced it on a loaded CI runner.
        // Poll for the release with a generous deadline instead. The assertion is unchanged.
        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        while (manager.HoldsLease(resourceId) && DateTimeOffset.UtcNow < deadline)
            await Task.Delay(TimeSpan.FromMilliseconds(100));

        manager.HoldsLease(resourceId).Should().BeFalse();
    }

    private static CoordinationConfig CreateConfig(
        string dataRoot,
        int leaseTtlSeconds,
        int renewIntervalSeconds,
        int takeoverDelaySeconds)
        => new(
            Enabled: true,
            Mode: CoordinationMode.SharedStorage,
            InstanceId: "instance-default",
            LeaseTtlSeconds: leaseTtlSeconds,
            RenewIntervalSeconds: renewIntervalSeconds,
            TakeoverDelaySeconds: takeoverDelaySeconds,
            RootPath: Path.Combine(dataRoot, "_coordination"));

    private static string CreateTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), $"meridian_coord_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTempDir(string path)
    {
        if (Directory.Exists(path))
            Directory.Delete(path, true);
    }

    private static bool TryCreateDirectoryLink(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    private sealed class ThrowingRenewStore : ICoordinationStore
    {
        private LeaseRecord? _lease;

        public string RootPath => Path.GetTempPath();

        public Task<LeaseAcquireResult> TryAcquireLeaseAsync(
            string resourceId,
            string instanceId,
            TimeSpan leaseTtl,
            TimeSpan takeoverDelay,
            CancellationToken ct = default)
        {
            _lease = new LeaseRecord(
                resourceId,
                instanceId,
                LeaseVersion: 1,
                AcquiredAtUtc: DateTimeOffset.UtcNow,
                ExpiresAtUtc: DateTimeOffset.UtcNow.Add(leaseTtl),
                LastRenewedAtUtc: DateTimeOffset.UtcNow);

            return Task.FromResult(new LeaseAcquireResult(true, false, _lease, null, null, null));
        }

        public Task<bool> RenewLeaseAsync(string resourceId, string instanceId, TimeSpan leaseTtl, CancellationToken ct = default)
            => throw new IOException("Simulated renew failure");

        public Task<bool> ReleaseLeaseAsync(string resourceId, string instanceId, CancellationToken ct = default)
        {
            _lease = null;
            return Task.FromResult(true);
        }

        public Task<LeaseRecord?> GetLeaseAsync(string resourceId, CancellationToken ct = default)
            => Task.FromResult(_lease);

        public Task<IReadOnlyList<LeaseRecord>> GetAllLeasesAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<LeaseRecord>>(_lease is null ? Array.Empty<LeaseRecord>() : [_lease]);

        public Task<IReadOnlyList<string>> GetCorruptedLeaseFilesAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
    }

    /// <summary>Lease expiry is decided by the store's clock, so tests advance time instead of sleeping.</summary>
    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
