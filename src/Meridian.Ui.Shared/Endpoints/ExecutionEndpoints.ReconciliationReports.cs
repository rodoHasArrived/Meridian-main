using System.Text.Json;
using Meridian.Identity.Auth;
using Meridian.Execution.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class ExecutionEndpoints
{
    private const int DefaultReconciliationReportLimit = 50;
    private const int MaxReconciliationReportLimit = 500;

    /// <summary>Read-only history of the broker reconciliation reports retained for one account.</summary>
    private static void MapReconciliationReportEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapGet("/accounts/{accountId}/reconciliation-reports", async (string accountId, int? limit, HttpContext context) =>
        {
            if (!EndpointAuthorization.TryGetPermissions(context, out _))
                return Results.Unauthorized();
            if (limit is < 1 or > MaxReconciliationReportLimit)
                return Results.Problem($"Specify a limit between 1 and {MaxReconciliationReportLimit}.", statusCode: StatusCodes.Status400BadRequest);

            if (Guid.TryParse(accountId, out var fundAccountId) && fundAccountId != Guid.Empty)
            {
                if (await RequireExecutionFundAccountAccessAsync(fundAccountId, UserPermission.ViewTrades, context, jsonOptions)
                    .ConfigureAwait(false) is { } failure)
                    return failure;
            }
            else if (!EndpointAuthorization.HasPermission(context, UserPermission.AdminMaintenance))
            {
                // A broker or default account id carries no account scope to check, so only an administrator reads it.
                return EndpointHelpers.Forbidden();
            }

            var store = context.RequestServices.GetService<IReconciliationReportStore>();
            if (store is null)
                return Results.Problem("Retained broker reconciliation is unavailable.", statusCode: StatusCodes.Status503ServiceUnavailable);

            var history = await store.ReadAsync(accountId, limit ?? DefaultReconciliationReportLimit, context.RequestAborted)
                .ConfigureAwait(false);
            return Results.Json(history, jsonOptions);
        })
        .WithName("GetExecutionAccountReconciliationReports").RequirePermission(UserPermission.ViewTrades)
        .Produces<ReconciliationReportHistory>(200)
        .Produces(400)
        .Produces(401)
        .Produces(403)
        .Produces(503);
    }
}
