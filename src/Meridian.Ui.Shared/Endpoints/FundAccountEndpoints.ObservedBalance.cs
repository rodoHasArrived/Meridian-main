using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Reconciliation;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class FundAccountEndpoints
{
    private static void MapObservedBalance(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        var route = UiApiRoutes.FundAccountObservedBalance["/api/fund-accounts".Length..];
        group.MapGet(route, (Guid accountId, HttpContext context) => ObservedBalanceAsync(accountId, null, context, jsonOptions))
        .WithName("GetObservedBalance").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .WithDescription("Shows what accepting the latest read-only observation would do to the account balance. Nothing is recorded and no broker is contacted.")
        .Produces<ObservedBalanceReviewDto>().Produces(403).Produces(404).Produces(409).Produces(501)
        .RequireWorkstationTenantCompanyScope();

        group.MapPost(route, (Guid accountId, AcceptObservedBalanceRequest request, HttpContext context) =>
            ObservedBalanceAsync(accountId, request, context, jsonOptions))
        .WithName("AcceptObservedBalance").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .WithDescription("Records the reviewed observation as the account balance for its date. Later observations need their own review.")
        .Produces<ObservedBalanceReviewDto>().Produces(403).Produces(404).Produces(409).Produces(501)
        .RequireWorkstationTenantCompanyScope();
    }

    private static async Task<IResult> ObservedBalanceAsync(
        Guid accountId, AcceptObservedBalanceRequest? accept, HttpContext context, JsonSerializerOptions jsonOptions)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (await RequireScopedAccountAccessAsync(accountId, context).ConfigureAwait(false) is { } refusal)
            return refusal;
        if (!await CanAccessFundAccountBrokerageSyncAsync(accountId, context).ConfigureAwait(false))
            return EndpointHelpers.Forbidden();
        if (context.RequestServices.GetService<BrokeragePortfolioSyncService>() is not { } service)
            return ServiceUnavailable();

        var canAccept = EndpointAuthorization.TryResolveActor(context, out var actor) && !EndpointAuthorization.IsNonSessionPrincipal(context);
        if (accept is not null && !canAccept)
            return EndpointHelpers.Forbidden();

        var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        try
        {
            var result = accept is null
                ? await service.ReviewObservedBalanceAsync(accountId, tenant.TenantId, tenant.CompanyId, actor, context.RequestAborted).ConfigureAwait(false)
                : await service.AcceptObservedBalanceAsync(accountId, tenant.TenantId, tenant.CompanyId, accept.ReviewToken, actor!, context.RequestAborted).ConfigureAwait(false);
            return result is null ? Results.NotFound() : Results.Json(result with { CanAccept = canAccept }, jsonOptions);
        }
        catch (ObservedBalanceReviewException ex)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
        catch (AccountStatusPolicyException)
        {
            return Results.Problem("The account is closed or suspended, so its balance cannot be changed.", statusCode: StatusCodes.Status409Conflict);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or NotSupportedException or InvalidOperationException)
        {
            // Do not expose storage paths or external account identifiers.
            return Results.Problem("The retained read or account records could not be verified. Reload the review before trying again.", statusCode: StatusCodes.Status409Conflict);
        }
    }
}
