using System.Text.Json;
using Meridian.Application.Backfill;
using Meridian.Contracts.Api;
using Meridian.Contracts.Backfill;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class BackfillEndpoints
{
    private static void MapInterruption(RouteGroupBuilder group, JsonSerializerOptions json)
    {
        group.MapGet(UiApiRoutes.BackfillExecutionInterruption, async (string executionId, HttpContext context,
            [FromServices] WorkstationBackfillQueue? queue, CancellationToken ct) =>
        {
            if (queue is null)
                return ApiProblemDetails.ServiceUnavailable(context, "workstation backfill queue");
            if (HttpContextWorkstationTenantContextAccessor.Resolve(context).TenantId is not { } tenant)
                return Results.Forbid();
            var recovery = await queue.GetInterruptionAsync(executionId, tenant, ct).ConfigureAwait(false);
            return recovery is null
                ? ApiProblemDetails.NotFound(context, "No interrupted backfill was found with this ID.")
                : Results.Json(recovery, json);
        })
        .WithName("GetBackfillInterruption")
        .WithDescription("Shows which requested dates an interrupted workstation backfill left without stored coverage. Submits nothing.")
        .Produces<BackfillInterruptionRecovery>(200)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
        .RequireAnyPermission(UserPermission.ViewHistoricalData, UserPermission.TriggerBackfill);

        group.MapPost(UiApiRoutes.BackfillExecutionInterruption, async (string executionId, BackfillInterruptionConfirmation confirmation,
            HttpContext context, [FromServices] WorkstationBackfillQueue? queue, [FromServices] ILoggerFactory loggerFactory, CancellationToken ct) =>
        {
            if (queue is null)
                return ApiProblemDetails.ServiceUnavailable(context, "workstation backfill queue");
            if (HttpContextWorkstationTenantContextAccessor.Resolve(context).TenantId is not { } tenant)
                return Results.Forbid();
            if (string.IsNullOrWhiteSpace(confirmation.ConfirmationCode))
                return ApiProblemDetails.Validation(context, "confirmationCode", "Review the missing dates before submitting them.");
            try
            {
                var recovery = await queue.ResubmitInterruptedAsync(executionId, tenant, confirmation.ConfirmationCode, ct).ConfigureAwait(false);
                return recovery is null
                    ? ApiProblemDetails.NotFound(context, "No interrupted backfill was found with this ID.")
                    : Results.Json(recovery, json, statusCode: StatusCodes.Status202Accepted);
            }
            catch (BackfillSubmissionConflictException ex)
            {
                return ApiProblemDetails.Conflict(context, ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                return ApiProblemDetails.Validation(context, "request", ex.Message);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                loggerFactory.CreateLogger(nameof(BackfillEndpoints)).LogError(ex, "Could not retain the resubmission of an interrupted backfill.");
                return ApiProblemDetails.ServiceUnavailable(context, "backfill execution storage");
            }
        })
        .WithName("ResubmitInterruptedBackfill")
        .WithDescription("Queues the reviewed missing dates of an interrupted workstation backfill once, with the normal quota checks.")
        .Produces<BackfillInterruptionRecovery>(202)
        .ProducesValidationProblem()
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .RequirePermission(UserPermission.TriggerBackfill);
    }
}
