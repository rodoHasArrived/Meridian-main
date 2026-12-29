using FluentAssertions;
using Meridian.Contracts.Coordination;
using Meridian.Platform.Coordination;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Platform.Coordination;

public sealed class SplitBrainDetectorTests
{
    private static LeaseRecord MakeLease(string resourceId, string instanceId, bool expired = false) =>
        new(resourceId, instanceId, 1,
            DateTimeOffset.UtcNow.AddSeconds(-10),
            expired
                ? DateTimeOffset.UtcNow.AddSeconds(-5)   // already expired
                : DateTimeOffset.UtcNow.AddSeconds(25),  // still valid
            DateTimeOffset.UtcNow.AddSeconds(-5));

    private static (SplitBrainDetector Detector, ICoordinationStore Store, IClusterCoordinator Coordinator)
        Build(string instanceId = "inst-a", bool isLeader = false)
    {
        var store = Substitute.For<ICoordinationStore>();
        var coordinator = Substitute.For<IClusterCoordinator>();
        coordinator.InstanceId.Returns(instanceId);
        coordinator.IsLeader.Returns(isLeader);

        var detector = new SplitBrainDetector(
            store,
            coordinator,
            NullLogger<SplitBrainDetector>.Instance);

        return (detector, store, coordinator);
    }

    [Fact]
    public async Task DetectAndHeal_SingleCoordinatorLease_DoesNotStepDown()
    {
        var (detector, store, coordinator) = Build("inst-a", isLeader: true);

        store.GetAllLeasesAsync(Arg.Any<CancellationToken>())
            .Returns(new[]
            {
                MakeLease(ClusterCoordinatorService.CoordinatorLeaseId, "inst-a"),
            });

        // No step-down should occur with a single healthy coordinator lease.
        await detector.DetectAndHealAsync(CancellationToken.None);

        _ = coordinator.DidNotReceive().StepDownAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DetectAndHeal_NoCoordinatorLeases_DoesNotStepDown()
    {
        var (detector, store, coordinator) = Build("inst-a", isLeader: false);

        store.GetAllLeasesAsync(Arg.Any<CancellationToken>())
            .Returns(Array.Empty<LeaseRecord>());

        await detector.DetectAndHealAsync(CancellationToken.None);

        _ = coordinator.DidNotReceive().StepDownAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DetectAndHeal_TwoCoordinatorLeases_LowerInstanceIdYields()
    {
        // "inst-a" < "inst-b" lexicographically → inst-a should yield
        var (detector, store, coordinator) = Build("inst-a", isLeader: true);

        store.GetAllLeasesAsync(Arg.Any<CancellationToken>())
            .Returns(new[]
            {
                MakeLease(ClusterCoordinatorService.CoordinatorLeaseId, "inst-a"),
                MakeLease(ClusterCoordinatorService.CoordinatorLeaseId, "inst-b"),
            });
        coordinator.StepDownAsync(Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        await detector.DetectAndHealAsync(CancellationToken.None);

        _ = coordinator.Received(1).StepDownAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DetectAndHeal_TwoCoordinatorLeases_HigherInstanceIdDoesNotYield()
    {
        // "inst-b" > "inst-a" → inst-b should NOT yield (inst-a does)
        var (detector, store, coordinator) = Build("inst-b", isLeader: true);

        store.GetAllLeasesAsync(Arg.Any<CancellationToken>())
            .Returns(new[]
            {
                MakeLease(ClusterCoordinatorService.CoordinatorLeaseId, "inst-a"),
                MakeLease(ClusterCoordinatorService.CoordinatorLeaseId, "inst-b"),
            });

        await detector.DetectAndHealAsync(CancellationToken.None);

        _ = coordinator.DidNotReceive().StepDownAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DetectAndHeal_ExpiredCoordinatorLeases_AreIgnored()
    {
        // One expired coordinator lease + one valid for this instance → no split brain
        var (detector, store, coordinator) = Build("inst-a", isLeader: true);

        store.GetAllLeasesAsync(Arg.Any<CancellationToken>())
            .Returns(new[]
            {
                MakeLease(ClusterCoordinatorService.CoordinatorLeaseId, "inst-a"),
                MakeLease(ClusterCoordinatorService.CoordinatorLeaseId, "inst-b", expired: true),
            });

        await detector.DetectAndHealAsync(CancellationToken.None);

        _ = coordinator.DidNotReceive().StepDownAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DetectAndHeal_SplitBrainButNotLeader_DoesNotStepDown()
    {
        // This instance thinks it is NOT the leader — even during split-brain, it shouldn't yield
        // (the actual leader instance will handle this).
        var (detector, store, coordinator) = Build("inst-a", isLeader: false);

        store.GetAllLeasesAsync(Arg.Any<CancellationToken>())
            .Returns(new[]
            {
                MakeLease(ClusterCoordinatorService.CoordinatorLeaseId, "inst-a"),
                MakeLease(ClusterCoordinatorService.CoordinatorLeaseId, "inst-b"),
            });

        await detector.DetectAndHealAsync(CancellationToken.None);

        _ = coordinator.DidNotReceive().StepDownAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DetectAndHeal_SymbolLeaseWithSingleInstance_DoesNotWarn()
    {
        // Single-owner symbol leases are normal — no double-subscription warning.
        var (detector, store, coordinator) = Build("inst-a", isLeader: true);

        store.GetAllLeasesAsync(Arg.Any<CancellationToken>())
            .Returns(new[]
            {
                MakeLease(ClusterCoordinatorService.CoordinatorLeaseId, "inst-a"),
                MakeLease("symbols/polygon/trades/SPY", "inst-a"),
                MakeLease("symbols/polygon/trades/AAPL", "inst-a"),
            });

        // Should complete without throwing (double-subscription check is a log-only side-effect).
        await detector.DetectAndHealAsync(CancellationToken.None);
    }
}
