using System.Threading;
using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Domain.Events;
using Meridian.Storage.Interfaces;
using Meridian.Storage.Sinks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Meridian.Tests.Storage;

/// <summary>
/// Unit tests for CompositeSink including circuit breaker health tracking,
/// failure policies, and half-open recovery.
/// </summary>
public sealed class CompositeSinkTests
{
    private const int DefaultMaxFailures = 5;
    private static readonly TimeSpan DefaultResetTimeout = TimeSpan.FromSeconds(60);

    #region Fan-out basics

    [Fact]
    public async Task FailOnAnyFailure_RetryWritesOnlyTheFailedChild()
    {
        var healthy = Substitute.For<IStorageSink>();
        var intermittent = Substitute.For<IStorageSink>();
        var attempts = 0;
        intermittent.AppendAsync(Arg.Any<MarketEvent>(), Arg.Any<CancellationToken>())
            .Returns(_ => ++attempts == 1
                ? ValueTask.FromException(new IOException("synthetic transient failure"))
                : ValueTask.CompletedTask);
        var composite = new CompositeSink([healthy, intermittent],
            failurePolicy: FailurePolicy.FailOnAnyFailure);
        var evt = CreateTestEvent();

        await Assert.ThrowsAsync<InvalidOperationException>(() => composite.AppendAsync(evt).AsTask());
        await composite.AppendAsync(evt);

        _ = healthy.Received(1).AppendAsync(evt, Arg.Any<CancellationToken>());
        _ = intermittent.Received(2).AppendAsync(evt, Arg.Any<CancellationToken>());
        // Distinct pipeline admissions remain distinct even when their values happen to match.
        await composite.AppendAsync(evt with { });
        _ = healthy.Received(2).AppendAsync(Arg.Any<MarketEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task FailOnAnyFailure_OpenCircuitDoesNotAcknowledgeMissingChild()
    {
        var healthy = Substitute.For<IStorageSink>();
        var intermittent = Substitute.For<IStorageSink>();
        var clock = new ControllableTimeProvider();
        var fail = true;
        intermittent.AppendAsync(Arg.Any<MarketEvent>(), Arg.Any<CancellationToken>())
            .Returns(_ => fail ? ValueTask.FromException(new IOException("offline")) : ValueTask.CompletedTask);
        var composite = new CompositeSink([healthy, intermittent],
            failurePolicy: FailurePolicy.FailOnAnyFailure, maxConsecutiveFailures: 1,
            circuitResetTimeout: TimeSpan.FromSeconds(5), timeProvider: clock);
        var evt = CreateTestEvent();

        await Assert.ThrowsAsync<InvalidOperationException>(() => composite.AppendAsync(evt).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => composite.AppendAsync(evt).AsTask());
        await Assert.ThrowsAsync<AggregateException>(() => composite.FlushAsync());
        fail = false;
        clock.Advance(TimeSpan.FromSeconds(6));
        await composite.AppendAsync(evt);

        _ = healthy.Received(1).AppendAsync(evt, Arg.Any<CancellationToken>());
        _ = intermittent.Received(2).AppendAsync(evt, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AppendAsync_FanOutToAllSinks()
    {
        var sink1 = Substitute.For<IStorageSink>();
        var sink2 = Substitute.For<IStorageSink>();
        var evt = CreateTestEvent();

        var composite = new CompositeSink(new[] { sink1, sink2 });
        await composite.AppendAsync(evt);

        _ = sink1.Received(1).AppendAsync(evt, Arg.Any<CancellationToken>());
        _ = sink2.Received(1).AppendAsync(evt, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AppendAsync_OneSinkFails_OtherStillReceives()
    {
        var sink1 = Substitute.For<IStorageSink>();
        sink1.AppendAsync(Arg.Any<MarketEvent>(), Arg.Any<CancellationToken>())
             .Returns(_ => ValueTask.FromException(new InvalidOperationException("Sink 1 failed")));
        var sink2 = Substitute.For<IStorageSink>();
        var evt = CreateTestEvent();

        var composite = new CompositeSink(new[] { sink1, sink2 });
        await composite.AppendAsync(evt); // Should not throw

        _ = sink2.Received(1).AppendAsync(evt, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task FlushAsync_FlushesAllSinks()
    {
        var sink1 = Substitute.For<IStorageSink>();
        var sink2 = Substitute.For<IStorageSink>();

        var composite = new CompositeSink(new[] { sink1, sink2 });
        await composite.FlushAsync();

        _ = sink1.Received(1).FlushAsync(Arg.Any<CancellationToken>());
        _ = sink2.Received(1).FlushAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task FlushAsync_OneSinkFails_ThrowsAggregateException()
    {
        var sink1 = Substitute.For<IStorageSink>();
        sink1.FlushAsync(Arg.Any<CancellationToken>())
             .ThrowsAsync(new InvalidOperationException("Flush failed"));
        var sink2 = Substitute.For<IStorageSink>();

        var composite = new CompositeSink(new[] { sink1, sink2 });
        await Assert.ThrowsAsync<AggregateException>(() => composite.FlushAsync());
    }

    [Fact]
    public async Task DisposeAsync_DisposesAllSinks()
    {
        var sink1 = Substitute.For<IStorageSink>();
        var sink2 = Substitute.For<IStorageSink>();

        var composite = new CompositeSink(new[] { sink1, sink2 });
        await composite.DisposeAsync();

        _ = sink1.Received(1).DisposeAsync();
        _ = sink2.Received(1).DisposeAsync();
    }

    #endregion

    #region Constructor validation

    [Fact]
    public void Constructor_EmptySinks_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() => new CompositeSink(Enumerable.Empty<IStorageSink>()));
    }

    [Fact]
    public void Constructor_NullSinks_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => new CompositeSink(null!));
    }

    [Fact]
    public void Constructor_MaxConsecutiveFailuresLessThanOne_ThrowsArgumentOutOfRangeException()
    {
        var sink = Substitute.For<IStorageSink>();
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new CompositeSink(new[] { sink }, maxConsecutiveFailures: 0));
    }

    [Fact]
    public void SinkCount_ReturnsCorrectCount()
    {
        var sink1 = Substitute.For<IStorageSink>();
        var sink2 = Substitute.For<IStorageSink>();
        var composite = new CompositeSink(new[] { sink1, sink2 });
        Assert.Equal(2, composite.SinkCount);
    }

    #endregion

    #region Circuit breaker — tripping

    [Fact]
    public async Task CircuitBreaker_TripsAfterMaxConsecutiveFailures()
    {
        var clock = new ControllableTimeProvider();
        var failingSink = CreateFailingSink();
        var healthySink = Substitute.For<IStorageSink>();
        const int maxFailures = 3;

        var composite = new CompositeSink(
            new[] { failingSink, healthySink },
            maxConsecutiveFailures: maxFailures,
            timeProvider: clock);

        // Fail enough times to trip the breaker
        for (var i = 0; i < maxFailures; i++)
        {
            await composite.AppendAsync(CreateTestEvent());
        }

        // The failing sink should now be in Failed state
        var report = composite.GetSinkHealthReport();
        report[0].State.Should().Be(SinkHealthState.Failed);
        report[0].ConsecutiveFailures.Should().Be(maxFailures);
        report[0].TotalFailures.Should().Be(maxFailures);
        report[0].CircuitResetTime.Should().NotBeNull();
    }

    [Fact]
    public async Task CircuitBreaker_SkipsWritesToFailedSink()
    {
        var clock = new ControllableTimeProvider();
        var failingSink = CreateFailingSink();
        var healthySink = Substitute.For<IStorageSink>();
        const int maxFailures = 3;

        var composite = new CompositeSink(
            new[] { failingSink, healthySink },
            maxConsecutiveFailures: maxFailures,
            timeProvider: clock);

        // Trip the circuit breaker
        for (var i = 0; i < maxFailures; i++)
        {
            await composite.AppendAsync(CreateTestEvent());
        }

        // Reset the call count so we can measure from here
        failingSink.ClearReceivedCalls();

        // Next write should skip the failed sink
        await composite.AppendAsync(CreateTestEvent());

        _ = failingSink.DidNotReceive().AppendAsync(Arg.Any<MarketEvent>(), Arg.Any<CancellationToken>());
        _ = healthySink.Received(maxFailures + 1).AppendAsync(Arg.Any<MarketEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CircuitBreaker_FlushSkipsFailedSink()
    {
        var clock = new ControllableTimeProvider();
        var failingSink = CreateFailingSink();
        var healthySink = Substitute.For<IStorageSink>();
        const int maxFailures = 2;

        var composite = new CompositeSink(
            new[] { failingSink, healthySink },
            maxConsecutiveFailures: maxFailures,
            timeProvider: clock);

        // Trip the circuit
        for (var i = 0; i < maxFailures; i++)
        {
            await composite.AppendAsync(CreateTestEvent());
        }

        failingSink.ClearReceivedCalls();

        // Flush should skip the failed sink
        await composite.FlushAsync();

        _ = failingSink.DidNotReceive().FlushAsync(Arg.Any<CancellationToken>());
        _ = healthySink.Received(1).FlushAsync(Arg.Any<CancellationToken>());
    }

    #endregion

    #region Circuit breaker — half-open recovery

    [Fact]
    public async Task CircuitBreaker_HalfOpenAfterResetTimeout_AllowsProbeWrite()
    {
        var clock = new ControllableTimeProvider();
        const int maxFailures = 2;
        var resetTimeout = TimeSpan.FromSeconds(30);

        // Sink that fails initially, then succeeds after circuit trips
        var callCount = 0;
        var sink = Substitute.For<IStorageSink>();
        sink.AppendAsync(Arg.Any<MarketEvent>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                callCount++;
                if (callCount <= maxFailures)
                    throw new InvalidOperationException("Temporary failure");
                return ValueTask.CompletedTask;
            });

        var composite = new CompositeSink(
            new[] { sink },
            maxConsecutiveFailures: maxFailures,
            circuitResetTimeout: resetTimeout,
            timeProvider: clock);

        // Trip the circuit
        for (var i = 0; i < maxFailures; i++)
        {
            await AppendRejectedAsync(composite);
        }

        composite.GetSinkHealthReport()[0].State.Should().Be(SinkHealthState.Failed);

        // Advance time past the reset timeout
        clock.Advance(resetTimeout + TimeSpan.FromSeconds(1));

        // The sink should now be in half-open (Degraded) state
        composite.GetSinkHealthReport()[0].State.Should().Be(SinkHealthState.Degraded);

        // Probe write should succeed and close the circuit
        await composite.AppendAsync(CreateTestEvent());

        composite.GetSinkHealthReport()[0].State.Should().Be(SinkHealthState.Healthy);
        composite.GetSinkHealthReport()[0].ConsecutiveFailures.Should().Be(0);
    }

    [Fact]
    public async Task CircuitBreaker_HalfOpenProbeFailure_ReTripsCircuit()
    {
        var clock = new ControllableTimeProvider();
        const int maxFailures = 2;
        var resetTimeout = TimeSpan.FromSeconds(30);

        // Sink that always fails
        var failingSink = CreateFailingSink();

        var composite = new CompositeSink(
            new[] { failingSink },
            maxConsecutiveFailures: maxFailures,
            circuitResetTimeout: resetTimeout,
            timeProvider: clock);

        // Trip the circuit
        for (var i = 0; i < maxFailures; i++)
        {
            await AppendRejectedAsync(composite);
        }

        composite.FailedSinkCount.Should().Be(1);

        // Advance past reset timeout
        clock.Advance(resetTimeout + TimeSpan.FromSeconds(1));

        // Probe write will fail again
        await AppendRejectedAsync(composite);

        // Should re-trip the circuit
        composite.GetSinkHealthReport()[0].State.Should().Be(SinkHealthState.Failed);
        composite.GetSinkHealthReport()[0].ConsecutiveFailures.Should().BeGreaterThan(maxFailures);
    }

    #endregion

    #region Health report

    [Fact]
    public void GetSinkHealthReport_AllHealthy_ReturnsCorrectStates()
    {
        var sink1 = Substitute.For<IStorageSink>();
        var sink2 = Substitute.For<IStorageSink>();

        var composite = new CompositeSink(new[] { sink1, sink2 });
        var report = composite.GetSinkHealthReport();

        report.Should().HaveCount(2);
        report[0].State.Should().Be(SinkHealthState.Healthy);
        report[0].ConsecutiveFailures.Should().Be(0);
        report[0].TotalFailures.Should().Be(0);
        report[0].CircuitResetTime.Should().BeNull();
        report[0].SinkIndex.Should().Be(0);
        report[1].State.Should().Be(SinkHealthState.Healthy);
        report[1].SinkIndex.Should().Be(1);
    }

    [Fact]
    public async Task GetSinkHealthReport_DegradedSink_TracksConsecutiveFailures()
    {
        var clock = new ControllableTimeProvider();
        var failingSink = CreateFailingSink();
        const int maxFailures = 5;

        var composite = new CompositeSink(
            new[] { failingSink },
            maxConsecutiveFailures: maxFailures,
            timeProvider: clock);

        // Fail fewer times than threshold
        await AppendRejectedAsync(composite);
        await AppendRejectedAsync(composite);

        var report = composite.GetSinkHealthReport();
        report[0].State.Should().Be(SinkHealthState.Degraded);
        report[0].ConsecutiveFailures.Should().Be(2);
        report[0].TotalFailures.Should().Be(2);
    }

    [Fact]
    public void GetSinkHealthReport_SinkType_ReflectsActualClassName()
    {
        var sink = Substitute.For<IStorageSink>();
        var composite = new CompositeSink(new[] { sink });

        var report = composite.GetSinkHealthReport();

        // Moq proxies have a generated type name; the important thing is it's not null/empty
        report[0].SinkType.Should().NotBeNullOrWhiteSpace();
    }

    #endregion

    #region Health count properties

    [Fact]
    public async Task HealthySinkCount_ReturnsCountOfHealthySinks()
    {
        var clock = new ControllableTimeProvider();
        var healthySink = Substitute.For<IStorageSink>();
        var failingSink = CreateFailingSink();
        const int maxFailures = 2;

        var composite = new CompositeSink(
            new[] { healthySink, failingSink },
            maxConsecutiveFailures: maxFailures,
            timeProvider: clock);

        composite.HealthySinkCount.Should().Be(2);

        // Trip the circuit on the failing sink
        for (var i = 0; i < maxFailures; i++)
        {
            await composite.AppendAsync(CreateTestEvent());
        }

        composite.HealthySinkCount.Should().Be(1);
        composite.FailedSinkCount.Should().Be(1);
    }

    [Fact]
    public async Task DegradedSinkCount_ReturnsCountOfDegradedSinks()
    {
        var clock = new ControllableTimeProvider();
        var failingSink = CreateFailingSink();
        const int maxFailures = 5;

        var composite = new CompositeSink(
            new[] { failingSink },
            maxConsecutiveFailures: maxFailures,
            timeProvider: clock);

        // One failure puts it in Degraded state (below threshold)
        await AppendRejectedAsync(composite);

        composite.DegradedSinkCount.Should().Be(1);
        composite.FailedSinkCount.Should().Be(0);
    }

    [Fact]
    public async Task AppendFailures_TracksAllFailures()
    {
        var clock = new ControllableTimeProvider();
        var failingSink = CreateFailingSink();

        var composite = new CompositeSink(
            new[] { failingSink },
            maxConsecutiveFailures: 10,
            timeProvider: clock);

        await AppendRejectedAsync(composite);
        await AppendRejectedAsync(composite);
        await AppendRejectedAsync(composite);

        composite.AppendFailures.Should().Be(3);
    }

    [Fact]
    public async Task TotalCircuitBreaks_TracksBreakEvents()
    {
        var clock = new ControllableTimeProvider();
        var failingSink = CreateFailingSink();
        const int maxFailures = 2;
        var resetTimeout = TimeSpan.FromSeconds(10);

        var composite = new CompositeSink(
            new[] { failingSink },
            maxConsecutiveFailures: maxFailures,
            circuitResetTimeout: resetTimeout,
            timeProvider: clock);

        // Trip the circuit the first time
        for (var i = 0; i < maxFailures; i++)
        {
            await AppendRejectedAsync(composite);
        }

        composite.TotalCircuitBreaks.Should().Be(1);

        // Advance past reset, then trip again
        clock.Advance(resetTimeout + TimeSpan.FromSeconds(1));
        // Half-open probe fails
        await AppendRejectedAsync(composite);

        // The consecutive failures are now maxFailures+1, so the circuit
        // should be re-tripped. TotalCircuitBreaks may increase.
        composite.TotalCircuitBreaks.Should().BeGreaterThanOrEqualTo(1);
    }

    #endregion

    #region Failure policy

    [Fact]
    public async Task FailOnAnyFailure_ThrowsImmediately()
    {
        var failingSink = CreateFailingSink();
        var healthySink = Substitute.For<IStorageSink>();

        var composite = new CompositeSink(
            new[] { failingSink, healthySink },
            failurePolicy: FailurePolicy.FailOnAnyFailure);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            composite.AppendAsync(CreateTestEvent()).AsTask());
    }

    [Fact]
    public async Task FailOnAnyFailure_OpenCircuit_StillRefusesInsteadOfSkippingTheSink()
    {
        var failingSink = CreateFailingSink();
        var healthySink = Substitute.For<IStorageSink>();

        var composite = new CompositeSink(
            new[] { failingSink, healthySink },
            maxConsecutiveFailures: 1,
            failurePolicy: FailurePolicy.FailOnAnyFailure,
            timeProvider: new ControllableTimeProvider());

        // The first failure throws and opens the failing sink's circuit.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            composite.AppendAsync(CreateTestEvent()).AsTask());
        composite.FailedSinkCount.Should().Be(1);

        // An open circuit must not turn FailOnAnyFailure into "write to the healthy sink only".
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            composite.AppendAsync(CreateTestEvent()).AsTask());
        refused.Message.Should().Contain("open circuit breaker");
        refused.Message.Should().Contain("FailOnAnyFailure");

        // The refusal comes from the open circuit, not from hammering the failed sink again.
        _ = failingSink.Received(1).AppendAsync(Arg.Any<MarketEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ContinueOnPartialFailure_DoesNotThrow()
    {
        var failingSink = CreateFailingSink();
        var healthySink = Substitute.For<IStorageSink>();

        var composite = new CompositeSink(
            new[] { failingSink, healthySink },
            failurePolicy: FailurePolicy.ContinueOnPartialFailure);

        // Should not throw
        await composite.AppendAsync(CreateTestEvent());
    }

    [Fact]
    public async Task ContinueOnPartialFailure_AllSinksFail_Throws()
    {
        var composite = new CompositeSink(
            new[] { CreateFailingSink(), CreateFailingSink() },
            failurePolicy: FailurePolicy.ContinueOnPartialFailure);

        var act = async () => await composite.AppendAsync(CreateTestEvent());

        // Swallowing here let the pipeline treat the event as durable and commit/truncate its WAL.
        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*No storage sink accepted*");
        composite.AppendFailures.Should().Be(2);
    }

    [Fact]
    public async Task AppendAsync_AllCircuitsOpen_ThrowsInsteadOfSilentlySkipping()
    {
        var clock = new ControllableTimeProvider();
        const int maxFailures = 2;
        var composite = new CompositeSink(
            new[] { CreateFailingSink(), CreateFailingSink() },
            maxConsecutiveFailures: maxFailures,
            timeProvider: clock);

        for (var i = 0; i < maxFailures; i++)
            await AppendRejectedAsync(composite);

        composite.FailedSinkCount.Should().Be(2);

        // Both sinks are skipped now; the write still must not be reported as persisted.
        await AppendRejectedAsync(composite);
    }

    [Fact]
    public async Task FlushAsync_AllCircuitsOpen_Throws()
    {
        var clock = new ControllableTimeProvider();
        const int maxFailures = 2;
        var failingSink = CreateFailingSink();
        var composite = new CompositeSink(
            new[] { failingSink },
            maxConsecutiveFailures: maxFailures,
            timeProvider: clock);

        for (var i = 0; i < maxFailures; i++)
            await AppendRejectedAsync(composite);

        var act = () => composite.FlushAsync();

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*No storage sink accepted the flush*");
        _ = failingSink.DidNotReceive().FlushAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public void FailurePolicy_DefaultIsContinueOnPartialFailure()
    {
        var sink = Substitute.For<IStorageSink>();
        var composite = new CompositeSink(new[] { sink });
        composite.FailurePolicy.Should().Be(FailurePolicy.ContinueOnPartialFailure);
    }

    #endregion

    #region Recovery

    [Fact]
    public async Task CircuitBreaker_SuccessResetsConsecutiveFailures()
    {
        var clock = new ControllableTimeProvider();
        var callCount = 0;
        var sink = Substitute.For<IStorageSink>();
        // Fail first two calls, then succeed
        sink.AppendAsync(Arg.Any<MarketEvent>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                callCount++;
                if (callCount <= 2)
                    throw new InvalidOperationException("Transient failure");
                return ValueTask.CompletedTask;
            });

        var composite = new CompositeSink(
            new[] { sink },
            maxConsecutiveFailures: DefaultMaxFailures,
            timeProvider: clock);

        // Two failures
        await AppendRejectedAsync(composite);
        await AppendRejectedAsync(composite);
        composite.GetSinkHealthReport()[0].ConsecutiveFailures.Should().Be(2);

        // Third call succeeds
        await composite.AppendAsync(CreateTestEvent());
        composite.GetSinkHealthReport()[0].ConsecutiveFailures.Should().Be(0);
        composite.GetSinkHealthReport()[0].State.Should().Be(SinkHealthState.Healthy);

        // TotalFailures should still reflect the 2 past failures
        composite.GetSinkHealthReport()[0].TotalFailures.Should().Be(2);
    }

    #endregion

    #region OperationCanceledException passthrough

    [Fact]
    public async Task AppendAsync_OperationCanceledException_IsNotCaughtByCircuitBreaker()
    {
        var sink = Substitute.For<IStorageSink>();
        sink.AppendAsync(Arg.Any<MarketEvent>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException(new OperationCanceledException()));

        var composite = new CompositeSink(new[] { sink });

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            composite.AppendAsync(CreateTestEvent()).AsTask());

        // Should NOT count as a circuit breaker failure
        composite.AppendFailures.Should().Be(0);
    }

    #endregion

    #region Helpers

    /// <summary>Appends an event that no child sink accepts and asserts the composite reports it.</summary>
    private static async Task AppendRejectedAsync(CompositeSink composite)
    {
        var act = async () => await composite.AppendAsync(CreateTestEvent());
        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    private static IStorageSink CreateFailingSink()
    {
        var sink = Substitute.For<IStorageSink>();
        sink.AppendAsync(Arg.Any<MarketEvent>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException(new InvalidOperationException("Persistent sink failure")));
        return sink;
    }

    private static MarketEvent CreateTestEvent()
        => MarketEvent.Heartbeat(DateTimeOffset.UtcNow, "TEST");

    /// <summary>
    /// A controllable <see cref="TimeProvider"/> that allows tests to advance time
    /// deterministically, avoiding flaky timing-dependent tests.
    /// </summary>
    private sealed class ControllableTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow = new(2026, 1, 15, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan duration) => _utcNow += duration;

        public void SetUtcNow(DateTimeOffset value) => _utcNow = value;
    }

    #endregion
}
