using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Reconciliation;
using Meridian.Identity;
using Meridian.Identity.Auth;
using Meridian.FinancialOperations.Reconciliation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

using static Meridian.Ui.Shared.Endpoints.WorkstationEndpoints;

namespace Meridian.Ui.Shared.Endpoints;

internal static partial class ReconciliationWorkstationEndpoints
{
    private static void MapBrokerStatementCashEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        var route = WorkstationSubroute(UiApiRoutes.ReconciliationStatementRunBrokerCash);
        group.MapGet(route, (string runId, string? reviewId, HttpContext context) =>
            BrokerStatementCashAsync(context, jsonOptions, runId, reviewId))
            .WithName("GetBrokerStatementCash")
            .RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ViewSecurityMaster, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster, UserPermission.AdminMaintenance)
            .Produces<BrokerStatementCashQueueDto>().Produces(403).Produces(404).Produces(409).Produces(501)
            .RequireWorkstationTenantCompanyScope();

        group.MapPost(route, (string runId, HttpContext context) =>
            BrokerStatementCashAsync(context, jsonOptions, runId, null, compare: true))
            .WithName("CompareBrokerStatementCash")
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
            .Produces<BrokerStatementCashQueueDto>().Produces(403).Produces(404).Produces(409).Produces(501)
            .RequireWorkstationTenantCompanyScope();

        group.MapPost(WorkstationSubroute(UiApiRoutes.ReconciliationStatementRunBrokerCashInvestigate),
            (string runId, BrokerStatementCashInvestigationDto request, HttpContext context) =>
                BrokerStatementCashAsync(context, jsonOptions, runId, null, investigation: request))
            .WithName("InvestigateBrokerStatementCash")
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
            .Produces<BrokerStatementCashQueueDto>().Produces(403).Produces(404).Produces(409).Produces(501)
            .RequireWorkstationTenantCompanyScope();
    }

    private static async Task<IResult> BrokerStatementCashAsync(HttpContext context, JsonSerializerOptions jsonOptions,
        string runId, string? reviewId, bool compare = false, BrokerStatementCashInvestigationDto? investigation = null)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!CanViewReconciliationBreakQueue(context) || !TryResolveReconciliationBreakQueueScope(context, out var access))
            return EndpointHelpers.Forbidden();
        var ct = context.RequestAborted;
        var reconciliation = context.RequestServices.GetService<IReconciliationApiService>();
        var service = context.RequestServices.GetService<BrokerStatementCashService>();
        if (reconciliation is null || service is null)
            return Results.Problem("Broker cash reconciliation is unavailable.", statusCode: 501);

        try
        {
            var run = await reconciliation.GetStatementRunAuthorizationAsync(runId, access, ct).ConfigureAwait(false);
            if (run is null || run.RunId != runId)
                return Results.NotFound();
            if (!await FundAccountEndpoints.CanAccessFundAccountBrokerageSyncAsync(run.FundAccountId, context).ConfigureAwait(false))
                return EndpointHelpers.Forbidden();

            var canInvestigate = EndpointAuthorization.TryResolveActor(context, out var actor)
                && !EndpointAuthorization.IsNonSessionPrincipal(context) &&
                (HasPermission(context, UserPermission.AdminMaintenance) ||
                    (HasPermission(context, UserPermission.ManageDirectLending)
                    && context.RequestServices.GetService<IScopedAuthorizationService>() is not null
                    && await EndpointAuthorization.HasScopedPermissionAsync(context, UserPermission.ManageDirectLending,
                        AccessScopeKindDto.Account, run.FundAccountId, ct).ConfigureAwait(false)));
            var scope = new BrokerCashScope(access.TenantId, access.CompanyId, run);
            if (!compare && investigation is null)
                return Results.Json(await service.ReadAsync(scope, reviewId, canInvestigate, ct).ConfigureAwait(false), jsonOptions);
            if (!canInvestigate)
                return EndpointHelpers.Forbidden();
            if (investigation is not null)
                return Results.Json(await service.InvestigateAsync(scope, investigation, actor, ct).ConfigureAwait(false), jsonOptions);

            var validation = await reconciliation.GetStatementRunValidationAsync(runId, access, ct).ConfigureAwait(false);
            if (validation is not { IsBlocked: false } || validation.RunId != runId)
                throw new BrokerCashReviewException("Verify statement validation before comparing broker cash.");
            var result = await service.CompareAsync(scope, actor, async (import, _) =>
                await RequireStatementReconciliationReportAccountOwnershipAsync(
                    import.FundAccountId, import.SourceInstitution, import.ExternalAccountId,
                    HttpContextWorkstationTenantContextAccessor.Resolve(context), context).ConfigureAwait(false) is null,
                ct).ConfigureAwait(false);
            return Results.Json(result, jsonOptions);
        }
        catch (UnauthorizedAccessException)
        {
            return EndpointHelpers.Forbidden();
        }
        catch (KeyNotFoundException)
        {
            return Results.NotFound();
        }
        catch (BrokerCashReviewException ex)
        {
            return Results.Problem(ex.Message, statusCode: 409);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException
            or JsonException or NotSupportedException or InvalidOperationException or TimeoutException or OverflowException)
        {
            // Do not expose storage paths, provider messages or external account identifiers.
            return Results.Problem("Cannot verify cash evidence. Check retained sources and reload the review before retrying.", statusCode: 409);
        }
    }
}
