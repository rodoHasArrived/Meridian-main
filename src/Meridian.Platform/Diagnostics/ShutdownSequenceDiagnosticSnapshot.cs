using Meridian.Contracts.Lifecycle;

namespace Meridian.Platform.Diagnostics;

/// <summary>
/// Support view of the current process shutdown, projected from the runtime lifecycle control plane.
/// </summary>
/// <remarks>
/// The control plane holds the state in memory, so the view is available only from the shutdown
/// request until the process exits. The previous session's outcome is in the persisted host receipt.
/// Participant outcomes exist only in the receipt, so the flush fields are null, meaning not known,
/// until it is complete.
/// </remarks>
public sealed record ShutdownSequenceDiagnosticSnapshot(
    bool Available,
    string OperationName,
    string Status,
    string? CorrelationId,
    string? Reason,
    DateTimeOffset? StartedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    double? DurationMs,
    bool? FlushTimeoutOccurred,
    int? IncompleteFlushCount,
    int WarningCount,
    IReadOnlyList<string> WarningSummary,
    int? FlushableComponentCount,
    DateTimeOffset LastUpdatedAtUtc)
{
    private const string ShutdownOperationName = "runtime.shutdown.sequence";
    private const int MaxWarnings = 5;

    public static ShutdownSequenceDiagnosticSnapshot Unavailable { get; } = new(
        Available: false,
        OperationName: ShutdownOperationName,
        Status: "Unavailable",
        CorrelationId: null,
        Reason: null,
        StartedAtUtc: null,
        CompletedAtUtc: null,
        DurationMs: null,
        FlushTimeoutOccurred: null,
        IncompleteFlushCount: null,
        WarningCount: 0,
        WarningSummary: [],
        FlushableComponentCount: null,
        LastUpdatedAtUtc: DateTimeOffset.UnixEpoch);

    /// <summary>
    /// Projects the active shutdown operation and, once the sequence has finished, its receipt.
    /// The free-text request detail and requester are left out because callers supply them.
    /// </summary>
    public static ShutdownSequenceDiagnosticSnapshot FromLifecycle(
        LifecycleShutdownOperationDto? operation,
        LifecycleShutdownReceiptDto? receipt)
    {
        if (operation is null)
        {
            return Unavailable;
        }

        if (receipt is null || !string.Equals(receipt.OperationId, operation.OperationId, StringComparison.Ordinal))
        {
            return FromOperation(operation);
        }

        var incomplete = receipt.Participants
            .Where(static participant => participant.Outcome != LifecycleShutdownOutcome.Succeeded)
            .ToArray();

        return new ShutdownSequenceDiagnosticSnapshot(
            Available: true,
            OperationName: ShutdownOperationName,
            Status: receipt.Outcome switch
            {
                LifecycleShutdownOutcome.Succeeded or LifecycleShutdownOutcome.SucceededWithWarnings => "Completed",
                LifecycleShutdownOutcome.TimedOut => "TimedOut",
                _ => "Failed"
            },
            CorrelationId: receipt.OperationId,
            Reason: receipt.Reason.ToString(),
            StartedAtUtc: receipt.StartedAtUtc,
            CompletedAtUtc: receipt.CompletedAtUtc,
            DurationMs: (receipt.CompletedAtUtc - receipt.StartedAtUtc).TotalMilliseconds,
            FlushTimeoutOccurred: incomplete.Any(static participant =>
                FlushesData(participant) && participant.Outcome == LifecycleShutdownOutcome.TimedOut),
            IncompleteFlushCount: incomplete.Count(FlushesData),
            WarningCount: incomplete.Length,
            WarningSummary: incomplete
                .Take(MaxWarnings)
                .Select(static participant => Describe(participant.ParticipantId, participant.Outcome, participant.Message))
                .ToArray(),
            FlushableComponentCount: receipt.Participants.Count(FlushesData),
            LastUpdatedAtUtc: receipt.CompletedAtUtc);
    }

    private static ShutdownSequenceDiagnosticSnapshot FromOperation(LifecycleShutdownOperationDto operation)
    {
        // Without a receipt the sequence is still running, or it stopped before it could write one.
        var failedStages = operation.Stages
            .Where(static stage => stage.Outcome is LifecycleShutdownOutcome.Failed or LifecycleShutdownOutcome.TimedOut)
            .ToArray();

        return new ShutdownSequenceDiagnosticSnapshot(
            Available: true,
            OperationName: ShutdownOperationName,
            Status: operation.CurrentStage == LifecycleShutdownStage.Failed ? "Failed" : "Started",
            CorrelationId: operation.OperationId,
            Reason: operation.Reason.ToString(),
            StartedAtUtc: operation.RequestedAtUtc,
            CompletedAtUtc: null,
            DurationMs: null,
            FlushTimeoutOccurred: null,
            IncompleteFlushCount: null,
            WarningCount: failedStages.Length,
            WarningSummary: failedStages
                .Take(MaxWarnings)
                .Select(static stage => Describe(stage.Stage.ToString(), stage.Outcome, stage.Message))
                .ToArray(),
            FlushableComponentCount: null,
            LastUpdatedAtUtc: operation.Stages.Count > 0
                ? operation.Stages[^1].StartedAtUtc
                : operation.RequestedAtUtc);
    }

    /// <summary>
    /// Draining counts too: the event pipeline drains and flushes its storage sink in that stage.
    /// </summary>
    private static bool FlushesData(LifecycleShutdownParticipantReceiptDto participant) =>
        participant.Stage is LifecycleShutdownStage.Draining or LifecycleShutdownStage.Flushing;

    private static string Describe(string source, LifecycleShutdownOutcome outcome, string? message) =>
        string.IsNullOrWhiteSpace(message) ? $"{source}: {outcome}" : $"{source}: {outcome} ({message})";
}
