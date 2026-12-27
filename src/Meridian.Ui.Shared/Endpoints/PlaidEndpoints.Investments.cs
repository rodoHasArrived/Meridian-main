using System.Text.Json;
using Meridian.Application.Integrations;
using Meridian.Contracts.Api;
using Meridian.Contracts.Plaid;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class PlaidEndpoints
{
    private static void MapInvestmentReviews(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapGet(UiApiRoutes.PlaidInvestmentReviews, (HttpContext context, CancellationToken ct) =>
            InvestmentResultAsync(context, async service => Results.Json(
                await service.ListAsync(ct).ConfigureAwait(false), jsonOptions)))
            .WithName("ListPlaidInvestmentReviews").RequireWorkstationTenantCompanyScope().RequireAuthenticatedSession()
            .RequireAnyPermission(UserPermission.ManageCredentials, UserPermission.AdminMaintenance)
            .Produces<IReadOnlyList<PlaidInvestmentReview>>(200).Produces(403);

        void MapAction(string route, string name, bool forget) =>
            group.MapPost(route, (string itemId, PlaidInvestmentAction request, HttpContext context) =>
                InvestmentResultAsync(context, async service =>
                {
                    await service.ApplyAsync(itemId, request, forget, context.RequestAborted).ConfigureAwait(false);
                    return Results.NoContent();
                }))
                .WithName(name).RequireWorkstationTenantCompanyScope().RequireAuthenticatedSession()
                .RequireAnyPermission(UserPermission.ManageCredentials, UserPermission.AdminMaintenance)
                .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
                .Produces(204).Produces(403).Produces(409);

        MapAction(UiApiRoutes.PlaidInvestmentReview, "ReadPlaidInvestmentReview", false);
        MapAction(UiApiRoutes.PlaidForgetInvestmentReview, "ForgetPlaidInvestmentReview", true);
    }

    private static async Task<IResult> InvestmentResultAsync(HttpContext context,
        Func<PlaidInvestmentReviewService, Task<IResult>> action)
    {
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            var service = context.RequestServices.GetService<PlaidInvestmentReviewService>();
            return service is null ? Results.StatusCode(StatusCodes.Status501NotImplemented)
                : await action(service).ConfigureAwait(false);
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
            return Results.Conflict(new { error = "Investment review could not be confirmed. Reload the latest observation before continuing." });
        }
    }
}
