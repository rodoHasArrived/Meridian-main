using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Reporting;
using Meridian.Storage.Reporting;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class FundStructureEndpoints
{
    private static void MapFundOperationsWorkspaceAndLegacyReportingEndpoints(
        RouteGroupBuilder group,
        RouteGroupBuilder reportingGroup,
        RouteGroupBuilder legacyReportingGroup,
        JsonSerializerOptions jsonOptions)
    {
        group.MapGet("/workspace-view", async (HttpContext context) =>
        {
            var service = ResolveWorkspaceService(context);
            if (service is null)
            {
                return WorkspaceServiceUnavailable();
            }

            var q = context.Request.Query;
            var fundProfileId = q["fundProfileId"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(fundProfileId))
            {
                return Results.Problem(
                    "fundProfileId is required.",
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var query = new FundOperationsWorkspaceQuery(
                FundProfileId: fundProfileId,
                AsOf: ParseDateTimeOffset(q["asOf"]),
                Currency: q["currency"].FirstOrDefault(),
                ScopeKind: ParseFundLedgerScope(q["scopeKind"]) ?? FundLedgerScope.Consolidated,
                ScopeId: q["scopeId"].FirstOrDefault(),
                SelectedLedgerIds: ParseSelectedLedgerIds(q["selectedLedgerIds"], q["selectedLedgerId"]));

            var result = await service.GetWorkspaceAsync(
                query,
                BuildReportAccessQueryContext(context),
                context.RequestAborted).ConfigureAwait(false);
            return Results.Json(result, jsonOptions);
        })
        .WithName("GetFundOperationsWorkspaceView").RequireAnyPermission(UserPermission.ManageFundStructure, UserPermission.ManageDirectLending, UserPermission.AdminMaintenance)
        .Produces<FundOperationsWorkspaceDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .RequireWorkstationTenantCompanyScope();

        // Ledger NAV now against NAV at a prior date (default: the end of the previous month).
        group.MapGet("/nav-comparison", async (HttpContext context) =>
        {
            var service = ResolveWorkspaceService(context);
            if (service is null)
            {
                return WorkspaceServiceUnavailable();
            }

            var q = context.Request.Query;
            var fundProfileId = q["fundProfileId"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(fundProfileId))
            {
                return Results.Problem("fundProfileId is required.", statusCode: StatusCodes.Status400BadRequest);
            }

            var result = await service.GetNavComparisonAsync(
                fundProfileId,
                ParseDateTimeOffset(q["asOf"]),
                ParseDateTimeOffset(q["baselineAsOf"]),
                q["currency"].FirstOrDefault(),
                context.RequestAborted).ConfigureAwait(false);
            return Results.Json(result, jsonOptions);
        })
        .WithName("GetFundNavComparison").RequireAnyPermission(UserPermission.ManageFundStructure, UserPermission.ManageDirectLending, UserPermission.AdminMaintenance)
        .Produces<PeriodComparisonDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .RequireWorkstationTenantCompanyScope();

        // Ledger NAV at each recent month-end, ending with NAV now.
        group.MapGet("/nav-trend", async (HttpContext context) =>
        {
            var service = ResolveWorkspaceService(context);
            if (service is null)
            {
                return WorkspaceServiceUnavailable();
            }

            var q = context.Request.Query;
            var fundProfileId = q["fundProfileId"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(fundProfileId))
            {
                return Results.Problem("fundProfileId is required.", statusCode: StatusCodes.Status400BadRequest);
            }

            var months = int.TryParse(q["months"].FirstOrDefault(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : 12;
            var result = await service.GetNavTrendAsync(
                fundProfileId,
                months,
                ParseDateTimeOffset(q["asOf"]),
                q["currency"].FirstOrDefault(),
                context.RequestAborted).ConfigureAwait(false);
            return Results.Json(result, jsonOptions);
        })
        .WithName("GetFundNavTrend").RequireAnyPermission(UserPermission.ManageFundStructure, UserPermission.ManageDirectLending, UserPermission.AdminMaintenance)
        .Produces<FundNavTrendDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .RequireWorkstationTenantCompanyScope();

        // Ledger NAV on one date from every journal recorded by now, against those recorded by an earlier day.
        group.MapGet("/nav-known-on", async (HttpContext context) =>
        {
            return await GetNavKnownOnAsync(context, jsonOptions).ConfigureAwait(false);
        })
        .WithName("GetFundNavKnownOn").RequireAnyPermission(UserPermission.ManageFundStructure, UserPermission.ManageDirectLending, UserPermission.AdminMaintenance)
        .Produces<FundNavKnownOnDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .RequireWorkstationTenantCompanyScope()
        .RequireFundProfileTenantScope(UserPermission.ManageFundStructure, UserPermission.ManageDirectLending, UserPermission.AdminMaintenance);

        legacyReportingGroup.MapPost("/report-pack-preview", (HttpContext context) =>
            LegacyReportingRouteGone(
                context,
                "/api/fund-structure/reporting/runs/readiness",
                "Legacy report-pack preview did not use the canonical server-owned run parameters and blocking readiness decision."))
        .WithName("PreviewFundReportPack")
        .DeclarePermissionlessMutation(LegacyReportingTombstoneReason)
        .ProducesProblem(StatusCodes.Status410Gone);

        legacyReportingGroup.MapPost("/report-packs", (HttpContext context) =>
            LegacyReportingRouteGone(
                context,
                "/api/fund-structure/reporting/runs",
                "Legacy report-pack generation bypassed certified snapshots, canonical readiness, and governed lifecycle creation."))
        .WithName("GenerateFundReportPack")
        .DeclarePermissionlessMutation(LegacyReportingTombstoneReason)
        .ProducesProblem(StatusCodes.Status410Gone);

        legacyReportingGroup.MapGet("/report-packs", async (HttpContext context) =>
        {
            if (!HasReportingReadPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            if (context.RequestServices.GetService<IGovernanceReportPackRepository>() is null)
            {
                return LegacyReportingRouteGone(
                    context,
                    "/api/fund-structure/reporting/runs",
                    "Legacy file-backed report-pack history is not available in this deployment.");
            }

            var service = ResolveWorkspaceService(context);
            if (service is null)
            {
                return WorkspaceServiceUnavailable();
            }

            var q = context.Request.Query;
            var fundProfileId = q["fundProfileId"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(fundProfileId))
            {
                return Results.Problem(
                    "fundProfileId is required.",
                    statusCode: StatusCodes.Status400BadRequest);
            }

            if (await RequireReportingFundProfileTenantAccessAsync(context, fundProfileId).ConfigureAwait(false)
                is { } scopeFailure)
            {
                return scopeFailure;
            }

            var limit = ParseInt(q["limit"], 20);
            var result = await service
                .GetReportPackHistoryAsync(fundProfileId, limit, context.RequestAborted)
                .ConfigureAwait(false);
            return Results.Json(result, jsonOptions);
        })
        .WithName("GetFundReportPackHistory").RequireAnyPermission(UserPermission.ViewReporting, UserPermission.ManageReporting, UserPermission.ApproveReporting, UserPermission.DeliverReporting, UserPermission.AdminMaintenance)
        .Produces<IReadOnlyList<FundReportPackHistoryItemDto>>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status410Gone);

        reportingGroup.MapGet("/structured-exports/{exportId}", async (
            string exportId,
            string fundProfileId,
            DateTimeOffset? asOf,
            string? currency,
            string? format,
            HttpContext context) =>
        {
            if (!HasReportingReadPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var service = ResolveWorkspaceService(context);
            if (service is null)
            {
                return WorkspaceServiceUnavailable();
            }

            if (string.IsNullOrWhiteSpace(fundProfileId))
            {
                return Results.Problem(
                    "fundProfileId is required.",
                    statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                var accessContext = BuildReportAccessQueryContext(context);
                var result = await service.GetStructuredReportingExportAsync(
                    new StructuredReportingExportRequestDto(fundProfileId, exportId, asOf, currency),
                    accessContext,
                    context.RequestAborted).ConfigureAwait(false);
                ApplyStructuredExportAuditHeaders(context, result);
                if (IsStructuredCsvRequest(format))
                {
                    var fileName =
                        $"{result.Export.ExportId}-{result.Export.AsOf.UtcDateTime:yyyyMMddHHmmss}.csv";
                    return Results.File(
                        BuildStructuredExportCsv(result),
                        "text/csv",
                        fileName);
                }

                if (IsStructuredXlsxRequest(format))
                {
                    var fileName =
                        $"{result.Export.ExportId}-{result.Export.AsOf.UtcDateTime:yyyyMMddHHmmss}.xlsx";
                    return Results.File(
                        BuildStructuredExportXlsx(result),
                        StructuredXlsxContentType,
                        fileName);
                }

                if (IsStructuredJsonRequest(format))
                {
                    var fileName =
                        $"{result.Export.ExportId}-{result.Export.AsOf.UtcDateTime:yyyyMMddHHmmss}.json";
                    return Results.File(
                        BuildStructuredExportJson(result, jsonOptions),
                        "application/json",
                        fileName);
                }

                return Results.Json(result, jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
            }
            catch (KeyNotFoundException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status404NotFound);
            }
        })
        .WithName("GetStructuredReportingExport").RequireAnyPermission(UserPermission.ViewReporting, UserPermission.ManageReporting, UserPermission.ApproveReporting, UserPermission.DeliverReporting, UserPermission.AdminMaintenance)
        .Produces<StructuredReportingExportPayloadDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status200OK, contentType: "application/json")
        .Produces(StatusCodes.Status200OK, contentType: "text/csv")
        .Produces(StatusCodes.Status200OK, contentType: StructuredXlsxContentType)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status403Forbidden)
        .Produces(StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> GetNavKnownOnAsync(HttpContext context, JsonSerializerOptions jsonOptions)
    {
        var service = ResolveWorkspaceService(context);
        if (service is null)
        {
            return WorkspaceServiceUnavailable();
        }

        var q = context.Request.Query;
        var fundProfileId = q["fundProfileId"].FirstOrDefault()?.Trim();
        if (string.IsNullOrEmpty(fundProfileId))
        {
            return Results.Problem("fundProfileId is required.", statusCode: StatusCodes.Status400BadRequest);
        }

        // Neither date has a default: a guessed date would answer a question nobody asked.
        if (!TryParseDay(q["navDate"].FirstOrDefault(), out var navDate) || !TryParseDay(q["knownOn"].FirstOrDefault(), out var knownOn))
        {
            return Results.Problem("navDate and knownOn are both required, as yyyy-MM-dd.", statusCode: StatusCodes.Status400BadRequest);
        }

        // The route's scope filter compares tenants only, and this response can name individual journals.
        // Without a registry the journal store's own tenant filter still applies, as it does for nav-comparison.
        if (context.RequestServices.GetService<IFundProfileTenancyRegistry>() is { } registry
            && await registry.ResolveAsync(fundProfileId, context.RequestAborted).ConfigureAwait(false) is { } owner)
        {
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (!owner.IsHeldBy(tenant.TenantId)
                || (!string.IsNullOrWhiteSpace(owner.CompanyId)
                    && !string.Equals(owner.CompanyId.Trim(), tenant.CompanyId?.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                return EndpointHelpers.Forbidden(context);
            }
        }

        // ManageFundStructure alone opens the NAV figures, not the ledger's journals.
        var canReadJournals = EndpointAuthorization.HasAnyPermission(context, UserPermission.AdminMaintenance,
            UserPermission.ManageDirectLending, UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports);
        var result = await service.GetNavKnownOnAsync(
            fundProfileId, navDate, knownOn, q["currency"].FirstOrDefault(), canReadJournals, context.RequestAborted).ConfigureAwait(false);
        return Results.Json(result, jsonOptions);
    }

    private static bool TryParseDay(string? value, out DateOnly day) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);
}
