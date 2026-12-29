using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Read-only access to retained accounting configuration revisions and rule-change impact
/// assessment. These routes need ledger read permission only: inspecting a configuration or its
/// impact never confers authority to edit, activate or post.
/// </summary>
public static partial class LedgerEndpoints
{
    private static void MapAccountingConfigurationRevisionEndpoints(WebApplication app, JsonSerializerOptions jsonOptions)
    {
        app.MapGet(UiApiRoutes.LedgerAccountingConfigurationRevisions, async (
            string? fundProfileId,
            Guid? ledgerBookId,
            HttpContext context) =>
        {
            if (!HasLedgerReadPermission(context))
                return EndpointHelpers.Forbidden();
            if (ResolveAccountingConfigurationRevisionService(context) is not { } service)
                return ServiceUnavailable();

            var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var revisions = await service
                .ListConfigurationRevisionsAsync(fundProfileId, ledgerBookId, context.RequestAborted, tenantContext.TenantId, tenantContext.CompanyId)
                .ConfigureAwait(false);
            return Results.Json(revisions, jsonOptions);
        })
        .WithName("ListAccountingConfigurationRevisions").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .RequireFundProfileTenantScope(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<IReadOnlyList<AccountingConfigurationRevisionSummaryDto>>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status501NotImplemented);

        app.MapGet(UiApiRoutes.LedgerAccountingConfigurationRevision, async (
            string configurationVersion,
            string? fundProfileId,
            Guid? ledgerBookId,
            HttpContext context) =>
        {
            if (!HasLedgerReadPermission(context))
                return EndpointHelpers.Forbidden();
            if (ResolveAccountingConfigurationRevisionService(context) is not { } service)
                return ServiceUnavailable();

            try
            {
                var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                var revision = await service
                    .GetConfigurationRevisionAsync(fundProfileId, configurationVersion, ledgerBookId, context.RequestAborted, tenantContext.TenantId, tenantContext.CompanyId)
                    .ConfigureAwait(false);
                return revision is null
                    ? Results.NotFound(new { error = $"No retained revision for configuration version '{configurationVersion}'." })
                    : Results.Json(revision, jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
        })
        .WithName("GetAccountingConfigurationRevision").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .RequireFundProfileTenantScope(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<AccountingConfigurationRevisionDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status404NotFound)
        .Produces(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status501NotImplemented);

        app.MapPost(UiApiRoutes.LedgerAccountingConfigurationImpact, async (AccountingConfigurationImpactRequestDto request, HttpContext context) =>
        {
            if (!HasLedgerReadPermission(context))
                return EndpointHelpers.Forbidden();
            if (ResolveAccountingConfigurationRevisionService(context) is not { } service)
                return ServiceUnavailable();

            try
            {
                var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                if (!await IsBodyFundScopeAccessibleAsync(context, tenantContext, request.FundProfileId).ConfigureAwait(false))
                    return EndpointHelpers.Forbidden();

                var result = await service.AssessConfigurationImpactAsync(request with
                {
                    Actor = ResolveMutationActor(context, request.Actor),
                    TenantId = tenantContext.TenantId,
                    CompanyId = tenantContext.CompanyId
                }, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(result, jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
        })
        .WithName("AssessAccountingConfigurationImpact").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<AccountingConfigurationImpactDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireFundScopedWriteTenant();
    }

    private static IAccountingConfigurationRevisionService? ResolveAccountingConfigurationRevisionService(HttpContext context)
        => ResolveAccountingConfigurationService(context) as IAccountingConfigurationRevisionService;
}
