using System.Text.Json;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// The operator kill switch (opening the circuit breaker) and its reset (closing it).
/// </summary>
public static partial class ExecutionEndpoints
{
    /// <summary>Problem type returned when a reset is refused over an unresolved kill-switch sweep.</summary>
    public const string UnresolvedKillSwitchSweepProblemType = "urn:meridian:execution:unresolved-kill-switch-sweep";

    /// <summary>Problem type returned when the halt a reset examined is no longer the current one.</summary>
    public const string CircuitBreakerChangedProblemType = "urn:meridian:execution:circuit-breaker-changed";

    /// <summary>Longest reason the breaker endpoint accepts.</summary>
    public const int CircuitBreakerReasonMaxLength = 1000;

    // How far back the reset guard reads the audit trail for the sweep that followed the open.
    private const int CircuitBreakerSweepAuditLookback = 500;

    /// <summary>
    /// Opening the breaker is the kill switch: beyond blocking new submissions it must sweep the
    /// open book, or resting orders keep filling while routing is "halted".
    /// <para>
    /// Neither the open nor the sweep honours the request's cancellation. A browser tab closing, or a
    /// proxy timing out, between the durable flip and the sweep used to leave the breaker open over a
    /// book nobody cancelled; one closing during the flip rolled the halt back altogether. The risk
    /// engine's automated trip already runs both on <see cref="CancellationToken.None"/>; the operator
    /// path is held to the same standard. If the open cannot be saved, the breaker is held open in
    /// memory and a pending-trip marker is written, and the sweep still runs.
    /// </para>
    /// </summary>
    private static async Task<IResult> OpenCircuitBreakerAsync(
        HttpContext context,
        ExecutionOperatorControlService controls,
        UpdateExecutionCircuitBreakerRequest request,
        string actor,
        JsonSerializerOptions jsonOptions)
    {
        if (request.Reason is { Length: > CircuitBreakerReasonMaxLength })
            return Results.BadRequest(new { error = $"Reason must be at most {CircuitBreakerReasonMaxLength} characters." });

        var logger = GetLogger(context.RequestServices);
        var auditTrail = context.RequestServices.GetService<ExecutionAuditTrailService>();
        var opened = await controls
            .OpenCircuitBreakerFailClosedAsync(request.Reason, actor, request.CorrelationId)
            .ConfigureAwait(false);

        if (!opened.Persisted && auditTrail is not null)
        {
            await TryRecordAsync(logger, () => auditTrail.RecordAsync(
                    "controls",
                    "CircuitBreakerOpenNotPersisted",
                    "Failed",
                    actor: actor,
                    correlationId: request.CorrelationId,
                    message: opened.MarkerWritten
                        ? "The circuit breaker is open in memory and a pending-trip marker will reopen it after a restart, but the controls snapshot could not be saved."
                        : "The circuit breaker is open in memory only: neither the controls snapshot nor the pending-trip marker could be saved, so a restart would reopen routing.",
                    reason: opened.Error,
                    ct: CancellationToken.None))
                .ConfigureAwait(false);
        }

        KillSwitchSweepResult? sweepOutcome = null;
        if (context.RequestServices.GetService<IOrderManager>() is { } oms)
        {
            sweepOutcome = await SweepForKillSwitchAsync(context, oms, auditTrail, request, actor, opened.Snapshot.CircuitBreaker.ChangedAt).ConfigureAwait(false);
        }

        // The activation response carries what the sweep achieved. Returning the plain snapshot
        // either way meant a caller pulling the kill switch got an identical 200 whether the
        // book emptied or orders were still working.
        if (sweepOutcome is not null)
        {
            return Results.Json(
                ExecutionCircuitBreakerActivationResponse.From(opened.Snapshot, sweepOutcome) with
                {
                    HaltPersisted = opened.Persisted,
                    HaltPendingTripMarkerWritten = opened.Persisted ? null : opened.MarkerWritten
                },
                jsonOptions);
        }

        if (!opened.Persisted)
        {
            return Results.Problem(
                opened.MarkerWritten
                    ? "Order submission is halted, but the halt could not be saved; a pending-trip marker will reopen the breaker after a restart."
                    : "Order submission is halted in memory only; the halt could not be saved and a restart would reopen routing.",
                statusCode: StatusCodes.Status500InternalServerError);
        }

        return Results.Json(opened.Snapshot, jsonOptions);
    }

    private static async Task<KillSwitchSweepResult> SweepForKillSwitchAsync(
        HttpContext context,
        IOrderManager oms,
        ExecutionAuditTrailService? auditTrail,
        UpdateExecutionCircuitBreakerRequest request,
        string actor,
        DateTimeOffset? openedAt)
    {
        var logger = GetLogger(context.RequestServices);
        // A preliminary order listing can fail before cancel-all gets a chance to run.
        KillSwitchSweepResult sweep;
        string? failureReason = null;
        try
        {
            // A null sweep is an order manager that established nothing about the book. Fail
            // closed on it rather than dereferencing.
            var killSwitch = OrderSubmissionAuthority.ForKillSwitch(
                actor,
                string.IsNullOrWhiteSpace(request.CorrelationId) ? GenerateActionId() : request.CorrelationId);
            sweep = await oms.CancelAllAsync(new OrderCancelAllCommand(killSwitch), CancellationToken.None).ConfigureAwait(false)
                ?? KillSwitchSweepResult.Unestablished();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.LogError(
                ex,
                "Circuit breaker opened by {Actor} but the cancel-all sweep failed; open orders may remain working",
                actor);
            failureReason = ex.Message;
            sweep = KillSwitchSweepResult.Unestablished();
        }

        // Outcome, not invocation: a broker that merely refuses a cancellation does not throw.
        if (failureReason is null && sweep.RequiresOperatorAction)
        {
            logger.LogError(
                "Circuit breaker opened by {Actor} but the cancel-all sweep did not establish an empty broker book: {StillWorking} order(s) still working, broker view unavailable: {BrokerViewUnavailable}, broker listing uncertified: {BrokerListingUncertified}; manual cancellation or broker verification is required",
                actor,
                sweep.StillWorking.Count,
                sweep.BrokerViewUnavailable,
                sweep.BrokerListingUncertified);
        }
        else if (failureReason is null)
        {
            logger.LogInformation(
                "Circuit breaker opened by {Actor}; cancel-all emptied the book of {Count} open order(s)",
                actor, sweep.Requested);
        }

        if (auditTrail is not null)
        {
            await TryRecordAsync(logger, () => auditTrail.RecordAsync(
                    "controls",
                    ExecutionAuditTrailService.CircuitBreakerSweepAction,
                    failureReason is null ? sweep.Outcome.ToString() : "Failed",
                    actor: actor,
                    correlationId: request.CorrelationId,
                    message: failureReason is null
                        ? sweep.Describe()
                        : "Kill-switch cancel-all failed. Check the broker book because manual cancellation is required.",
                    reason: failureReason,
                    metadata: ExecutionAuditTrailService.CircuitBreakerSweepMetadata(
                        failureReason is not null || sweep.RequiresOperatorAction, openedAt),
                    ct: CancellationToken.None))
                .ConfigureAwait(false);
        }

        return sweep;
    }

    /// <summary>
    /// Closing the breaker lets order submission resume, so it is a governed decision: it needs a
    /// reason, and it is refused while the sweep that followed the open has not established an
    /// empty broker book, unless the operator explicitly acknowledges having verified the book.
    /// The acknowledgement is recorded with the reset.
    /// </summary>
    private static async Task<IResult> CloseCircuitBreakerAsync(
        HttpContext context,
        ExecutionOperatorControlService controls,
        UpdateExecutionCircuitBreakerRequest request,
        string actor,
        JsonSerializerOptions jsonOptions)
    {
        var reason = request.Reason?.Trim();
        if (string.IsNullOrEmpty(reason))
            return Results.BadRequest(new { error = "A reason is required to reset the execution circuit breaker." });
        if (reason.Length > CircuitBreakerReasonMaxLength)
            return Results.BadRequest(new { error = $"Reason must be at most {CircuitBreakerReasonMaxLength} characters." });

        var inspected = controls.GetSnapshot();
        var current = inspected.CircuitBreaker;
        var pendingTrip = controls.PendingTripRevision;
        var halt = FormattableString.Invariant($"{inspected.Version}/{current.ChangedAt?.UtcTicks}/{pendingTrip}");
        if (request.AcknowledgeUnresolvedSweep == true && !string.Equals(request.ReviewedHalt, halt, StringComparison.Ordinal))
        {
            return Results.Problem("Review the current halt before resetting it.",
                statusCode: StatusCodes.Status409Conflict,
                title: "The circuit breaker changed",
                type: CircuitBreakerChangedProblemType);
        }

        var unresolved = current.IsOpen
            ? await FindUnresolvedKillSwitchSweepAsync(context, current, context.RequestAborted).ConfigureAwait(false)
            : null;
        // A demanded halt whose save failed leaves a marker even while the breaker reads closed
        // (the automated trip's durable flip failed, for example). A reset would delete that marker,
        // so a restart before the risk engine's retry lands would lose the halt.
        if (unresolved is null && pendingTrip is not null)
            unresolved = "A circuit-breaker trip was demanded but never saved; its pending-trip marker is still on disk.";
        if (unresolved is not null && request.AcknowledgeUnresolvedSweep != true)
        {
            return Results.Problem(
                $"{unresolved} Verify the broker book, then reset again acknowledging the unresolved sweep.",
                statusCode: StatusCodes.Status409Conflict,
                title: "The last kill-switch sweep is unresolved",
                type: UnresolvedKillSwitchSweepProblemType,
                extensions: new Dictionary<string, object?> { ["reviewedHalt"] = halt });
        }

        // Require evidence of the override decision before releasing the halt.
        if (unresolved is not null)
        {
            var trail = context.RequestServices.GetService<ExecutionAuditTrailService>();
            if (trail is null)
                return Results.Problem("The override requires an execution audit trail.", statusCode: StatusCodes.Status503ServiceUnavailable);
            await trail.RecordAsync("controls", "CircuitBreakerOverrideRequested", "Acknowledged",
                actor: actor, correlationId: request.CorrelationId, message: unresolved, reason: reason,
                metadata: new Dictionary<string, string> { ["reviewedHalt"] = halt }, ct: CancellationToken.None)
                .ConfigureAwait(false);
        }

        // The reset is decided against the halt read above. If another open landed in between, this
        // reset was never about it: refuse rather than close a halt nobody examined. Past this point
        // the decision is committed, so the request's cancellation no longer applies.
        var snapshot = await controls
            .CloseCircuitBreakerIfCurrentAsync(current.IsOpen, current.ChangedAt, reason, actor, request.CorrelationId, pendingTrip, CancellationToken.None)
            .ConfigureAwait(false);
        if (snapshot is null)
        {
            return Results.Problem(
                "The circuit breaker changed while this reset was being checked. Review the current halt before resetting it.",
                statusCode: StatusCodes.Status409Conflict,
                title: "The circuit breaker changed",
                type: CircuitBreakerChangedProblemType);
        }

        if (unresolved is not null && context.RequestServices.GetService<ExecutionAuditTrailService>() is { } auditTrail)
        {
            await TryRecordAsync(GetLogger(context.RequestServices), () => auditTrail.RecordAsync(
                    "controls",
                    "CircuitBreakerClosedOverUnresolvedSweep",
                    "Acknowledged",
                    actor: actor,
                    correlationId: request.CorrelationId,
                    message: unresolved,
                    reason: reason,
                    ct: CancellationToken.None))
                .ConfigureAwait(false);
        }

        return Results.Json(snapshot, jsonOptions);
    }

    /// <summary>
    /// Why the sweep that followed the current open has not established an empty book, or null when
    /// it has or when the host has no order manager to sweep. A missing sweep record counts as
    /// unresolved: it is exactly what an interrupted kill switch, a restart into a pending trip, or a
    /// fail-closed snapshot load leaves behind.
    /// </summary>
    private static async Task<string?> FindUnresolvedKillSwitchSweepAsync(
        HttpContext context,
        ExecutionCircuitBreakerState breaker,
        CancellationToken ct)
    {
        if (context.RequestServices.GetService<IOrderManager>() is null)
            return null;

        var auditTrail = context.RequestServices.GetService<ExecutionAuditTrailService>();
        if (auditTrail is null)
            return "The execution audit trail is not available, so the outcome of the kill-switch sweep cannot be established.";

        var openedAt = breaker.ChangedAt ?? DateTimeOffset.MinValue;
        var entries = await auditTrail
            .GetRecentOrSinceAsync(CircuitBreakerSweepAuditLookback, openedAt, ct)
            .ConfigureAwait(false);
        var sweep = entries.FirstOrDefault(entry =>
            entry.OccurredAt >= openedAt
            && breaker.ChangedAt.HasValue
            && entry.Metadata is { } evidence
            && evidence.TryGetValue(ExecutionAuditTrailService.SweepOpenedAtKey, out var receipt)
            && receipt == openedAt.UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture)
            && string.Equals(entry.Action, ExecutionAuditTrailService.CircuitBreakerSweepAction, StringComparison.Ordinal));

        if (sweep is null)
        {
            return breaker.ChangedAt is { } changedAt
                ? $"No kill-switch sweep outcome was recorded after the breaker opened at {changedAt:O}."
                : "No kill-switch sweep outcome was recorded for the current halt.";
        }

        // A sweep record without the flag predates it and cannot say whether the broker book was
        // established empty (a Completed outcome over an uncertified listing still needed action),
        // so it counts as unresolved.
        var requiresAction = sweep.Metadata is not { } metadata
            || !metadata.TryGetValue(ExecutionAuditTrailService.RequiresOperatorActionKey, out var flag)
            || !string.Equals(flag, "false", StringComparison.OrdinalIgnoreCase);
        if (!requiresAction && string.Equals(sweep.Outcome, nameof(KillSwitchSweepOutcome.Completed), StringComparison.Ordinal))
            return null;

        return $"The kill-switch sweep at {sweep.OccurredAt:O} ended {sweep.Outcome} without establishing an empty broker book.";
    }

    private static async Task TryRecordAsync(ILogger logger, Func<Task> record)
    {
        try
        {
            await record().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogError(exception, "Circuit-breaker audit evidence could not be recorded");
        }
    }
}
