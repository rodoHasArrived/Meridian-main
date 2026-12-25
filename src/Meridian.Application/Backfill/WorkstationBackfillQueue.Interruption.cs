using System.Text.Json;
using Meridian.Application.Scheduling;
using Meridian.Contracts.Backfill;
using Meridian.Contracts.Integrity;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.Backfill;

public sealed partial class WorkstationBackfillQueue
{
    /// <summary>
    /// Describes what an interrupted job left uncovered. Returns null when the tenant has no such
    /// interrupted job. Reads stored coverage only; it never submits anything.
    /// </summary>
    public async Task<BackfillInterruptionRecovery?> GetInterruptionAsync(string executionId, string tenantId, CancellationToken ct = default) =>
        FindInterrupted(executionId, tenantId) is { } execution
            ? (await AssessInterruptionAsync(execution, ct).ConfigureAwait(false)).Recovery
            : null;

    /// <summary>
    /// Queues the reviewed missing ranges once, through the same admission as any other submission. A
    /// repeated confirmation returns the job already queued.
    /// </summary>
    /// <exception cref="BackfillSubmissionConflictException">The missing ranges are not the ones that were reviewed, or cannot be determined.</exception>
    public async Task<BackfillInterruptionRecovery?> ResubmitInterruptedAsync(
        string executionId, string tenantId, string confirmationCode, CancellationToken ct = default)
    {
        if (FindInterrupted(executionId, tenantId) is not { } execution)
            return null;

        var (recovery, request) = await AssessInterruptionAsync(execution, ct).ConfigureAwait(false);
        if (recovery.State == BackfillInterruptionState.AlreadyResubmitted)
            return recovery;
        if (request is null || !string.Equals(recovery.ConfirmationCode, confirmationCode, StringComparison.Ordinal))
            throw new BackfillSubmissionConflictException("What is missing has changed or cannot be read. Review it again before submitting.");

        await SubmitAsync(ResubmissionId(execution), tenantId, request, runAt: null,
            execution.WorkstationSubmission!.AlternativeFor, ct).ConfigureAwait(false);
        return (await AssessInterruptionAsync(execution, ct).ConfigureAwait(false)).Recovery;
    }

    private BackfillExecutionLog? FindInterrupted(string executionId, string tenantId) =>
        history.GetVisibleExecution(executionId, tenantId) is { InterruptedByRestart: true, WorkstationSubmission: not null } execution
            ? execution
            : null;

    private async Task<(BackfillInterruptionRecovery Recovery, BackfillRequest? Request)> AssessInterruptionAsync(
        BackfillExecutionLog execution, CancellationToken ct)
    {
        var submission = execution.WorkstationSubmission!;
        var id = execution.ExecutionId;
        if (history.GetExecution(ResubmissionId(execution).ToString("N")) is { } resubmitted)
        {
            var status = GetStatus(resubmitted, _clock.GetUtcNow());
            return (new(id, BackfillInterruptionState.AlreadyResubmitted, "The missing dates were already submitted as another job.", [],
                ResubmissionId: resubmitted.ExecutionId, ResubmissionStatus: status), null);
        }

        IReadOnlyList<BackfillUncoveredRange> ranges;
        try
        {
            ranges = await coordinator.ReadUncoveredRangesAsync(submission.Request, submission.TenantId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or InvalidOperationException)
        {
            logger.LogWarning(ex, "Could not read stored coverage for interrupted backfill {ExecutionId}", id);
            return (new(id, BackfillInterruptionState.CoverageUnavailable,
                "Stored coverage for this job could not be read, so what is missing is unknown. Nothing was submitted.", []), null);
        }

        if (ranges.Count == 0)
        {
            return (new(id, BackfillInterruptionState.NothingMissing, submission.Request.ResumeFromCheckpoint
                ? "Every requested date is stored. There is nothing to submit again."
                : "Every requested date is stored, though some may have been stored before this job. This job was set to download stored dates again; preview a new backfill if you still need that.",
                []), null);
        }

        // A resumed run fetches only what coverage does not contain, so the outer bounds never widen the download.
        var request = submission.Request with
        {
            Symbols = ranges.Select(range => range.Symbol).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            From = ranges.Min(range => range.From),
            To = ranges.Max(range => range.To),
            ResumeFromCheckpoint = true
        };
        var code = Sha256Digest.ComputeUtf8(id + string.Concat(ranges.Select(range => $"|{range.Symbol}:{range.From:yyyy-MM-dd}:{range.To:yyyy-MM-dd}")));
        return (new(id, BackfillInterruptionState.RangesMissing,
            "The host stopped before these dates were stored. Dates when the market was closed may be included." +
            (submission.Request.ResumeFromCheckpoint ? "" :
                " This job was also set to download stored dates again. That may not have happened, and submitting these dates will not do it; preview a new backfill if you still need it."),
            ranges, code), request);
    }

    // One interrupted job has one possible resubmission, so a repeated click cannot queue the work twice.
    private static Guid ResubmissionId(BackfillExecutionLog execution) =>
        new(Sha256Digest.ComputeBytesUtf8("workstation-backfill-resubmission:" + execution.ExecutionId).AsSpan(0, 16));
}
