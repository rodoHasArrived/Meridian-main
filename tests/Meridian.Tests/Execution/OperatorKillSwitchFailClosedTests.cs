using FluentAssertions;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Execution;

/// <summary>
/// The operator kill switch must never leave the breaker closed. When the controls snapshot cannot
/// be saved, the open is held in memory and recorded in the pending-trip marker, the same
/// fail-closed posture the risk engine takes for an automated trip.
/// </summary>
public sealed class OperatorKillSwitchFailClosedTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-tests", "kill-switch-fail-closed", Guid.NewGuid().ToString("N"));

    public OperatorKillSwitchFailClosedTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task Open_WhenTheSnapshotSaves_IsPersisted()
    {
        var controls = Create(Path.Combine(_root, "controls"));

        var result = await controls.OpenCircuitBreakerFailClosedAsync("manual halt", "ops");

        result.Persisted.Should().BeTrue();
        result.MarkerWritten.Should().BeFalse();
        result.Snapshot.CircuitBreaker.IsOpen.Should().BeTrue();
        Create(Path.Combine(_root, "controls")).GetSnapshot().CircuitBreaker.IsOpen.Should().BeTrue();
    }

    [Fact]
    public async Task Open_WhenTheSnapshotCannotBeSaved_StaysOpenAndSurvivesARestartThroughTheMarker()
    {
        var root = Path.Combine(_root, "controls");
        var controls = Create(root);
        // A directory where the snapshot file belongs: every snapshot write fails, the marker does not.
        Directory.CreateDirectory(Path.Combine(root, "controls.json"));

        var result = await controls.OpenCircuitBreakerFailClosedAsync("manual halt", "ops");

        result.Persisted.Should().BeFalse();
        result.MarkerWritten.Should().BeTrue();
        result.Error.Should().NotBeNullOrWhiteSpace();
        controls.GetSnapshot().CircuitBreaker.IsOpen.Should().BeTrue("a failed save must not roll the halt back");
        controls.GetSnapshot().CircuitBreaker.ChangedBy.Should().Be("ops");
        controls.EvaluateOrder(BuyOrder(), portfolioState: null).RejectCode.Should().Be("CIRCUIT_BREAKER_OPEN");

        Create(root).GetSnapshot().CircuitBreaker.IsOpen.Should().BeTrue("the pending-trip marker reopens the breaker after a restart");
    }

    [Fact]
    public async Task Open_WhenNeitherSnapshotNorMarkerCanBeSaved_StillHaltsThisProcess()
    {
        // The controls root is a file, so nothing under it can be written.
        var root = Path.Combine(_root, "controls-file");
        var controls = Create(root);
        await File.WriteAllTextAsync(root, "not a directory");

        var result = await controls.OpenCircuitBreakerFailClosedAsync("manual halt", "ops");

        result.Persisted.Should().BeFalse();
        result.MarkerWritten.Should().BeFalse();
        controls.GetSnapshot().CircuitBreaker.IsOpen.Should().BeTrue();
        controls.EvaluateOrder(BuyOrder(), portfolioState: null).IsApproved.Should().BeFalse();
    }

    [Fact]
    public async Task Open_LaterMutationPersistsTheHeldOpenBreaker()
    {
        var root = Path.Combine(_root, "controls");
        var controls = Create(root);
        var blocker = Path.Combine(root, "controls.json");
        Directory.CreateDirectory(blocker);
        await controls.OpenCircuitBreakerFailClosedAsync("manual halt", "ops");

        // Once the store recovers, the next control change saves the open breaker with it.
        Directory.Delete(blocker);
        await controls.SetDefaultPositionLimitAsync(500m, "ops", "limit");

        File.Delete(Path.Combine(root, "pending-circuit-breaker-trip.txt"));
        Create(root).GetSnapshot().CircuitBreaker.IsOpen.Should().BeTrue();
    }

    [Fact]
    public async Task AutomatedTrip_OnlyADurableBreakerDecisionSupersedesThePendingMarker()
    {
        var root = Path.Combine(_root, "controls");
        var controls = Create(root);
        (await controls.TryRecordPendingCircuitBreakerTripAsync("risk halt")).Should().BeTrue();
        var pending = controls.PendingTripRevision;
        await controls.SetDefaultPositionLimitAsync(500m, "ops", "limit");
        controls.PendingTripRevision.Should().Be(pending);
        await controls.SetCircuitBreakerAsync(true, "risk halt", "risk-engine");
        controls.PendingTripRevision.Should().BeNull();
        Create(root).GetSnapshot().CircuitBreaker.IsOpen.Should().BeTrue();
    }

    [Fact]
    public async Task OpenTwice_OverAStoreThatStillCannotBeWritten_ReportsBothUnsavedAndRewritesTheMarker()
    {
        var root = Path.Combine(_root, "controls");
        var controls = Create(root);
        Directory.CreateDirectory(Path.Combine(root, "controls.json"));
        var marker = Path.Combine(root, "pending-circuit-breaker-trip.txt");

        var first = await controls.OpenCircuitBreakerFailClosedAsync("first pull", "ops");
        File.Delete(marker);
        var second = await controls.OpenCircuitBreakerFailClosedAsync("second pull", "ops");

        first.Persisted.Should().BeFalse();
        second.Persisted.Should().BeFalse("the breaker being open in memory is not a saved halt");
        second.MarkerWritten.Should().BeTrue();
        File.Exists(marker).Should().BeTrue("an unsaved halt must always leave a marker for the restart");
        Create(root).GetSnapshot().CircuitBreaker.IsOpen.Should().BeTrue();
    }

    [Fact]
    public async Task Open_AQueuedControlChangeWhoseSaveAlsoFails_CannotCloseTheBreaker()
    {
        var root = Path.Combine(_root, "controls");
        var controls = Create(root);
        Directory.CreateDirectory(Path.Combine(root, "controls.json"));

        var open = controls.OpenCircuitBreakerFailClosedAsync("manual halt", "ops");
        var limit = Assert.ThrowsAnyAsync<Exception>(() => controls.SetDefaultPositionLimitAsync(10m, "ops", "limit"));
        await Task.WhenAll(open, limit);

        controls.GetSnapshot().CircuitBreaker.IsOpen.Should().BeTrue(
            "a failed save restores the state it captured, and the latched open state is what it captured");
    }

    [Fact]
    public async Task CloseIfCurrent_FailedSaveKeepsTheHaltAndItsRestartMarker()
    {
        var root = Path.Combine(_root, "controls");
        var controls = Create(root);
        Directory.CreateDirectory(Path.Combine(root, "controls.json"));
        var halt = await controls.OpenCircuitBreakerFailClosedAsync("halt", "ops");
        var current = halt.Snapshot.CircuitBreaker;
        var reset = () => controls.CloseCircuitBreakerIfCurrentAsync(true, current.ChangedAt, "verified", "ops",
            expectedPendingTrip: controls.PendingTripRevision);

        await reset.Should().ThrowAsync<Exception>();
        controls.GetSnapshot().CircuitBreaker.Should().Be(current);
        controls.HasPendingTripMarker.Should().BeTrue();
        controls.EvaluateOrder(BuyOrder(), portfolioState: null).RejectCode.Should().Be("CIRCUIT_BREAKER_OPEN");
        Create(root).GetSnapshot().CircuitBreaker.IsOpen.Should().BeTrue();
    }

    [Fact]
    public async Task CloseIfCurrent_RefusesNewAndReplacedPendingTrips()
    {
        var controls = Create(Path.Combine(_root, "controls"));
        var current = controls.GetSnapshot().CircuitBreaker;
        (await controls.TryRecordPendingCircuitBreakerTripAsync("first")).Should().BeTrue();
        (await controls.CloseCircuitBreakerIfCurrentAsync(current.IsOpen, current.ChangedAt, "reset", "ops"))
            .Should().BeNull();
        var reviewed = controls.PendingTripRevision;
        (await controls.TryRecordPendingCircuitBreakerTripAsync("second")).Should().BeTrue();
        (await controls.CloseCircuitBreakerIfCurrentAsync(current.IsOpen, current.ChangedAt, "reset", "ops",
            expectedPendingTrip: reviewed)).Should().BeNull();
        controls.HasPendingTripMarker.Should().BeTrue();
    }

    [Fact]
    public async Task CloseIfCurrent_RefusesToCloseANewerHalt()
    {
        var controls = Create(Path.Combine(_root, "controls"));
        await controls.OpenCircuitBreakerFailClosedAsync("first halt", "ops");
        var examined = controls.GetSnapshot().CircuitBreaker;
        await Task.Delay(5);
        await controls.OpenCircuitBreakerFailClosedAsync("second halt", "risk");

        var closed = await controls.CloseCircuitBreakerIfCurrentAsync(
            examined.IsOpen, examined.ChangedAt, "resume", "ops");

        closed.Should().BeNull();
        controls.GetSnapshot().CircuitBreaker.IsOpen.Should().BeTrue();
        controls.GetSnapshot().CircuitBreaker.Reason.Should().Be("second halt");

        var current = controls.GetSnapshot().CircuitBreaker;
        (await controls.CloseCircuitBreakerIfCurrentAsync(current.IsOpen, current.ChangedAt, "resume", "ops"))
            .Should().NotBeNull();
        controls.GetSnapshot().CircuitBreaker.IsOpen.Should().BeFalse();
    }

    [Fact]
    public async Task StaleReset_LeavesTheFailedNewerHaltDurable()
    {
        var root = Path.Combine(_root, "controls");
        var controls = Create(root);
        var before = controls.GetSnapshot().CircuitBreaker;
        Directory.CreateDirectory(Path.Combine(root, "controls.json"));
        var halt = await controls.OpenCircuitBreakerFailClosedAsync("manual halt", "ops");
        halt.MarkerWritten.Should().BeTrue();

        var stale = await controls.CloseCircuitBreakerIfCurrentAsync(
            before.IsOpen, before.ChangedAt, "resume", "ops");

        stale.Should().BeNull();
        Create(root).GetSnapshot().CircuitBreaker.IsOpen.Should().BeTrue();

        Directory.Delete(Path.Combine(root, "controls.json"));
        var current = halt.Snapshot.CircuitBreaker;
        (await controls.CloseCircuitBreakerIfCurrentAsync(current.IsOpen, current.ChangedAt, "resume", "ops"))
            .Should().BeNull("the caller must also review the failed halt's pending marker");
        controls.HasPendingTripMarker.Should().BeTrue();
        (await controls.CloseCircuitBreakerIfCurrentAsync(current.IsOpen, current.ChangedAt, "resume", "ops",
            expectedPendingTrip: controls.PendingTripRevision))
            .Should().NotBeNull();
        controls.HasPendingTripMarker.Should().BeFalse();
        Create(root).GetSnapshot().CircuitBreaker.IsOpen.Should().BeFalse();
    }

    private static ExecutionOperatorControlService Create(string root) =>
        new(new ExecutionOperatorControlOptions(root), NullLogger<ExecutionOperatorControlService>.Instance);

    private static OrderRequest BuyOrder() => new()
    {
        Symbol = "AAPL",
        Side = OrderSide.Buy,
        Type = OrderType.Market,
        Quantity = 1m
    };
}
