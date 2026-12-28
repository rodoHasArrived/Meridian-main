using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Execution;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class ExecutionEndpoints
{
    private const int MaxBrokerNotes = 200;

    /// <summary>Remarks appended beside an action or an unresolved order. None of them acts on an order or a control.</summary>
    private static void MapExecutionOperatorNoteEndpoints(WebApplication app, JsonSerializerOptions jsonOptions)
    {
        app.MapPost(UiApiRoutes.ExecutionActionReasons, async (OperatorActionReasonRequest request, HttpContext context) =>
        {
            if (!TryResolveActor(context, out var actor))
                return Results.Unauthorized();
            if (ReadNoteText(request.Reason) is not { } reason)
                return Results.BadRequest(new { error = $"Enter a reason of at most {ExecutionOperatorNotes.MaxTextLength} characters." });
            var actionId = request.ActionId?.Trim();
            if (string.IsNullOrEmpty(actionId) || actionId.Length > 128)
                return Results.BadRequest(new { error = "The action this reason is for is missing." });
            if (context.RequestServices.GetService<ExecutionAuditTrailService>() is not { } audit)
                return Results.Problem("The execution audit trail is not available.", statusCode: StatusCodes.Status503ServiceUnavailable);

            var action = await ExecutionOperatorNotes.FindOwnActionAsync(audit, actionId, actor, context.RequestAborted).ConfigureAwait(false);
            if (action is null)
                return Results.NotFound(new { error = "No kill switch or position close of yours was found for this action." });
            // Explaining an action needs what taking it needed.
            if (!HasExecutionTradingPermission(context, action.Action == ExecutionOperatorNotes.KillSwitchAction
                ? UserPermission.ManageOrders : UserPermission.ExecuteTrades))
                return EndpointHelpers.Forbidden();
            var recorded = await ExecutionOperatorNotes.RecordActionReasonAsync(audit, action, actionId, reason, actor, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(recorded, ExecutionWorkflowJsonContext.Default.OperatorActionReasonDto, statusCode: StatusCodes.Status201Created);
        }).WithName("RecordExecutionActionReason").RequireAnyPermission(UserPermission.ManageOrders, UserPermission.ExecuteTrades)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<OperatorActionReasonDto>(201).Produces(400).Produces(403).Produces(404).Produces(429).Produces(503);

        app.MapGet(UiApiRoutes.ExecutionBrokerNotes, async (Guid accountId, HttpContext context) =>
        {
            if (!HasExecutionTradingPermission(context, UserPermission.ViewTrades))
                return EndpointHelpers.Forbidden();
            if (await RequireExecutionFundAccountAccessAsync(accountId, UserPermission.ViewTrades, context, jsonOptions).ConfigureAwait(false) is { } failure)
                return failure;
            if (context.RequestServices.GetService<ExecutionAuditTrailService>() is not { } audit)
                return Results.Problem("The execution audit trail is not available.", statusCode: StatusCodes.Status503ServiceUnavailable);
            var notes = await ExecutionOperatorNotes.ReadBrokerNotesAsync(audit, accountId, MaxBrokerNotes, NoteNow(context), context.RequestAborted).ConfigureAwait(false);
            return Results.Json(notes, ExecutionWorkflowJsonContext.Default.BrokerOutcomeNotesDto);
        }).WithName("GetExecutionBrokerNotes").RequirePermission(UserPermission.ViewTrades)
            .Produces<BrokerOutcomeNotesDto>(200).Produces(403).Produces(503);

        app.MapPost(UiApiRoutes.ExecutionBrokerNotes, async (BrokerOutcomeNoteRequest request, HttpContext context) =>
        {
            if (!HasExecutionTradingPermission(context, UserPermission.ManageOrders))
                return EndpointHelpers.Forbidden();
            if (!TryResolveActor(context, out var actor))
                return Results.Unauthorized();
            if (await RequireExecutionFundAccountAccessAsync(request.AccountId, UserPermission.ManageOrders, context, jsonOptions).ConfigureAwait(false) is { } failure)
                return failure;
            if (ReadNoteText(request.Text) is not { } text)
                return Results.BadRequest(new { error = $"Enter what the broker said, in at most {ExecutionOperatorNotes.MaxTextLength} characters." });
            if (ExecutionOperatorNotes.NormalizeSource(request.Source) is not { } source)
                return Results.BadRequest(new { error = "Say whether this came by phone or from the broker's portal." });
            if (context.RequestServices.GetService<ExecutionAuditTrailService>() is not { } audit
                || context.RequestServices.GetService<IOrderManager>() is not OrderManagementSystem oms)
                return Results.Problem("Retained orders cannot be read from here.", statusCode: StatusCodes.Status503ServiceUnavailable);

            // Only an order this account still holds as unresolved. The list is read, never changed.
            var orderId = request.OrderId?.Trim();
            var awaiting = oms.GetOrdersAwaitingBrokerEvidence(request.AccountId)
                .FirstOrDefault(entry => string.Equals(entry.State.OrderId, orderId, StringComparison.Ordinal));
            if (awaiting is null)
                return Results.NotFound(new { error = "This order is not waiting for broker evidence on this account." });
            var allowance = TimeSpan.FromMinutes(1);
            if (request.ObservedAt is not { } observedAt || observedAt > NoteNow(context) + allowance || observedAt < awaiting.State.CreatedAt - allowance)
                return Results.BadRequest(new { error = "Enter when the broker said it: after the order was placed and not in the future." });

            var note = await ExecutionOperatorNotes.RecordBrokerNoteAsync(audit, request.AccountId, awaiting.State.OrderId, awaiting.State.Symbol,
                context.RequestServices.GetService<IExecutionGateway>()?.GatewayId, source, observedAt, text, actor, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(note, ExecutionWorkflowJsonContext.Default.BrokerOutcomeNoteDto, statusCode: StatusCodes.Status201Created);
        }).WithName("RecordExecutionBrokerNote").RequirePermission(UserPermission.ManageOrders)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<BrokerOutcomeNoteDto>(201).Produces(400).Produces(403).Produces(404).Produces(429).Produces(503);
    }

    private static DateTimeOffset NoteNow(HttpContext context) =>
        (context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();

    private static string? ReadNoteText(string? text) =>
        text?.Trim() is { Length: > 0 and <= ExecutionOperatorNotes.MaxTextLength } trimmed ? trimmed : null;
}
