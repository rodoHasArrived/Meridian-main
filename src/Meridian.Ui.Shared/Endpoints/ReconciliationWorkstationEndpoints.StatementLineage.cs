using System.Text;
using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

using static Meridian.Ui.Shared.Endpoints.WorkstationEndpoints;

namespace Meridian.Ui.Shared.Endpoints;

internal static partial class ReconciliationWorkstationEndpoints
{
    /// <summary>
    /// Transaction lineage across statement deliveries. Both routes are read-only, and they apply
    /// the same fund-account ownership and tenant checks as statement preview and commit.
    /// </summary>
    private static void MapStatementLineageEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapPost(WorkstationSubroute(UiApiRoutes.ReconciliationStatementImportLineage), async (
            HttpContext context,
            HttpRequest request,
            [FromServices] StatementImportService? importService) =>
        {
            if (!HasReconciliationMutationPermission(context))
                return EndpointHelpers.Forbidden();
            if (importService is null)
                return StatementConnectorsNotRegistered();

            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (string.IsNullOrWhiteSpace(tenant.TenantId) || string.IsNullOrWhiteSpace(tenant.CompanyId))
                return EndpointHelpers.Forbidden();
            if (!request.HasFormContentType)
                return MissingDataUploadPayload("contentType", "Statement lineage requires multipart/form-data.");

            var form = await request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
            if (!TryReadStatementReconciliationReportScope(form, out var scope, out var validationProblem))
                return validationProblem!;
            var ownershipProblem = await RequireStatementReconciliationReportAccountOwnershipAsync(scope, tenant, context)
                .ConfigureAwait(false);
            if (ownershipProblem is not null)
                return ownershipProblem;

            var (document, connectorId, problem) = await ReadStatementDocumentAsync(request, context).ConfigureAwait(false);
            if (problem is not null)
                return problem;

            try
            {
                var report = await importService.PreviewLineageAsync(
                    document!, connectorId, scope.FundAccountId, scope.ExternalAccountId, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(report, jsonOptions);
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
            {
                return MissingDataUploadPayload("statement", ex.Message);
            }
        })
        .WithName("PreviewStatementTransactionLineage").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster)
        .Produces<StatementTransactionLineageReport>(200)
        .ProducesValidationProblem()
        .Produces(403)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .RequireWorkstationTenantCompanyScope();

        group.MapGet(WorkstationSubroute(UiApiRoutes.ReconciliationStatementTransactionHistory), async (
            HttpContext context,
            [FromQuery] string? fundAccountId,
            [FromQuery] string? sourceInstitution,
            [FromQuery] string? externalAccountId,
            [FromQuery] string? format,
            [FromServices] StatementImportService? importService) =>
        {
            if (!HasReconciliationMutationPermission(context))
                return EndpointHelpers.Forbidden();
            if (importService is null)
                return StatementConnectorsNotRegistered();

            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (string.IsNullOrWhiteSpace(tenant.TenantId) || string.IsNullOrWhiteSpace(tenant.CompanyId))
                return EndpointHelpers.Forbidden();
            if (string.IsNullOrWhiteSpace(fundAccountId))
                return MissingDataUploadPayload("fundAccountId", "Transaction history requires a fund account id.");
            if (string.IsNullOrWhiteSpace(sourceInstitution))
                return MissingDataUploadPayload("sourceInstitution", "Transaction history requires the broker or custodian name.");
            if (string.IsNullOrWhiteSpace(externalAccountId))
                return MissingDataUploadPayload("externalAccountId", "Transaction history requires an external account id.");
            var csv = string.Equals(format?.Trim(), "csv", StringComparison.OrdinalIgnoreCase);
            if (!csv && !string.IsNullOrWhiteSpace(format) && !string.Equals(format.Trim(), "json", StringComparison.OrdinalIgnoreCase))
                return MissingDataUploadPayload("format", "Format must be json or csv.");

            var ownershipProblem = await RequireStatementReconciliationReportAccountOwnershipAsync(
                fundAccountId.Trim(), sourceInstitution.Trim(), externalAccountId.Trim(), tenant, context).ConfigureAwait(false);
            if (ownershipProblem is not null)
                return ownershipProblem;

            var history = await importService.GetTransactionHistoryAsync(
                fundAccountId.Trim(), externalAccountId.Trim(), context.RequestAborted).ConfigureAwait(false);
            if (!csv)
                return Results.Json(history, jsonOptions);

            return Results.File(
                Encoding.UTF8.GetBytes(StatementTransactionHistoryCsvWriter.Write(history)),
                "text/csv; charset=utf-8",
                "statement-transaction-history.csv");
        })
        .WithName("GetStatementTransactionHistory").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster)
        .Produces<StatementTransactionHistory>(200)
        .Produces(200, contentType: "text/csv")
        .ProducesValidationProblem()
        .Produces(403)
        .RequireWorkstationTenantCompanyScope();
    }
}
