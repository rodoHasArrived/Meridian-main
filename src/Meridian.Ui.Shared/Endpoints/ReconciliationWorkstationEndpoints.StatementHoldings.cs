using System.Text.Json;
using Meridian.Application.Integrations;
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

using static Meridian.Ui.Shared.Endpoints.WorkstationEndpoints;

namespace Meridian.Ui.Shared.Endpoints;

internal static partial class ReconciliationWorkstationEndpoints
{
    private static void MapStatementHoldingEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        var route = WorkstationSubroute(UiApiRoutes.ReconciliationStatementRunHoldings);
        group.MapGet(route, (string runId, HttpContext context) => StatementHoldingsAsync(context, jsonOptions, runId, null))
            .WithName("GetStatementHoldings")
            .RequireAnyPermission(UserPermission.ViewDirectLending, UserPermission.ViewSecurityMaster, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster, UserPermission.AdminMaintenance)
            .Produces<StatementHoldingPromotionDto>().Produces(403).Produces(404).Produces(409).Produces(501)
            .RequireWorkstationTenantCompanyScope();

        group.MapPost(route, (string runId, AcceptStatementHoldingsRequest request, HttpContext context) =>
            StatementHoldingsAsync(context, jsonOptions, runId, request))
            .WithName("AcceptStatementHoldings")
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
            .Produces<StatementHoldingPromotionDto>().Produces(403).Produces(404).Produces(409).Produces(501)
            .RequireWorkstationTenantCompanyScope();
    }

    private static async Task<IResult> StatementHoldingsAsync(HttpContext context, JsonSerializerOptions jsonOptions,
        string runId, AcceptStatementHoldingsRequest? accept)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!CanViewReconciliationBreakQueue(context) || !TryResolveReconciliationBreakQueueScope(context, out var access))
            return EndpointHelpers.Forbidden();
        var ct = context.RequestAborted;
        var reconciliation = context.RequestServices.GetService<IReconciliationApiService>();
        var promotion = context.RequestServices.GetService<StatementHoldingPromotionService>();
        if (reconciliation is null || promotion is null)
            return Results.Problem("Statement holdings are unavailable in this host.", statusCode: 501);

        try
        {
            var run = await reconciliation.GetStatementRunAuthorizationAsync(runId, access, ct).ConfigureAwait(false);
            if (run is null || run.RunId != runId)
                return Results.NotFound();
            if (!await FundAccountEndpoints.CanAccessFundAccountBrokerageSyncAsync(run.FundAccountId, context).ConfigureAwait(false))
                return EndpointHelpers.Forbidden();

            var canAccept = EndpointAuthorization.TryResolveActor(context, out var actor)
                && !EndpointAuthorization.IsNonSessionPrincipal(context)
                && HasFundAccountEvidenceMutationPermission(context)
                && (HasPermission(context, UserPermission.AdminMaintenance)
                    || context.RequestServices.GetService<IScopedAuthorizationService>() is not null
                        && await EndpointAuthorization.HasScopedPermissionAsync(context, UserPermission.ManageDirectLending,
                            AccessScopeKindDto.Account, run.FundAccountId, ct).ConfigureAwait(false));
            if (accept is not null && !canAccept)
                return EndpointHelpers.Forbidden();
            if (accept is not null)
            {
                var validation = await reconciliation.GetStatementRunValidationAsync(runId, access, ct).ConfigureAwait(false);
                if (validation is not { IsBlocked: false } || validation.RunId != runId)
                    throw new StatementHoldingReviewException("Resolve the statement's validation issues before accepting it.");
            }

            var result = accept is null
                ? await promotion.PreviewAsync(runId, run.FundAccountId, actor ?? string.Empty, ct).ConfigureAwait(false)
                : await promotion.AcceptAsync(runId, run.FundAccountId, accept.ReviewToken, actor!, async import =>
                    await RequireStatementReconciliationReportAccountOwnershipAsync(
                        import.FundAccountId, import.SourceInstitution, import.ExternalAccountId,
                        HttpContextWorkstationTenantContextAccessor.Resolve(context), context).ConfigureAwait(false) is null,
                    ct).ConfigureAwait(false);
            return result is null ? Results.NotFound() : Results.Json(result with { CanAccept = canAccept }, jsonOptions);
        }
        catch (UnauthorizedAccessException)
        {
            return EndpointHelpers.Forbidden();
        }
        catch (StatementHoldingReviewException ex)
        {
            return Results.Problem(ex.Message, statusCode: 409);
        }
        catch (AccountStatusPolicyException)
        {
            return Results.Problem("The account is closed or suspended, so its balance cannot be changed.", statusCode: 409);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException
            or JsonException or NotSupportedException or InvalidOperationException or TimeoutException or OverflowException)
        {
            // Do not expose storage paths or external account identifiers.
            return Results.Problem("The retained statement or account evidence could not be verified. Reload the review before retrying.", statusCode: 409);
        }
    }
}
