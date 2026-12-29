using FluentAssertions;
using Meridian.Contracts.Coordination;
using Meridian.Platform.Coordination;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Platform.Coordination;

public sealed class ClusterCoordinatorServiceTests
{
    private static ILeaseManager MakeManager(string instanceId = "inst-a", bool enabled = true)
    {
        var mock = Substitute.For<ILeaseManager>();
        mock.Enabled.Returns(enabled);
        mock.InstanceId.Returns(instanceId);
        return mock;
    }

    [Fact]
    public async Task TryBecomeLeaderAsync_WhenDisabled_ReturnsFalse()
    {
        var manager = MakeManager(enabled: false);
        var svc = new ClusterCoordinatorService(manager, NullLogger<ClusterCoordinatorService>.Instance);

        var result = await svc.TryBecomeLeaderAsync();

        result.Should().BeFalse();
        svc.IsLeader.Should().BeFalse();
    }

    [Fact]
    public async Task TryBecomeLeaderAsync_WhenLeaseAcquired_BecomesLeader()
    {
        var manager = MakeManager("inst-a");
        manager.HoldsLease(ClusterCoordinatorService.CoordinatorLeaseId).Returns(false);
        manager.TryAcquireAsync(
                ClusterCoordinatorService.CoordinatorLeaseId, Arg.Any<CancellationToken>())
            .Returns(new LeaseAcquireResult(
                Acquired: true,
                TakenOver: false,
                Lease: new LeaseRecord(
                    ClusterCoordinatorService.CoordinatorLeaseId,
                    "inst-a", 1,
                    DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow.AddSeconds(30),
                    DateTimeOffset.UtcNow),
                CurrentOwner: null,
                CurrentExpiryUtc: null,
                Reason: null));

        var svc = new ClusterCoordinatorService(manager, NullLogger<ClusterCoordinatorService>.Instance);

        var result = await svc.TryBecomeLeaderAsync();

        result.Should().BeTrue();
        svc.IsLeader.Should().BeTrue();
    }

    [Fact]
    public async Task TryBecomeLeaderAsync_WhenLeaseConflict_RemainsFollower()
    {
        var manager = MakeManager("inst-a");
        manager.HoldsLease(ClusterCoordinatorService.CoordinatorLeaseId).Returns(false);
        manager.TryAcquireAsync(
                ClusterCoordinatorService.CoordinatorLeaseId, Arg.Any<CancellationToken>())
            .Returns(new LeaseAcquireResult(
                Acquired: false,
                TakenOver: false,
                Lease: null,
                CurrentOwner: "inst-b",
                CurrentExpiryUtc: DateTimeOffset.UtcNow.AddSeconds(25),
                Reason: "Held by another instance"));

        var svc = new ClusterCoordinatorService(manager, NullLogger<ClusterCoordinatorService>.Instance);

        var result = await svc.TryBecomeLeaderAsync();

        result.Should().BeFalse();
        svc.IsLeader.Should().BeFalse();
    }

    [Fact]
    public async Task TryBecomeLeaderAsync_WhenAlreadyHoldsLease_SkipsAcquireCall()
    {
        var manager = MakeManager("inst-a");
        manager.HoldsLease(ClusterCoordinatorService.CoordinatorLeaseId).Returns(true);
        // TryAcquireAsync should NOT be called when the lease is already held.

        var svc = new ClusterCoordinatorService(manager, NullLogger<ClusterCoordinatorService>.Instance);

        var result = await svc.TryBecomeLeaderAsync();

        result.Should().BeTrue();
        svc.IsLeader.Should().BeTrue();
        _ = manager.DidNotReceive().TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task StepDownAsync_WhenLeader_ReleasesLeaseAndBecomesFollower()
    {
        var manager = MakeManager("inst-a");
        // First acquire the lease.
        manager.HoldsLease(ClusterCoordinatorService.CoordinatorLeaseId)
            .Returns(false);
        manager.TryAcquireAsync(
                ClusterCoordinatorService.CoordinatorLeaseId, Arg.Any<CancellationToken>())
            .Returns(new LeaseAcquireResult(
                Acquired: true, TakenOver: false,
                Lease: new LeaseRecord(
                    ClusterCoordinatorService.CoordinatorLeaseId,
                    "inst-a", 1,
                    DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow.AddSeconds(30),
                    DateTimeOffset.UtcNow),
                CurrentOwner: null, CurrentExpiryUtc: null, Reason: null));
        manager.ReleaseAsync(
                ClusterCoordinatorService.CoordinatorLeaseId, Arg.Any<CancellationToken>())
            .Returns(true);

        var svc = new ClusterCoordinatorService(manager, NullLogger<ClusterCoordinatorService>.Instance);
        await svc.TryBecomeLeaderAsync();
        svc.IsLeader.Should().BeTrue();

        // Re-setup HoldsLease for the StepDown path.
        manager.HoldsLease(ClusterCoordinatorService.CoordinatorLeaseId).Returns(true);

        await svc.StepDownAsync();

        svc.IsLeader.Should().BeFalse();
        _ = manager.Received(1).ReleaseAsync(
                ClusterCoordinatorService.CoordinatorLeaseId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LeadershipChanged_Event_FiresOnTransition()
    {
        var manager = MakeManager("inst-a");
        manager.HoldsLease(ClusterCoordinatorService.CoordinatorLeaseId).Returns(false);
        manager.TryAcquireAsync(
                ClusterCoordinatorService.CoordinatorLeaseId, Arg.Any<CancellationToken>())
            .Returns(new LeaseAcquireResult(
                Acquired: true, TakenOver: false,
                Lease: new LeaseRecord(
                    ClusterCoordinatorService.CoordinatorLeaseId,
                    "inst-a", 1,
                    DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow.AddSeconds(30),
                    DateTimeOffset.UtcNow),
                CurrentOwner: null, CurrentExpiryUtc: null, Reason: null));

        var svc = new ClusterCoordinatorService(manager, NullLogger<ClusterCoordinatorService>.Instance);

        LeadershipChangedEventArgs? captured = null;
        svc.LeadershipChanged += (_, args) => captured = args;

        await svc.TryBecomeLeaderAsync();

        captured.Should().NotBeNull();
        captured!.IsLeader.Should().BeTrue();
        captured.InstanceId.Should().Be("inst-a");
    }

    [Fact]
    public void InstanceId_DelegatestoLeaseManager()
    {
        var manager = MakeManager("my-node-42");
        var svc = new ClusterCoordinatorService(manager, NullLogger<ClusterCoordinatorService>.Instance);

        svc.InstanceId.Should().Be("my-node-42");
    }
}
