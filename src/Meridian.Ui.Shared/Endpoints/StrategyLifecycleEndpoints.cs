using System.Text;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Identity.Auth;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Live;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// REST endpoints for querying and controlling the lifecycle of registered live strategies.
/// Exposes pause, explicit resume, stop, and status operations. Resume uses the engine's
/// retained execution context and does not accept replacement execution settings.
/// </summary>
public static class StrategyLifecycleEndpoints
{
    public static void MapStrategyLifecycleEndpoints(this WebApplication app, JsonSerializerOptions jsonOptions)
    {
        var group = app.MapGroup("/api/strategies").WithTags("Strategies");

        // --- Status queries ---

        group.MapGet("/status", (HttpContext context) =>
        {
            var manager = context.RequestServices.GetService<StrategyLifecycleManager>();
            if (manager is null)
                return Results.Problem("Strategy lifecycle manager is not active.", statusCode: StatusCodes.Status503ServiceUnavailable);

            var statuses = manager.GetStatuses();
            var result = statuses.Select(kvp => new StrategyStatusDto(kvp.Key, kvp.Value.ToString())).ToArray();
            return Results.Json(result, jsonOptions);
        })
        .WithName("GetAllStrategyStatuses").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<StrategyStatusDto[]>(200)
        .Produces(503);

        group.MapGet("/{strategyId}/status", (string strategyId, HttpContext context) =>
        {
            var manager = context.RequestServices.GetService<StrategyLifecycleManager>();
            if (manager is null)
                return Results.Problem("Strategy lifecycle manager is not active.", statusCode: StatusCodes.Status503ServiceUnavailable);

            var statuses = manager.GetStatuses();
            if (!statuses.TryGetValue(strategyId, out var status))
                return Results.NotFound(new { strategyId, error = "Strategy not registered." });

            return Results.Json(new StrategyStatusDto(strategyId, status.ToString()), jsonOptions);
        })
        .WithName("GetStrategyStatus").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<StrategyStatusDto>(200)
        .Produces(404)
        .Produces(503);

        // --- Intervention preview ---

        // Read-only. Requires the permission that sends the command, because the preview is the
        // operator's check before sending it. Counts are always reported; order rows follow the
        // same rule as GET /api/execution/orders, position rows need ViewTrades, and held-order
        // rows follow GET /api/risk/escalations.
        group.MapGet("/{strategyId}/intervention-preview", async (string strategyId, string? action, HttpContext context) =>
        {
            var manager = context.RequestServices.GetService<StrategyLifecycleManager>();
            if (manager is null)
                return Results.Problem("Strategy lifecycle manager is not active.", statusCode: StatusCodes.Status503ServiceUnavailable);

            var requested = action?.Trim().ToLowerInvariant();
            if (requested is not (StrategyInterventionTokens.ActionPause or StrategyInterventionTokens.ActionStop))
                return Results.BadRequest(new { error = "Query parameter 'action' must be 'pause' or 'stop'." });

            var services = context.RequestServices;
            var orderManager = services.GetService<IOrderManager>();
            var canViewTrades = EndpointAuthorization.HasPermission(context, UserPermission.ViewTrades);
            var approvalQueue = services.GetService<RiskEscalationQueueService>();
            IReadOnlySet<Guid> readableAccounts = new HashSet<Guid>();
            if (canViewTrades && orderManager is not null)
            {
                Guid[] scopedAccounts;
                try
                {
                    scopedAccounts = orderManager.GetOpenOrders()
                        .Where(order => order.IntentId.HasValue && order.FundAccountId.HasValue &&
                                        string.Equals(order.StrategyId, strategyId, StringComparison.Ordinal))
                        .Select(static order => order.FundAccountId!.Value).Distinct().ToArray();
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    // The service reports the order book as unavailable; no row is readable.
                    scopedAccounts = [];
                }

                readableAccounts = await EndpointAuthorization.AuthorizeScopedManyAsync(context, UserPermission.ViewTrades,
                    AccessScopeKindDto.Account, scopedAccounts, context.RequestAborted).ConfigureAwait(false);
            }

            // Held-order rows answer to the rule of GET /api/risk/escalations: ManageOrders, and
            // for an order bound to a fund account, ManageOrders on that account unless the caller
            // is an administrator. The approval identifier is never returned here.
            var canManageOrders = EndpointAuthorization.HasPermission(context, UserPermission.ManageOrders);
            var isAdmin = EndpointAuthorization.HasPermission(context, UserPermission.AdminMaintenance);
            IReadOnlySet<Guid> manageableAccounts = new HashSet<Guid>();
            if (canManageOrders && !isAdmin && approvalQueue is not null)
            {
                var heldAccounts = approvalQueue.GetUnresolved()
                    .Where(entry => entry.Request.FundAccountId.HasValue &&
                                    string.Equals(entry.Request.StrategyId, strategyId, StringComparison.Ordinal))
                    .Select(static entry => entry.Request.FundAccountId!.Value).Distinct().ToArray();
                manageableAccounts = await EndpointAuthorization.AuthorizeScopedManyAsync(context, UserPermission.ManageOrders,
                    AccessScopeKindDto.Account, heldAccounts, context.RequestAborted).ConfigureAwait(false);
            }

            // A run bound to a fund account exposes that account's orders and positions, so its
            // rows need the caller's access to that account, as the paper-session routes require.
            var runAccount = (await manager.GetControlSnapshotAsync(strategyId, context.RequestAborted).ConfigureAwait(false))
                ?.CurrentRun?.FundAccountId;
            var runAccountReadable = canViewTrades && (runAccount is not { } boundAccount ||
                await EndpointAuthorization.HasScopedPermissionAsync(context, UserPermission.ViewTrades,
                    AccessScopeKindDto.Account, boundAccount, context.RequestAborted).ConfigureAwait(false));

            var access = new StrategyInterventionReadAccess(
                order => runAccountReadable && (!order.IntentId.HasValue ||
                    (order.FundAccountId is { } account && readableAccounts.Contains(account))),
                runAccountReadable)
            {
                CanReadHeldOrder = entry => canManageOrders &&
                    (isAdmin || entry.Request.FundAccountId is not { } heldAccount || manageableAccounts.Contains(heldAccount))
            };
            var preview = await new StrategyInterventionPreviewService(
                    manager,
                    orderManager,
                    services.GetService<PortfolioRegistry>(),
                    services.GetService<StrategyLiveAuthorizationService>(),
                    services.GetService<TimeProvider>(),
                    services.GetService<PaperSessionPersistenceService>() is { } paperSessions
                        ? StrategyInterventionPreviewService.PaperRunBookFrom(paperSessions)
                        : null,
                    approvalQueue is null ? null : approvalQueue.GetUnresolved)
                .PreviewAsync(strategyId, requested, access, context.RequestAborted).ConfigureAwait(false);
            return preview is null
                ? Results.NotFound(new { strategyId, error = "Strategy not registered." })
                : Results.Json(preview, jsonOptions);
        })
        .WithName("PreviewStrategyIntervention").RequirePermission(UserPermission.ManageStrategies)
        .Produces<StrategyInterventionPreviewDto>(200)
        .Produces(400)
        .Produces(404)
        .Produces(503);

        // --- Lifecycle control ---

        group.MapPost("/{strategyId}/resume", async (string strategyId, HttpContext context) =>
        {
            var engine = context.RequestServices.GetService<LiveTradingEngine>();
            var repository = context.RequestServices.GetService<IStrategyRepository>();
            if (engine is null || repository is null)
                return ToEndpointFailureResult(
                    strategyId, "resume", OperationTerminalState.Blocked,
                    "The live trading engine is not active.", exception: null,
                    externalStateMayHaveChanged: false, StatusCodes.Status503ServiceUnavailable, jsonOptions);

            try
            {
                StrategyRunEntry? run;
                var requestedRunId = context.Request.Query["runId"].ToString();
                var pausedRunIds = engine.PausedRunIds;
                if (!string.IsNullOrWhiteSpace(requestedRunId))
                {
                    run = await repository.GetRunByIdAsync(requestedRunId, context.RequestAborted).ConfigureAwait(false);
                    if (run is null || !string.Equals(run.StrategyId, strategyId, StringComparison.Ordinal))
                        return ToEndpointFailureResult(
                            strategyId, "resume", OperationTerminalState.Blocked,
                            "The selected run is not retained for this strategy.", exception: null,
                            externalStateMayHaveChanged: false, StatusCodes.Status404NotFound, jsonOptions);

                    if (!pausedRunIds.Contains(run.RunId, StringComparer.Ordinal))
                        return ToEndpointFailureResult(
                            strategyId, "resume", OperationTerminalState.Blocked,
                            "The selected run is not paused on this engine.", exception: null,
                            externalStateMayHaveChanged: false, StatusCodes.Status409Conflict, jsonOptions);
                }
                else
                {
                    run = null;
                    foreach (var pausedRunId in pausedRunIds)
                    {
                        var candidate = await repository.GetRunByIdAsync(pausedRunId, context.RequestAborted).ConfigureAwait(false);
                        if (candidate is null || !string.Equals(candidate.StrategyId, strategyId, StringComparison.Ordinal) ||
                            candidate.EndedAt.HasValue || candidate.TerminalStatus != StrategyRunStatus.Paused)
                            continue;

                        if (run is not null)
                            return ToEndpointFailureResult(
                                strategyId, "resume", OperationTerminalState.Blocked,
                                "This strategy has multiple paused runs on this engine. Select one with ?runId=<retained-run-id>.",
                                exception: null, externalStateMayHaveChanged: false, StatusCodes.Status409Conflict, jsonOptions);
                        run = candidate;
                    }

                    if (run is null)
                    {
                        var retained = await repository.GetLatestRunAsync(strategyId, context.RequestAborted).ConfigureAwait(false);
                        return ToEndpointFailureResult(
                            strategyId, "resume", OperationTerminalState.Blocked,
                            retained is null ? "Strategy has no retained run." : "Strategy has no paused run on this engine.",
                            exception: null, externalStateMayHaveChanged: false,
                            retained is null ? StatusCodes.Status404NotFound : StatusCodes.Status409Conflict, jsonOptions);
                    }
                }

                var outcome = await engine.ResumeRunWithOutcomeAsync(run.RunId, context.RequestAborted).ConfigureAwait(false);
                return outcome is null
                    ? ToEndpointFailureResult(
                        strategyId, "resume", OperationTerminalState.Blocked,
                        "The retained run is not paused on this engine or the engine is shutting down.", exception: null,
                        externalStateMayHaveChanged: false, StatusCodes.Status409Conflict, jsonOptions)
                    : ToOperationResult(outcome, jsonOptions);
            }
            catch (InvalidOperationException ex)
            {
                return ToEndpointFailureResult(
                    strategyId, "resume", OperationTerminalState.Blocked, ex.Message, ex,
                    externalStateMayHaveChanged: false, StatusCodes.Status409Conflict, jsonOptions);
            }
            catch (OperationCanceledException ex)
            {
                return ToEndpointFailureResult(
                    strategyId, "resume", OperationTerminalState.Blocked,
                    "The resume request was cancelled before a retained terminal receipt was returned.", ex,
                    externalStateMayHaveChanged: true, StatusCodes.Status423Locked, jsonOptions);
            }
            catch (Exception ex)
            {
                return ToEndpointFailureResult(
                    strategyId, "resume", OperationTerminalState.Failed,
                    "The resume request failed before a retained terminal receipt was returned.", ex,
                    externalStateMayHaveChanged: true, StatusCodes.Status500InternalServerError, jsonOptions);
            }
        })
        .WithName("ResumeStrategy")
        .Produces<VerifiedOperationOutcome>(200)
        .Produces<VerifiedOperationOutcome>(409)
        .Produces<VerifiedOperationOutcome>(423)
        .Produces<VerifiedOperationOutcome>(404)
        .Produces<VerifiedOperationOutcome>(500)
        .Produces<VerifiedOperationOutcome>(503)
        .RequirePermission(UserPermission.ManageStrategies)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapPost("/{strategyId}/pause", async (string strategyId, HttpContext context) =>
        {
            var manager = context.RequestServices.GetService<StrategyLifecycleManager>();
            if (manager is null)
                return ToEndpointFailureResult(
                    strategyId,
                    "pause",
                    OperationTerminalState.Blocked,
                    "Strategy lifecycle manager is not active.",
                    exception: null,
                    externalStateMayHaveChanged: false,
                    StatusCodes.Status503ServiceUnavailable,
                    jsonOptions);

            if (!manager.GetStatuses().ContainsKey(strategyId))
                return ToEndpointFailureResult(
                    strategyId,
                    "pause",
                    OperationTerminalState.Blocked,
                    "Strategy is not registered.",
                    exception: null,
                    externalStateMayHaveChanged: false,
                    StatusCodes.Status404NotFound,
                    jsonOptions);

            try
            {
                var outcome = await manager.PauseAsync(strategyId, context.RequestAborted).ConfigureAwait(false);
                return ToOperationResult(outcome, jsonOptions);
            }
            catch (InvalidOperationException ex)
            {
                return ToEndpointFailureResult(
                    strategyId,
                    "pause",
                    OperationTerminalState.Blocked,
                    ex.Message,
                    ex,
                    externalStateMayHaveChanged: false,
                    StatusCodes.Status409Conflict,
                    jsonOptions);
            }
            catch (OperationCanceledException ex)
            {
                return ToEndpointFailureResult(
                    strategyId,
                    "pause",
                    OperationTerminalState.Blocked,
                    "The pause request was cancelled before a retained terminal receipt was returned.",
                    ex,
                    externalStateMayHaveChanged: true,
                    StatusCodes.Status423Locked,
                    jsonOptions);
            }
            catch (Exception ex)
            {
                return ToEndpointFailureResult(
                    strategyId,
                    "pause",
                    OperationTerminalState.Failed,
                    "The pause request failed before a retained terminal receipt was returned.",
                    ex,
                    externalStateMayHaveChanged: true,
                    StatusCodes.Status500InternalServerError,
                    jsonOptions);
            }
        })
        .WithName("PauseStrategy")
        .Produces<VerifiedOperationOutcome>(200)
        .Produces<VerifiedOperationOutcome>(409)
        .Produces<VerifiedOperationOutcome>(423)
        .Produces<VerifiedOperationOutcome>(404)
        .Produces<VerifiedOperationOutcome>(500)
        .Produces<VerifiedOperationOutcome>(503)
        .Produces(404)
        .Produces(503)
        .RequirePermission(UserPermission.ManageStrategies)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapPost("/{strategyId}/stop", async (string strategyId, HttpContext context) =>
        {
            var manager = context.RequestServices.GetService<StrategyLifecycleManager>();
            if (manager is null)
                return ToEndpointFailureResult(
                    strategyId,
                    "stop",
                    OperationTerminalState.Blocked,
                    "Strategy lifecycle manager is not active.",
                    exception: null,
                    externalStateMayHaveChanged: false,
                    StatusCodes.Status503ServiceUnavailable,
                    jsonOptions);

            if (!manager.GetStatuses().ContainsKey(strategyId))
                return ToEndpointFailureResult(
                    strategyId,
                    "stop",
                    OperationTerminalState.Blocked,
                    "Strategy is not registered.",
                    exception: null,
                    externalStateMayHaveChanged: false,
                    StatusCodes.Status404NotFound,
                    jsonOptions);

            try
            {
                var outcome = await manager.StopAsync(strategyId, context.RequestAborted).ConfigureAwait(false);
                return ToOperationResult(outcome, jsonOptions);
            }
            catch (InvalidOperationException ex)
            {
                return ToEndpointFailureResult(
                    strategyId,
                    "stop",
                    OperationTerminalState.Blocked,
                    ex.Message,
                    ex,
                    externalStateMayHaveChanged: false,
                    StatusCodes.Status409Conflict,
                    jsonOptions);
            }
            catch (OperationCanceledException ex)
            {
                return ToEndpointFailureResult(
                    strategyId,
                    "stop",
                    OperationTerminalState.Blocked,
                    "The stop request was cancelled before a retained terminal receipt was returned.",
                    ex,
                    externalStateMayHaveChanged: true,
                    StatusCodes.Status423Locked,
                    jsonOptions);
            }
            catch (Exception ex)
            {
                return ToEndpointFailureResult(
                    strategyId,
                    "stop",
                    OperationTerminalState.Failed,
                    "The stop request failed before a retained terminal receipt was returned.",
                    ex,
                    externalStateMayHaveChanged: true,
                    StatusCodes.Status500InternalServerError,
                    jsonOptions);
            }
        })
        .WithName("StopStrategy")
        .Produces<VerifiedOperationOutcome>(200)
        .Produces<VerifiedOperationOutcome>(409)
        .Produces<VerifiedOperationOutcome>(423)
        .Produces<VerifiedOperationOutcome>(404)
        .Produces<VerifiedOperationOutcome>(500)
        .Produces<VerifiedOperationOutcome>(503)
        .Produces(404)
        .Produces(503)
        .RequirePermission(UserPermission.ManageStrategies)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapPost("/{strategyId}/reconcile", async (string strategyId, HttpContext context) =>
        {
            var manager = context.RequestServices.GetService<StrategyLifecycleManager>();
            if (manager is null)
                return ToEndpointFailureResult(
                    strategyId,
                    "reconcile",
                    OperationTerminalState.Blocked,
                    "Strategy lifecycle manager is not active.",
                    exception: null,
                    externalStateMayHaveChanged: false,
                    StatusCodes.Status503ServiceUnavailable,
                    jsonOptions);

            if (!manager.GetStatuses().ContainsKey(strategyId))
                return ToEndpointFailureResult(
                    strategyId,
                    "reconcile",
                    OperationTerminalState.Blocked,
                    "Strategy is not registered.",
                    exception: null,
                    externalStateMayHaveChanged: false,
                    StatusCodes.Status404NotFound,
                    jsonOptions);

            try
            {
                var outcome = await manager
                    .ReconcileExternalStateAsync(strategyId, context.RequestAborted)
                    .ConfigureAwait(false);
                return ToOperationResult(outcome, jsonOptions);
            }
            catch (InvalidOperationException ex)
            {
                return ToEndpointFailureResult(
                    strategyId,
                    "reconcile",
                    OperationTerminalState.Blocked,
                    ex.Message,
                    ex,
                    externalStateMayHaveChanged: false,
                    StatusCodes.Status409Conflict,
                    jsonOptions);
            }
            catch (OperationCanceledException ex)
            {
                return ToEndpointFailureResult(
                    strategyId,
                    "reconcile",
                    OperationTerminalState.Blocked,
                    "The reconciliation request was cancelled before a retained terminal receipt was returned.",
                    ex,
                    externalStateMayHaveChanged: true,
                    StatusCodes.Status423Locked,
                    jsonOptions);
            }
            catch (Exception ex)
            {
                return ToEndpointFailureResult(
                    strategyId,
                    "reconcile",
                    OperationTerminalState.Failed,
                    "The reconciliation request failed before a retained terminal receipt was returned.",
                    ex,
                    externalStateMayHaveChanged: true,
                    StatusCodes.Status500InternalServerError,
                    jsonOptions);
            }
        })
        .WithName("ReconcileStrategyLifecycle")
        .Produces<VerifiedOperationOutcome>(200)
        .Produces<VerifiedOperationOutcome>(409)
        .Produces<VerifiedOperationOutcome>(423)
        .Produces<VerifiedOperationOutcome>(404)
        .Produces<VerifiedOperationOutcome>(500)
        .Produces<VerifiedOperationOutcome>(503)
        .Produces(404)
        .Produces(503)
        .RequirePermission(UserPermission.ManageStrategies)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);
    }

    internal static IResult ToOperationResult(
        VerifiedOperationOutcome outcome,
        JsonSerializerOptions jsonOptions)
    {
        VerifiedOperationOutcomeValidator.ValidateAndThrow(outcome);
        var statusCode = outcome.State switch
        {
            OperationTerminalState.Succeeded or OperationTerminalState.CompletedWithWarnings =>
                StatusCodes.Status200OK,
            OperationTerminalState.Blocked => StatusCodes.Status423Locked,
            _ => StatusCodes.Status409Conflict
        };
        return Results.Json(outcome, jsonOptions, statusCode: statusCode);
    }

    internal static IResult ToEndpointFailureResult(
        string strategyId,
        string action,
        OperationTerminalState state,
        string message,
        Exception? exception,
        bool externalStateMayHaveChanged,
        int statusCode,
        JsonSerializerOptions jsonOptions) =>
        Results.Json(
            CreateEndpointFailureOutcome(
                strategyId,
                action,
                state,
                message,
                exception,
                externalStateMayHaveChanged),
            jsonOptions,
            statusCode: statusCode);

    internal static VerifiedOperationOutcome CreateEndpointFailureOutcome(
        string strategyId,
        string action,
        OperationTerminalState state,
        string message,
        Exception? exception,
        bool externalStateMayHaveChanged)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(strategyId);
        ArgumentException.ThrowIfNullOrWhiteSpace(action);
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        if (state is not (OperationTerminalState.Failed or OperationTerminalState.Blocked))
        {
            throw new ArgumentOutOfRangeException(
                nameof(state),
                state,
                "Endpoint failure receipts must be Failed or Blocked.");
        }

        var now = DateTimeOffset.UtcNow;
        var operationId = $"strategy-lifecycle:{action}:{strategyId}:{Guid.NewGuid():N}";
        var inputHash = HashText($"{strategyId}|{action}");
        var evidenceText = $"{operationId}|{state}|{exception?.GetType().FullName}|{message}";
        var evidence = new OperationEvidenceReference(
            $"{operationId}:endpoint-failure",
            "endpoint-failure",
            message,
            ContentHashSha256: HashText(evidenceText),
            CapturedAtUtc: now);
        var recovery = externalStateMayHaveChanged
            ? new OperationRecoveryAction(
                "reconcile-before-retry",
                "Reconcile before retry",
                "Do not repeat the lifecycle command. Inspect the strategy's external state and use reconciliation " +
                "to retain the observed result before deciding whether another command is safe.",
                Retryable: false,
                RequiresHumanAction: true,
                Route: $"/api/strategies/{Uri.EscapeDataString(strategyId)}/reconcile")
            : new OperationRecoveryAction(
                "resolve-prerequisite",
                "Resolve prerequisite",
                "Resolve the reported lifecycle prerequisite, refresh strategy status, and then retry the command.",
                Retryable: true,
                RequiresHumanAction: true,
                Route: "/strategy");
        recovery = recovery with { EvidenceIds = [evidence.EvidenceId] };

        return VerifiedOperationOutcomeValidator.ValidateAndThrow(new VerifiedOperationOutcome(
            operationId,
            $"strategy-lifecycle.{action}",
            state,
            now,
            now,
            1,
            operationId,
            inputHash,
            [new OperationPostcondition(
                "lifecycle-effect-confirmed",
                $"The {action} lifecycle effect was confirmed.",
                OperationPostconditionState.NotSatisfied,
                Required: true,
                EvidenceIds: [evidence.EvidenceId])],
            [evidence],
            [],
            [new OperationIssue(
                externalStateMayHaveChanged ? "external-state-requires-reconciliation" : "lifecycle-prerequisite",
                exception is null ? message : $"{message} {exception.Message}",
                OperationIssueSeverity.Error,
                exception?.GetType().FullName,
                evidence.EvidenceId)
            {
                IsBlocking = state == OperationTerminalState.Blocked
            }],
            [recovery]));
    }

    private static string HashText(string value) =>
        Sha256Digest.ComputeUtf8(value);
}

// --- DTOs ---

/// <summary>Snapshot of a strategy's current lifecycle state.</summary>
public sealed record StrategyStatusDto(string StrategyId, string Status);

/// <summary>Result of a lifecycle control action (pause/stop).</summary>
public sealed record StrategyActionResult(
    string StrategyId,
    string Action,
    bool Success,
    string? Reason);
