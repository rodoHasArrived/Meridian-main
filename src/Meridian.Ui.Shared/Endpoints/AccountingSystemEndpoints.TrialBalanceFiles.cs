using System.Text.Json;
using Meridian.Contracts.AccountingSystem;
using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.AccountingSystem;
using Meridian.FinancialOperations.AccountingSystem.TrialBalanceExchange;
using Meridian.FinancialOperations.Ledger.Exchange;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// <c>meridian.trial-balance</c> v1 exchange: preview (read-only), accept (retains external
/// evidence for reconciliation; never posts), receipts, and export of posted Meridian balances.
/// Tenant and company always come from the session, never from the request body.
/// </summary>
public static partial class AccountingSystemEndpoints
{
    private static void MapTrialBalanceFileEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapPost(UiApiRoutes.AccountingSystemTrialBalanceFilePreview, async (
            TrialBalanceFileRequestDto request,
            HttpContext context,
            AccountingSystemIntegrationService service) =>
        {
            if (!HasAccountingAccess(context))
                return EndpointHelpers.Forbidden();
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var scoped = request with { TenantId = tenant.TenantId, CompanyId = tenant.CompanyId };
            var preview = await service.PreviewTrialBalanceFileAsync(scoped, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(preview, jsonOptions);
        })
        .WithName("PreviewTrialBalanceFile").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageFundStructure)
        .Produces<TrialBalanceFilePreviewDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status403Forbidden)
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapPost(UiApiRoutes.AccountingSystemTrialBalanceFileInspect, (InspectLedgerFileRequestDto request, HttpContext context) =>
        {
            if (!HasAccountingAccess(context))
                return EndpointHelpers.Forbidden();
            try
            {
                var layout = LedgerFileInspector.Inspect(request, TrialBalanceFileParser.MaxContentBytes, context.RequestAborted);
                return Results.Json(layout with { Suggestions = LedgerColumnSuggester.ForTrialBalance(layout.Columns) }, jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["request"] = [ex.Message] });
            }
        })
        .WithName("InspectTrialBalanceFile").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageFundStructure)
        .Produces<LedgerFileLayoutDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapPost(UiApiRoutes.AccountingSystemTrialBalanceFileAccept, async (
            TrialBalanceFileAcceptRequestDto request,
            HttpContext context,
            AccountingSystemIntegrationService service) =>
        {
            if (!HasAccountingAccess(context))
                return EndpointHelpers.Forbidden();
            if (request?.File is null)
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["file"] = ["A trial-balance file is required."] });
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var scoped = request with
            {
                File = request.File with { TenantId = tenant.TenantId, CompanyId = tenant.CompanyId },
                Actor = ResolveMutationActor(context, request.Actor ?? string.Empty)
            };
            try
            {
                var result = await service.AcceptTrialBalanceFileAsync(scoped, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(result, jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["request"] = [ex.Message] });
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
        })
        .WithName("AcceptTrialBalanceFile").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageFundStructure)
        .Produces<TrialBalanceFileAcceptResultDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status409Conflict)
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapGet(UiApiRoutes.AccountingSystemTrialBalanceFileReceipts, (
            string? fundProfileId,
            Guid? ledgerBookId,
            HttpContext context,
            AccountingSystemIntegrationService service) =>
        {
            if (!HasAccountingAccess(context))
                return EndpointHelpers.Forbidden();
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var receipts = service.ListTrialBalanceFileReceipts(fundProfileId, ledgerBookId, tenant.TenantId, tenant.CompanyId);
            return Results.Json(receipts, jsonOptions);
        })
        .WithName("ListTrialBalanceFileReceipts").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageFundStructure)
        .Produces<IReadOnlyList<TrialBalanceFileReceiptDto>>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status403Forbidden)
        .RequireFundProfileTenantScope(UserPermission.AdminMaintenance, UserPermission.ManageFundStructure);

        group.MapPost(UiApiRoutes.AccountingSystemTrialBalanceFileExport, async (
            TrialBalanceFileExportRequestDto request,
            HttpContext context,
            AccountingSystemIntegrationService service) =>
        {
            if (!HasAccountingAccess(context))
                return EndpointHelpers.Forbidden();
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            try
            {
                var export = await service.ExportTrialBalanceFileAsync(
                    request with { TenantId = tenant.TenantId, CompanyId = tenant.CompanyId },
                    context.RequestAborted).ConfigureAwait(false);
                return Results.Json(export, jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["request"] = [ex.Message] });
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new { error = ex.Message });
            }
        })
        .WithName("ExportTrialBalanceFile").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageFundStructure)
        .Produces<TrialBalanceFileExportDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status409Conflict)
        .RequireFundScopedWriteTenant();
    }
}
