using FluentAssertions;
using Meridian.Application.Composition.Startup;
using Meridian.Contracts.Lifecycle;
using Meridian.Platform.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meridian.Tests.Platform.Diagnostics;

/// <summary>
/// Drives the real lifecycle coordinator and shutdown sequence, then checks what support reads.
/// </summary>
public sealed class ShutdownSequenceDiagnosticSnapshotTests
{
    [Fact]
    public void BeforeAnyShutdownRequest_IsUnavailable()
    {
        using var lifecycle = ApplicationLifecycleCoordinator.Create(Serilog.Core.Logger.None);

        Read(lifecycle).Should().Be(ShutdownSequenceDiagnosticSnapshot.Unavailable);
    }

    [Fact]
    public async Task WhileTheSequenceRuns_ReportsTheRequestWithoutCallerSuppliedText()
    {
        using var lifecycle = ApplicationLifecycleCoordinator.Create(Serilog.Core.Logger.None);
        var accepted = await lifecycle.RequestShutdownAsync(new LifecycleShutdownRequestDto
        {
            Reason = LifecycleShutdownReason.Restart,
            Detail = "free-text detail",
            RequestedBy = "requester"
        });
        lifecycle.AdvanceShutdown(LifecycleShutdownStage.Draining);

        var snapshot = Read(lifecycle);

        snapshot.Available.Should().BeTrue();
        snapshot.Status.Should().Be("Started");
        snapshot.CorrelationId.Should().Be(accepted.OperationId);
        snapshot.Reason.Should().Be("Restart");
        snapshot.StartedAtUtc.Should().Be(accepted.RequestedAtUtc);
        snapshot.CompletedAtUtc.Should().BeNull();
        snapshot.IncompleteFlushCount.Should().BeNull();
        snapshot.WarningSummary.Should().BeEmpty();
        snapshot.ToString().Should().NotContain("free-text detail").And.NotContain("requester");
    }

    [Fact]
    public async Task AllParticipantsSucceed_ReportsCompletedWithoutWarnings()
    {
        using var lifecycle = await RunSequenceAsync(
            new Participant("pipeline", LifecycleShutdownStage.Draining),
            new Participant("journal", LifecycleShutdownStage.Flushing));

        var snapshot = Read(lifecycle);

        snapshot.Status.Should().Be("Completed");
        snapshot.CompletedAtUtc.Should().NotBeNull();
        snapshot.DurationMs.Should().BeGreaterThanOrEqualTo(0);
        snapshot.FlushableComponentCount.Should().Be(2);
        snapshot.IncompleteFlushCount.Should().Be(0);
        snapshot.WarningCount.Should().Be(0);
    }

    [Fact]
    public async Task ParticipantsTimeOutAndFail_ReportsWhichDataMayNotBeFlushed()
    {
        using var lifecycle = await RunSequenceAsync(
            new Participant("pipeline", LifecycleShutdownStage.Draining, Critical: true, Hang: true),
            new Participant("journal", LifecycleShutdownStage.Flushing, Failure: new IOException("raw path")),
            new Participant("notifier", LifecycleShutdownStage.ReleasingHost, Failure: new IOException("raw path")));

        var snapshot = Read(lifecycle);

        snapshot.Status.Should().Be("Failed", "a critical participant did not finish");
        snapshot.FlushTimeoutOccurred.Should().BeTrue();
        snapshot.FlushableComponentCount.Should().Be(2);
        snapshot.IncompleteFlushCount.Should().Be(2, "the notifier holds no buffered data");
        snapshot.WarningCount.Should().Be(3);
        snapshot.WarningSummary.Should().HaveCount(3);
        snapshot.WarningSummary[0].Should().StartWith("pipeline: TimedOut");
        snapshot.WarningSummary[1].Should().Be("journal: Failed (IOException)");
    }

    [Fact]
    public async Task DrainFailsAndReceiptCannotBeWritten_DoesNotClaimDataWasFlushed()
    {
        using var lifecycle = ApplicationLifecycleCoordinator.Create(Serilog.Core.Logger.None);
        await lifecycle.RequestShutdownAsync(
            new LifecycleShutdownRequestDto { Reason = LifecycleShutdownReason.Operator });
        var sequence = CreateSequence(
            lifecycle,
            new ReceiptStore(new IOException("disk full")),
            new Participant("pipeline", LifecycleShutdownStage.Draining, Critical: true, Failure: new IOException("disk full")));
        using var host = new LifecycleControlPlaneHostedService(
            lifecycle, sequence, NullLogger<LifecycleControlPlaneHostedService>.Instance);
        await host.StartAsync(CancellationToken.None);
        await host.StopAsync(CancellationToken.None);

        var snapshot = Read(lifecycle);

        snapshot.Status.Should().Be("Failed");
        snapshot.CompletedAtUtc.Should().BeNull();
        snapshot.IncompleteFlushCount.Should().BeNull("no receipt says what was flushed");
        snapshot.FlushTimeoutOccurred.Should().BeNull();
        snapshot.FlushableComponentCount.Should().BeNull();
        snapshot.WarningSummary.Should().Equal("Failed: Failed (IOException)");
    }

    private static ShutdownSequenceDiagnosticSnapshot Read(IRuntimeLifecycleControlPlane lifecycle) =>
        ShutdownSequenceDiagnosticSnapshot.FromLifecycle(
            lifecycle.ActiveShutdownOperation,
            lifecycle.LatestShutdownReceipt);

    private static async Task<ApplicationLifecycleCoordinator> RunSequenceAsync(
        params IRuntimeShutdownParticipant[] participants)
    {
        var lifecycle = ApplicationLifecycleCoordinator.Create(Serilog.Core.Logger.None);
        await lifecycle.RequestShutdownAsync(
            new LifecycleShutdownRequestDto { Reason = LifecycleShutdownReason.Operator });
        await CreateSequence(lifecycle, new ReceiptStore(), participants).ExecuteAsync();
        return lifecycle;
    }

    private static RuntimeShutdownSequence CreateSequence(
        IRuntimeLifecycleControlPlane lifecycle,
        ILifecycleReceiptStore receipts,
        params IRuntimeShutdownParticipant[] participants) =>
        new(
            lifecycle,
            receipts,
            participants,
            new RuntimeShutdownOptions { ParticipantTimeout = TimeSpan.FromMilliseconds(100) },
            NullLogger<RuntimeShutdownSequence>.Instance);

    private sealed record Participant(
        string Id,
        LifecycleShutdownStage Stage,
        bool Critical = false,
        bool Hang = false,
        Exception? Failure = null) : IRuntimeShutdownParticipant
    {
        public int Order => 0;
        public bool IsCritical => Critical;

        public async ValueTask ExecuteAsync(CancellationToken ct)
        {
            if (Hang)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }

            if (Failure is not null)
            {
                throw Failure;
            }
        }
    }

    private sealed class ReceiptStore(Exception? failure = null) : ILifecycleReceiptStore
    {
        public ValueTask WriteHostReceiptAsync(LifecycleShutdownReceiptDto receipt, CancellationToken ct = default)
            => failure is null ? ValueTask.CompletedTask : ValueTask.FromException(failure);

        public ValueTask<LifecycleShutdownReceiptDto?> ReadLatestHostReceiptAsync(CancellationToken ct = default)
            => ValueTask.FromResult<LifecycleShutdownReceiptDto?>(null);

        public ValueTask WriteSessionReceiptAsync(LifecycleSessionReceiptDto receipt, CancellationToken ct = default)
            => ValueTask.CompletedTask;
    }
}
