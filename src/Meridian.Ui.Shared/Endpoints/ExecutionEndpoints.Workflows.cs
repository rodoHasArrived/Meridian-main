using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Integrity;
using Meridian.Execution;
using Meridian.Execution.OrderManagement;
using Meridian.Execution.Sdk;
using Meridian.Execution.Services;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Serialization;
using Meridian.Ui.Shared.Services;
using Meridian.Ui.Shared.Streaming;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class ExecutionEndpoints
{
    private static void MapExecutionWorkflowEndpoints(WebApplication app, JsonSerializerOptions jsonOptions)
    {
        app.MapPost("/api/execution/orders/preview", async (JsonElement ticket, HttpContext context) =>
        {
            var (request, failure) = await AuthorizeTicketPreviewAsync(ticket, context, jsonOptions).ConfigureAwait(false);
            if (request is null)
                return failure!;
            var preview = context.RequestServices.GetService<IOrderPreviewService>();
            if (preview is null)
                return Results.StatusCode(503);
            var result = await preview.PreviewAsync(PreviewTerms(request), context.RequestAborted).ConfigureAwait(false);
            return Results.Json(result, ExecutionWorkflowJsonContext.Default.OrderPreviewResult);
        }).Accepts<OrderRequest>("application/json").RequirePermission(UserPermission.ManageOrders)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        // Looks for a smaller size that passes. Bounded, observation-only previews under the same checks as
        // the preview above. The answer carries no preview revision, so it cannot stand in for a review.
        app.MapPost(UiApiRoutes.ExecutionOrderPreviewSize, async (JsonElement ticket, HttpContext context) =>
        {
            var (request, failure) = await AuthorizeTicketPreviewAsync(ticket, context, jsonOptions).ConfigureAwait(false);
            if (request is null)
                return failure!;
            var preview = context.RequestServices.GetService<IOrderPreviewService>();
            if (preview is null)
                return Results.StatusCode(503);
            // Anything not known to be the local simulator is treated as having a broker account behind it.
            var simulated = context.RequestServices.GetService<IExecutionGateway>() is PaperTradingGateway;
            var suggestion = await OrderSizeSearch.FindAsync(preview, PreviewTerms(request), simulated, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(suggestion, ExecutionWorkflowJsonContext.Default.OrderSizeSuggestion);
        }).WithName("FindPassingOrderSize").Accepts<OrderRequest>("application/json").RequirePermission(UserPermission.ManageOrders)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<OrderSizeSuggestion>(200).Produces(400).Produces(403).Produces(429).Produces(503);

        var group = app.MapGroup("/api/execution/journal");
        app.MapGet("/api/execution/strategy-parity", async (Guid accountId, string runId, HttpContext context) =>
        {
            if (!EndpointAuthorization.HasPermission(context, UserPermission.ViewStrategies))
                return EndpointHelpers.Forbidden();
            if (await AuthorizeWorkflowRead(accountId, context, jsonOptions).ConfigureAwait(false) is { } failure)
                return failure;
            var report = await context.RequestServices.GetRequiredService<StrategyRunParityService>().GetAsync(accountId, runId, context.RequestAborted,
                context.RequestServices.GetService<ExecutionJournal>(), WorkflowScope(context)).ConfigureAwait(false);
            return report is null ? Results.NotFound() : Results.Json(report, ExecutionWorkflowJsonContext.Default.StrategyRunParityReport);
        }).RequirePermission(UserPermission.ViewStrategies);
        group.MapGet("/orders", async (Guid accountId, string? symbol, string? strategy, string? tag,
            DateTimeOffset? from, DateTimeOffset? to, string? status, int? take, HttpContext context) =>
        {
            if (await AuthorizeWorkflowRead(accountId, context, jsonOptions).ConfigureAwait(false) is { } failure)
                return failure;
            var journal = context.RequestServices.GetRequiredService<ExecutionJournal>();
            var orders = await journal.OrdersAsync(accountId, symbol, strategy, tag, from, to, Math.Clamp(take ?? 100, 1, 500), context.RequestAborted,
                scope: WorkflowScope(context), status: status).ConfigureAwait(false);
            return Results.Json(orders, ExecutionWorkflowJsonContext.Default.IReadOnlyListJournalOrder);
        }).RequirePermission(UserPermission.ViewTrades);
        group.MapGet("/orders/{orderId}", async (string orderId, Guid accountId, string? attemptId, HttpContext context) =>
        {
            if (await AuthorizeWorkflowRead(accountId, context, jsonOptions).ConfigureAwait(false) is { } failure)
                return failure;
            var journal = context.RequestServices.GetRequiredService<ExecutionJournal>();
            var orders = await journal.OrdersAsync(accountId, take: 1, ct: context.RequestAborted,
                scope: WorkflowScope(context), orderId: orderId, attemptId: attemptId).ConfigureAwait(false);
            var order = orders.FirstOrDefault(entry => entry.OrderId == orderId);
            return order is null ? Results.NotFound() : Results.Json(order, ExecutionWorkflowJsonContext.Default.JournalOrder);
        }).RequirePermission(UserPermission.ViewTrades);
        // One order's retained life, intent to booking, with an explicit "outcome unknown" stage when the
        // OMS holds the order as awaiting broker evidence. A read; it resolves and resends nothing.
        group.MapGet("/orders/{orderId}/timeline", async (string orderId, Guid accountId, string? attemptId, HttpContext context) =>
        {
            if (await AuthorizeWorkflowRead(accountId, context, jsonOptions).ConfigureAwait(false) is { } failure)
                return failure;
            var journal = context.RequestServices.GetRequiredService<ExecutionJournal>();
            var orders = await journal.OrdersAsync(accountId, take: 1, ct: context.RequestAborted,
                scope: WorkflowScope(context), orderId: orderId, attemptId: attemptId).ConfigureAwait(false);
            var order = orders.FirstOrDefault(entry => entry.OrderId == orderId);
            if (order is null)
                return Results.NotFound();
            var awaiting = context.RequestServices.GetService<IOrderManager>() is OrderManagementSystem oms
                ? TradingOperatorReadinessService.DescribeOrdersAwaitingBrokerEvidence(oms.GetOrdersAwaitingBrokerEvidence(accountId))
                    .FirstOrDefault(entry => entry.OrderId == orderId)
                : null;
            // The booking stage reads the ledger only for a caller who may; the rest of the timeline does not depend on it.
            var booking = order.FilledQuantity > 0m ? await LedgerEndpoints.ReadOrderBookingAsync(context, order).ConfigureAwait(false) : null;
            var time = context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
            var timeline = OrderTimelineProjection.Project(order,
                awaiting is null ? null : (awaiting.Uncertainty, awaiting.Detail), time.GetUtcNow(), booking);
            return Results.Json(timeline, ExecutionWorkflowJsonContext.Default.OrderTimelineDto);
        }).RequirePermission(UserPermission.ViewTrades);
        group.MapGet("/summary", async (Guid accountId, DateTimeOffset? from, DateTimeOffset? to, HttpContext context) =>
        {
            if (await AuthorizeWorkflowRead(accountId, context, jsonOptions).ConfigureAwait(false) is { } failure)
                return failure;
            var summary = await context.RequestServices.GetRequiredService<ExecutionJournal>().SummaryAsync(accountId, context.RequestAborted,
                scope: WorkflowScope(context), from: from, to: to).ConfigureAwait(false);
            return Results.Json(summary, ExecutionWorkflowJsonContext.Default.JournalSummary);
        }).RequirePermission(UserPermission.ViewTrades);
        group.MapGet("/execution-quality", async (Guid accountId, DateTimeOffset? from, DateTimeOffset? to, string? budgetBasisPoints,
            string? runId, HttpContext context) =>
        {
            if (await AuthorizeWorkflowRead(accountId, context, jsonOptions).ConfigureAwait(false) is { } failure)
                return failure;
            if (context.Request.Query.Any(parameter => parameter.Value.Count > 1))
                return Results.BadRequest("Supply each execution quality parameter only once.");
            if (runId is not null && string.IsNullOrWhiteSpace(runId))
                return Results.BadRequest("Supply a nonblank run ID or omit the filter.");
            if (from >= to)
                return Results.BadRequest("The start must precede the exclusive end.");

            decimal? budget = null;
            if (budgetBasisPoints is not null)
            {
                // Preserve zero as an explicit allowance. A malformed scenario must never become an unbudgeted read.
                var separator = budgetBasisPoints.IndexOf('.');
                if ((separator >= 0 && budgetBasisPoints.Length - separator - 1 > 24)
                    || !decimal.TryParse(budgetBasisPoints, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
                    || value is < 0m or > ExecutionJournal.MaxBudgetBasisPoints)
                    return Results.BadRequest($"Enter a budget from 0 to {ExecutionJournal.MaxBudgetBasisPoints} basis points with up to 24 decimal places.");
                budget = value;
            }
            var quality = await context.RequestServices.GetRequiredService<ExecutionJournal>().ExecutionQualityAsync(accountId, context.RequestAborted,
                scope: WorkflowScope(context), from: from, to: to, budgetBasisPoints: budget, runId: runId).ConfigureAwait(false);
            return Results.Json(quality, ExecutionWorkflowJsonContext.Default.JournalExecutionQuality);
        }).RequirePermission(UserPermission.ViewTrades);

        app.MapGet("/api/execution/notifications", async (Guid accountId, HttpContext context) =>
        {
            if (await AuthorizeWorkflowRead(accountId, context, jsonOptions).ConfigureAwait(false) is { } failure)
                return failure;
            var scope = WorkflowScope(context);
            var notifications = await context.RequestServices.GetRequiredService<ExecutionAlertService>()
                .NotificationsAsync(accountId, scope, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(notifications, ExecutionWorkflowJsonContext.Default.IReadOnlyListExecutionNotification);
        }).RequirePermission(UserPermission.ViewTrades);

        app.MapGet("/api/execution/notifications/stream", async (Guid accountId, HttpContext context) =>
        {
            if (await AuthorizeWorkflowRead(accountId, context, jsonOptions).ConfigureAwait(false) is { } failure)
            { await failure.ExecuteAsync(context).ConfigureAwait(false); return; }
            var worker = context.RequestServices.GetRequiredService<ExecutionWorkflowWorker>();
            var alerts = context.RequestServices.GetRequiredService<ExecutionAlertService>();
            var initialScope = WorkflowScope(context);
            var registry = context.RequestServices.GetRequiredService<StreamConnectionRegistry>();
            var sessionId = StreamEndpointHelpers.ResolveStreamSessionId(context);
            if (!registry.TryReserve(sessionId))
            { context.Response.StatusCode = 429; return; }
            context.Response.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-cache";
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
            try
            {
                do
                {
                    if (await AuthorizeWorkflowRead(accountId, context, jsonOptions).ConfigureAwait(false) is not null)
                        break;
                    if (worker.Scope is not { } scope || scope != initialScope)
                        break;
                    var notifications = await alerts.NotificationsAsync(accountId, scope, context.RequestAborted).ConfigureAwait(false);
                    var data = JsonSerializer.Serialize(notifications, ExecutionWorkflowJsonContext.Default.IReadOnlyListExecutionNotification);
                    await context.Response.WriteAsync($"event: execution-notifications\ndata: {data}\n\n", context.RequestAborted).ConfigureAwait(false);
                    await context.Response.Body.FlushAsync(context.RequestAborted).ConfigureAwait(false);
                } while (await timer.WaitForNextTickAsync(context.RequestAborted).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
            finally { registry.Release(sessionId); }
        }).RequirePermission(UserPermission.ViewTrades);

        app.MapGet("/api/execution/alert-settings", async (Guid accountId, HttpContext context) =>
        {
            if (!EndpointAuthorization.HasPermission(context, UserPermission.ModifyConfig))
                return EndpointHelpers.Forbidden();
            if (await AuthorizeWorkflowRead(accountId, context, jsonOptions).ConfigureAwait(false) is { } failure)
                return failure;
            var scope = WorkflowScope(context);
            var settings = await context.RequestServices.GetRequiredService<ExecutionAlertService>().SettingsAsync(accountId, scope, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(settings, ExecutionWorkflowJsonContext.Default.ExecutionAlertSettings);
        }).RequirePermission(UserPermission.ModifyConfig);
        app.MapPost("/api/execution/alert-settings", async (ExecutionAlertSettings settings, HttpContext context) =>
        {
            if (!EndpointAuthorization.HasPermission(context, UserPermission.ModifyConfig))
                return EndpointHelpers.Forbidden();
            if (!HasExecutionTradingPermission(context, UserPermission.ManageOrders))
                return EndpointHelpers.Forbidden();
            if (await RequireExecutionFundAccountAccessAsync(settings.AccountId, UserPermission.ManageOrders, context, jsonOptions).ConfigureAwait(false) is { } failure)
                return failure;
            var scope = context.RequestServices.GetRequiredService<ExecutionWorkflowWorker>().Scope;
            if (scope is null)
                return Results.StatusCode(503);
            try
            { await context.RequestServices.GetRequiredService<ExecutionAlertService>().SaveSettingsAsync(settings, scope, context.RequestAborted).ConfigureAwait(false); }
            catch (ArgumentException ex) { return Results.BadRequest(ex.Message); }
            return Results.NoContent();
        }).RequirePermission(UserPermission.ModifyConfig).RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);
    }

    private const string WorkflowScopeKey = "Meridian.ExecutionWorkflowScope";
    private static string WorkflowScope(HttpContext context) => (string)context.Items[WorkflowScopeKey]!;

    private static async Task<IResult?> AuthorizeWorkflowRead(Guid accountId, HttpContext context, JsonSerializerOptions options)
    {
        if (!HasExecutionTradingPermission(context, UserPermission.ViewTrades))
            return EndpointHelpers.Forbidden();
        var failure = await RequireExecutionFundAccountAccessAsync(accountId, UserPermission.ViewTrades, context, options).ConfigureAwait(false);
        if (failure is not null)
            return failure;
        var scope = context.RequestServices.GetRequiredService<ExecutionWorkflowWorker>().Scope;
        if (scope is null)
            return Results.StatusCode(503);
        context.Items[WorkflowScopeKey] = scope;
        return null;
    }

    /// <summary>Every check a ticket preview makes before it reads the account's book. A null request carries its refusal.</summary>
    private static async Task<(OrderRequest? Request, IResult? Failure)> AuthorizeTicketPreviewAsync(
        JsonElement ticket, HttpContext context, JsonSerializerOptions jsonOptions)
    {
        if (!HasExecutionTradingPermission(context, UserPermission.ManageOrders))
            return (null, EndpointHelpers.Forbidden());
        if (!TryReadTicket(ticket, out var request))
            return (null, InvalidTicketBinding(jsonOptions));
        if (!string.IsNullOrWhiteSpace(context.Request.Query["paperSessionId"]))
            return (null, Results.BadRequest("Ticket previews apply only to the account default paper session."));
        if (request.FundAccountId is not { } account || account == Guid.Empty)
            return (null, Results.BadRequest("Select an execution account before previewing."));
        if (await RequireExecutionFundAccountAccessAsync(account, UserPermission.ManageOrders, context, jsonOptions).ConfigureAwait(false) is { } failure)
            return (null, failure);
        if (TryRejectClientControlledExecutionMetadata(request, jsonOptions) is { } metadataFailure)
            return (null, metadataFailure);
        if (RejectInvalidTicket(request, context, jsonOptions) is { } invalid)
            return (null, invalid);
        if (!await CanReadPreviewBookAsync(context, request.FundAccountId).ConfigureAwait(false))
            return (null, ExecutionFundAccountForbidden(jsonOptions));
        return (request, null);
    }

    private const string PreviewRevisionHeader = "X-Meridian-Preview-Revision";

    // Replay IDs and optional audit annotations can be supplied after review. Exclude them
    // from both reads, while preserving the original submission (and its client order ID).
    private static OrderRequest PreviewTerms(OrderRequest request)
    {
        var metadata = request.Metadata?.Where(pair => !string.Equals(pair.Key,
                ExecutionOrderMetadataPolicy.OperatorRationaleKey, StringComparison.OrdinalIgnoreCase))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        return request with { IntentId = null, Metadata = metadata is { Count: > 0 } ? metadata : null };
    }

    private static async Task<bool> CanReadPreviewBookAsync(HttpContext context, Guid? account) =>
        context.RequestServices.GetService<IOrderManager>() is not OrderManagementSystem { ScopedPaperBook: { } paper }
        || account == paper.FundAccountId && await CanAccessScopedPaperBookAsync(context, paper, UserPermission.ViewTrades).ConfigureAwait(false);

    // A reviewed browser ticket opts into an additional refusal, never additional authority.
    // The OMS still repeats its admission and risk checks for all clients, including legacy ones.
    private static async Task<IResult?> RejectChangedPreviewAsync(
        OrderRequest request, HttpContext context, JsonSerializerOptions jsonOptions)
    {
        if (!context.Request.Headers.TryGetValue(PreviewRevisionHeader, out var supplied))
            return null;
        if (!await CanReadPreviewBookAsync(context, request.FundAccountId).ConfigureAwait(false))
            return ExecutionFundAccountForbidden(jsonOptions);

        // The preview covers the default account book. A different journal/session target
        // was never reviewed, even if it belongs to the same authorized account.
        if (string.IsNullOrWhiteSpace(context.Request.Query["paperSessionId"]) &&
            supplied.Count == 1 && Sha256Digest.IsCanonical(supplied[0]) &&
            context.RequestServices.GetService<IOrderPreviewService>() is { } service)
        {
            try
            {
                var refreshed = await service.PreviewAsync(PreviewTerms(request), context.RequestAborted).ConfigureAwait(false);
                var now = (context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
                if (refreshed.CanSubmit && refreshed.Impact is { } impact &&
                    impact.FundAccountId == request.FundAccountId && refreshed.EvaluatedAt <= now &&
                    refreshed.ExpiresAt > now && Sha256Digest.FixedEquals(impact.Revision, supplied[0]))
                    return null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !context.RequestAborted.IsCancellationRequested)
            {
                GetLogger(context.RequestServices).LogWarning(ex, "Could not verify the reviewed order before dispatch.");
            }
        }

        const string detail = "Order evidence changed, expired or could not be verified. Run the checks again and review before submitting.";
        return Results.Problem(statusCode: StatusCodes.Status409Conflict,
            type: "https://meridian.io/errors/execution-preview-changed", detail: detail,
            extensions: new Dictionary<string, object?>
            {
                ["orderId"] = request.ClientOrderId ?? "blocked",
                ["success"] = false,
                ["errorMessage"] = detail,
                ["intentId"] = request.IntentId,
                ["intentStatus"] = request.IntentId.HasValue ? OrderIntentStatus.Blocked : null
            });
    }
}
