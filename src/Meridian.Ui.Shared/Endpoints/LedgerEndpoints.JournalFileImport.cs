using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Ledger.Exchange;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class LedgerEndpoints
{
    /// <summary>
    /// Journal file import: a read-only preview and a fingerprint-bound acceptance that creates
    /// ordinary workbench drafts. Neither route approves or posts anything.
    /// </summary>
    private static void MapJournalFileImportEndpoints(WebApplication app, JsonSerializerOptions jsonOptions)
    {
        app.MapGet(UiApiRoutes.LedgerJournalFileImportGeneralLedgerProfile, (string? sourceNamespace, HttpContext context) =>
        {
            if (!HasLedgerReadPermission(context))
                return EndpointHelpers.Forbidden();
            return Results.Json(JournalFileStaging.MeridianGeneralLedgerV1(
                string.IsNullOrWhiteSpace(sourceNamespace) ? "meridian-export" : sourceNamespace.Trim(), []), jsonOptions);
        })
        .WithName("GetJournalFileImportGeneralLedgerProfile")
        .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports)
        .Produces<JournalFileImportProfileDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status403Forbidden);

        app.MapPost(UiApiRoutes.LedgerJournalFileImportPreview, async (PreviewJournalFileImportRequestDto request, HttpContext context) =>
        {
            if (!HasLedgerReadPermission(context))
                return EndpointHelpers.Forbidden();
            var service = ResolveJournalFileImportService(context);
            if (service is null)
                return ServiceUnavailable();
            try
            {
                var scoped = await ScopeJournalFileImportAsync(context, request).ConfigureAwait(false);
                if (scoped is null)
                    return EndpointHelpers.Forbidden();
                return Results.Json(await service.PreviewAsync(scoped, context.RequestAborted).ConfigureAwait(false), jsonOptions);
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
        .WithName("PreviewJournalFileImport")
        // Read-only, but declared like the other ledger POSTs: read authority never satisfies a POST.
        .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<JournalFileImportPreviewDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapPost(UiApiRoutes.LedgerJournalFileImportAccept, async (AcceptJournalFileImportRequestDto request, HttpContext context) =>
        {
            if (!HasLedgerMutationPermission(context))
                return EndpointHelpers.Forbidden();
            var service = ResolveJournalFileImportService(context);
            if (service is null)
                return ServiceUnavailable();
            try
            {
                if (request?.Preview is null)
                    return Results.BadRequest(new { error = "The previewed import request is required." });
                var scoped = await ScopeJournalFileImportAsync(context, request.Preview).ConfigureAwait(false);
                if (scoped is null)
                    return EndpointHelpers.Forbidden();
                var receipt = await service.AcceptAsync(request with { Preview = scoped }, context.RequestAborted,
                    EndpointAuthorization.ResolveReportGroupPrincipalIds(context)).ConfigureAwait(false);
                return Results.Json(receipt, jsonOptions);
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
        .WithName("AcceptJournalFileImport")
        .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports)
        .Produces<JournalFileImportReceiptDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status501NotImplemented)
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);
    }

    private static JournalFileImportService? ResolveJournalFileImportService(HttpContext context)
    {
        var workbench = ResolveManualJournalEntryWorkbenchService(context);
        var drafts = context.RequestServices.GetService<IManualJournalEntryDraftStore>();
        return workbench is null || drafts is null ? null : new JournalFileImportService(workbench, drafts);
    }

    /// <summary>The caller's server-resolved tenant and actor replace any client-supplied values.</summary>
    private static async Task<PreviewJournalFileImportRequestDto?> ScopeJournalFileImportAsync(
        HttpContext context, PreviewJournalFileImportRequestDto request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.FundProfileId))
            throw new ArgumentException("Select the fund profile the journals belong to.");
        var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        if (!await IsBodyFundScopeAccessibleAsync(context, tenantContext, request.FundProfileId).ConfigureAwait(false))
            return null;
        return request with
        {
            Actor = ResolveMutationActor(context, request.Actor),
            TenantId = tenantContext.TenantId,
            CompanyId = tenantContext.CompanyId
        };
    }
}
