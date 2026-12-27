using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Plaid;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class PlaidEndpoints
{
    private static void MapPendingLinks(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapGet(UiApiRoutes.PlaidPendingLinks, (HttpContext context, IPlaidIngestionService service) =>
            PendingResultAsync(context, service, async links => Results.Json(
                await links.ListPendingAsync(context.RequestAborted).ConfigureAwait(false), jsonOptions)))
            .WithName("ListPlaidPendingLinks").RequireWorkstationTenantCompanyScope().RequireAuthenticatedSession()
            .RequireAnyPermission(UserPermission.ManageCredentials, UserPermission.AdminMaintenance)
            .Produces<PlaidPendingLinks>(200).Produces(403);

        group.MapPost(UiApiRoutes.PlaidRecoverPending, (string itemId, HttpContext context, IPlaidIngestionService service) =>
            PendingResultAsync(context, service, async links => Results.Json(
                await links.RecoverPendingAsync(itemId, context.RequestAborted).ConfigureAwait(false), jsonOptions)))
            .WithName("RecoverPendingPlaidItem").RequireWorkstationTenantCompanyScope().RequireAuthenticatedSession()
            .RequireAnyPermission(UserPermission.ManageCredentials, UserPermission.AdminMaintenance)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<PlaidPendingActionResult>(200).Produces(403).Produces(409);

        group.MapPost(UiApiRoutes.PlaidRemovePending, (string itemId, PlaidPendingRemovalRequest confirmation,
            HttpContext context, IPlaidIngestionService service) =>
            PendingResultAsync(context, service, async links => Results.Json(
                await links.RemovePendingAsync(itemId, confirmation, context.RequestAborted).ConfigureAwait(false), jsonOptions)))
            .WithName("RemovePendingPlaidItem").RequireWorkstationTenantCompanyScope().RequireAuthenticatedSession()
            .RequireAnyPermission(UserPermission.ManageCredentials, UserPermission.AdminMaintenance)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<PlaidPendingActionResult>(200).Produces(403).Produces(409);
    }

    private static async Task<IResult> PendingResultAsync(HttpContext context, IPlaidIngestionService service,
        Func<IPlaidPendingLinkService, Task<IResult>> action)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (service is not IPlaidPendingLinkService links)
            return Results.StatusCode(StatusCodes.Status501NotImplemented);
        try
        {
            return await action(links).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException)
        {
            return EndpointHelpers.Forbidden();
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or InvalidOperationException or
            IOException or HttpRequestException or OperationCanceledException or TimeoutException)
        {
            return Results.Conflict(new { error = "The bank action could not be confirmed. Refresh to check its retained status." });
        }
    }
}
