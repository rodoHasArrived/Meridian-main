using System.Text.Json;
using Meridian.Application.SecurityMaster;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class WorkstationEndpoints
{
    private static void MapSecurityMasterImpactEndpoints(WebApplication app, JsonSerializerOptions jsonOptions)
    {
        var group = app.MapGroup("/api/security-master").RequireWorkstationTenantScope();
        MapSecurityRevisionUsageEndpoint(app, jsonOptions);
        group.MapPost("/{securityId:guid}/revisions/{revisionId:guid}/impact-preview", async (
            Guid securityId, Guid revisionId, CreateSecurityMasterImpactPreviewRequest request, HttpContext context) =>
        {
            var service = context.RequestServices.GetService<ISecurityMasterImpactPreviewService>();
            var scope = context.RequestServices.GetService<ISecurityMasterImpactScopeAccessor>();
            if (service is null || scope is null)
                return WorkbenchServiceUnavailable();
            return await ExecuteWorkbenchAsync(() => service.CreateAsync(securityId, revisionId, scope.GetRequired(), request.AsOf, context.RequestAborted), jsonOptions).ConfigureAwait(false);
        }).RequirePermission(UserPermission.ModifySecurityMaster);
        group.MapGet("/impact-previews/{receiptId}", async (string receiptId, HttpContext context) =>
        {
            var service = context.RequestServices.GetService<ISecurityMasterImpactPreviewService>();
            var scope = context.RequestServices.GetService<ISecurityMasterImpactScopeAccessor>();
            if (service is null || scope is null)
                return WorkbenchServiceUnavailable();
            try
            {
                var receipt = await service.GetAsync(scope.GetRequired(), receiptId, context.RequestAborted).ConfigureAwait(false);
                return receipt is null ? Results.NotFound() : Results.Json(receipt, jsonOptions);
            }
            catch (ArgumentException)
            { return WorkbenchUnprocessable("invalid-impact-receipt", "A canonical impact receipt digest is required."); }
            catch (SecurityMasterImpactPreviewException ex)
            { return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: ex.Code, detail: ex.Message); }
        }).RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster);
        group.MapGet("/impact-previews/{receiptId}/report-references", async (string receiptId, HttpContext context) =>
        {
            var service = context.RequestServices.GetService<ISecurityMasterImpactPreviewService>();
            var scope = context.RequestServices.GetService<ISecurityMasterImpactScopeAccessor>();
            var workflow = context.RequestServices.GetService<ReportPackWorkflowService>();
            if (service is null || scope is null || workflow is null)
                return WorkbenchServiceUnavailable();
            try
            {
                var receipt = await service.GetAsync(scope.GetRequired(), receiptId, context.RequestAborted).ConfigureAwait(false);
                if (receipt is null || receipt.ContentSha256 != receiptId)
                    return Results.NotFound();
                var reader = context.RequestServices.GetService<ISecurityTermsValidTimeReader>();
                var segment = reader is null ? null : await reader.GetValidAtAsync(receipt.SecurityId,
                    receipt.ProposedTerms.EffectiveFrom, ct: context.RequestAborted).ConfigureAwait(false);
                var references = SecurityImpactReportReferences.Read(receipt, workflow, BuildReportAccessQueryContext(context), segment);
                return Results.Json(references, jsonOptions);
            }
            catch (SecurityMasterImpactPreviewException ex)
            { return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: ex.Code, detail: ex.Message); }
            catch (ArgumentException)
            { return WorkbenchUnprocessable("invalid-impact-receipt", "A canonical impact receipt digest is required."); }
        }).WithName("GetSecurityMasterImpactReportReferences")
            .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster)
            .RequirePermission(UserPermission.ViewReporting)
            .RequireWorkstationTenantCompanyScope();
        group.MapGet("/impact-previews/{receiptId}/research-lineage", async (string receiptId, string? cursor, HttpContext context) =>
        {
            var previews = context.RequestServices.GetService<ISecurityMasterImpactPreviewService>();
            var scopeAccessor = context.RequestServices.GetService<ISecurityMasterImpactScopeAccessor>();
            var research = context.RequestServices.GetService<StrategyBuilderEvidenceStore>();
            if (previews is null || scopeAccessor is null || research is null)
                return WorkbenchServiceUnavailable();
            if (!Meridian.Contracts.Integrity.Sha256Digest.IsCanonical(receiptId))
                return WorkbenchUnprocessable("invalid-impact-receipt", "A canonical impact receipt digest is required.");
            try
            {
                var scope = scopeAccessor.GetRequired();
                var caller = ResolveStrategyRunReadScope(context);
                if (string.IsNullOrWhiteSpace(scope.CompanyId) || scope.CompanyId != caller.CompanyId || scope.TenantId != caller.TenantId)
                    return Results.StatusCode(StatusCodes.Status403Forbidden);
                var receipt = await previews.GetAsync(scope, receiptId, context.RequestAborted).ConfigureAwait(false);
                if (receipt is null || receipt.Scope != scope || receipt.ContentSha256 != receiptId)
                    return Results.NotFound();
                var result = await research.FindTermLineageAsync(receipt, cursor, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(result, jsonOptions);
            }
            catch (SecurityMasterImpactPreviewException ex)
            { return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: ex.Code, detail: ex.Message); }
            catch (ArgumentException ex) when (ex.ParamName == "token")
            { return Results.BadRequest(new { error = "Invalid research continuation for this receipt." }); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Retained research is unavailable."); }
        }).WithName("GetSecurityMasterImpactResearchLineage")
            .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster)
            .RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
            .RequireWorkstationTenantCompanyScope();
        group.MapGet("/impact-previews/{receiptId}/cash-flow-diff", async (string receiptId, HttpContext context) =>
        {
            var service = context.RequestServices.GetService<ISecurityMasterImpactPreviewService>();
            var scope = context.RequestServices.GetService<ISecurityMasterImpactScopeAccessor>();
            if (service is null || scope is null)
                return WorkbenchServiceUnavailable();
            try
            {
                // Derived on read from the retained receipt; the receipt and its digest are unchanged.
                var receipt = await service.GetAsync(scope.GetRequired(), receiptId, context.RequestAborted).ConfigureAwait(false);
                return receipt is null
                    ? Results.NotFound()
                    : Results.Json(SecurityCashFlowReceiptDiffCalculator.Compare(receipt), jsonOptions);
            }
            catch (ArgumentException)
            { return WorkbenchUnprocessable("invalid-impact-receipt", "A canonical impact receipt digest is required."); }
            catch (SecurityMasterImpactPreviewException ex)
            { return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: ex.Code, detail: ex.Message); }
        }).RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster);
    }
}
