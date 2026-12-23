using System.Text.Json;
using Meridian.Application.Subscriptions.HoldingsMigration;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Core.Subscriptions.Models;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// File-based holdings migration. Profiles and stages are retained evidence with no financial
/// effect; acceptance runs the governed account import (and may queue an opening-balance draft
/// for human approval); reconciliation and export are read-only.
/// </summary>
public static class HoldingsMigrationEndpoints
{
    public static void MapHoldingsMigrationEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/portfolio/holdings-migrations").WithTags("Holdings Migrations")
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageFundStructure);
        group.AddEndpointFilter(async (invocation, next) =>
        {
            var scope = HttpContextWorkstationTenantContextAccessor.Resolve(invocation.HttpContext);
            if (!scope.HasTenantScope || !TenantReadPredicate.IsResolvedTenant(scope.CompanyId) || string.IsNullOrWhiteSpace(scope.Actor))
                return EndpointHelpers.Forbidden();
            try
            { return await next(invocation); }
            catch (UnauthorizedAccessException) { return EndpointHelpers.Forbidden(); }
            catch (HumanOperatorRequiredException) { return EndpointHelpers.Forbidden(); }
            catch (ArgumentException ex) { return Results.Problem(ex.Message, statusCode: 400); }
            catch (JsonException) { return Results.Problem("The holdings-migration request is malformed.", statusCode: 400); }
            catch (InvalidDataException ex) { return Results.Problem(ex.Message, statusCode: 422); }
            catch (InvalidOperationException ex) { return Results.Problem(ex.Message, statusCode: 409); }
        });

        group.MapPut("/profiles/{profileId}", async (string profileId, HttpContext context) =>
        {
            var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var profile = await JsonSerializer.DeserializeAsync(context.Request.Body,
                HoldingsMigrationJsonContext.Default.HoldingsMigrationProfile, context.RequestAborted)
                ?? throw new ArgumentException("A mapping profile is required.");
            if (profile.ProfileId != profileId)
                throw new ArgumentException("The route and body profile ids differ.");
            var record = await Service(context).SaveProfileAsync(scope.TenantId!, scope.CompanyId!, profile, scope.Actor!, context.RequestAborted);
            return Results.Json(record, HoldingsMigrationJsonContext.Default.HoldingsMigrationProfileRecord);
        }).WithName("SaveHoldingsMigrationProfile").RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapGet("/profiles/{profileId}", async (string profileId, int? revision, HttpContext context) =>
        {
            var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var record = await Service(context).GetProfileAsync(scope.TenantId!, scope.CompanyId!, profileId, revision, context.RequestAborted);
            return record is null ? Results.NotFound() : Results.Json(record, HoldingsMigrationJsonContext.Default.HoldingsMigrationProfileRecord);
        }).WithName("GetHoldingsMigrationProfile");

        group.MapPost("/stages", async (string profileId, string? fileName, HttpContext context) =>
        {
            var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (context.Request.ContentLength > HoldingsSnapshotStager.MaxSourceBytes)
                throw new ArgumentException($"Holdings files are limited to {HoldingsSnapshotStager.MaxSourceBytes} bytes.");
            var stage = await Service(context).StageAsync(scope.TenantId!, scope.CompanyId!, scope.Actor!, profileId,
                fileName ?? "holdings.csv", context.Request.Body, context.RequestAborted);
            return Results.Json(stage, HoldingsMigrationJsonContext.Default.HoldingsMigrationStage);
        }).WithName("StageHoldingsMigrationFile").RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapGet("/stages", async (int? limit, HttpContext context) =>
        {
            var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var stages = await Service(context).ListStagesAsync(scope.TenantId!, scope.CompanyId!, limit, context.RequestAborted);
            return Results.Json(stages, HoldingsMigrationJsonContext.Default.HoldingsStageList);
        }).WithName("ListHoldingsMigrationStages");

        group.MapGet("/stages/{stageId}", async (string stageId, HttpContext context) =>
        {
            var stage = await GetStageAsync(context, stageId);
            return stage is null ? Results.NotFound() : Results.Json(stage, HoldingsMigrationJsonContext.Default.HoldingsMigrationStage);
        }).WithName("GetHoldingsMigrationStage");

        group.MapGet("/stages/{stageId}/rejections.csv", async (string stageId, HttpContext context) =>
        {
            var stage = await GetStageAsync(context, stageId);
            return stage is null ? Results.NotFound() : Results.Text(HoldingsSnapshotCsvWriter.Rejections(stage), "text/csv");
        }).WithName("ExportHoldingsMigrationRejections");

        group.MapGet("/stages/{stageId}/holdings.csv", async (string stageId, HttpContext context) =>
        {
            var stage = await GetStageAsync(context, stageId);
            return stage is null ? Results.NotFound() : Csv(context, HoldingsSnapshotCsvWriter.FromStage(stage));
        }).WithName("ExportHoldingsMigrationStage");

        group.MapGet("/stages/{stageId}/holdings.xlsx", async (string stageId, HttpContext context) =>
        {
            var stage = await GetStageAsync(context, stageId);
            return stage is null ? Results.NotFound()
                : Workbook(context, HoldingsSnapshotCsvWriter.FromStage(stage), "holdings.xlsx");
        }).WithName("ExportHoldingsMigrationStageWorkbook");

        group.MapPost("/stages/{stageId}/accept", async (string stageId, HttpContext context) =>
        {
            OperationsOriginGuard.RequireHumanOperator(
                EndpointAuthorization.ResolveTrustedActionOrigin(context, OperationsActionOriginDto.HumanOperator), "accept a holdings migration");
            var body = await JsonSerializer.DeserializeAsync(context.Request.Body,
                HoldingsMigrationJsonContext.Default.HoldingsMigrationAcceptRequest, context.RequestAborted)
                ?? throw new ArgumentException("An acceptance command is required.");
            var stage = await GetStageAsync(context, stageId) ?? throw new ArgumentException("The stage does not exist.");
            var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var account = await PortfolioImportEndpoints.VerifyAccountAsync(context, body.FinancialAccountId, body.LedgerBookId, stage.AccountId);
            var run = await Service(context).AcceptAsync(stage, body, new PortfolioImportAccountingScope(
                scope.TenantId!, scope.CompanyId!, account.FundId!.Value.ToString("D"), body.FinancialAccountId,
                body.LedgerBookId, body.PeriodId, stage.AsOfDate ?? default, scope.Actor!, account.EntityId), context.RequestAborted);
            return Results.Json(run, PortfolioImportApiJsonContext.Default.PortfolioImportRun);
        }).WithName("AcceptHoldingsMigrationStage").RequireFundScopedWriteTenant()
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapGet("/reconciliations", async (string sourceStageId, string? destinationStageId, Guid? destinationRunId,
            ExchangeIdentityBasis? identityBasis, HttpContext context) =>
        {
            var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (destinationRunId is { } runId)
                await VerifyRunAccountAsync(context, runId);
            var report = await Service(context).ReconcileAsync(scope.TenantId!, scope.CompanyId!, sourceStageId,
                destinationStageId, destinationRunId, context.RequestAborted, identityBasis ?? ExchangeIdentityBasis.SourceIdentifiers);
            return Results.Json(report, HoldingsMigrationJsonContext.Default.HoldingsReconciliationReport);
        }).WithName("ReconcileHoldingsMigration");

        group.MapGet("/runs/{runId:guid}/holdings.csv", async (Guid runId, HttpContext context) =>
        {
            var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            await VerifyRunAccountAsync(context, runId);
            var export = await Service(context).ExportRunAsync(scope.TenantId!, scope.CompanyId!, runId, context.RequestAborted);
            return export is null ? Results.NotFound() : Csv(context, export);
        }).WithName("ExportPortfolioImportRunHoldings");
        group.MapGet("/runs/{runId:guid}/holdings.xlsx", async (Guid runId, HttpContext context) =>
        {
            var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            await VerifyRunAccountAsync(context, runId);
            var export = await Service(context).ExportRunAsync(scope.TenantId!, scope.CompanyId!, runId, context.RequestAborted);
            return export is null ? Results.NotFound() : Workbook(context, export, "holdings.xlsx");
        }).WithName("ExportPortfolioImportRunHoldingsWorkbook");
    }

    private static HoldingsMigrationService Service(HttpContext context)
        => context.RequestServices.GetRequiredService<HoldingsMigrationService>();

    private static Task<HoldingsMigrationStage?> GetStageAsync(HttpContext context, string stageId)
    {
        var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        return Service(context).GetStageAsync(scope.TenantId!, scope.CompanyId!, stageId, context.RequestAborted);
    }

    /// <summary>Run snapshots carry account holdings, so reading one re-checks the run's account binding.</summary>
    private static async Task VerifyRunAccountAsync(HttpContext context, Guid runId)
    {
        var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        var run = await context.RequestServices.GetRequiredService<Meridian.Application.Subscriptions.Services.PortfolioImportRunService>()
            .GetAsync(scope.TenantId!, scope.CompanyId!, runId, context.RequestAborted);
        if (run is not null)
            await PortfolioImportEndpoints.VerifyAccountAsync(context, run.Request.Scope.FinancialAccountId, run.Request.Scope.LedgerBookId,
                run.Request.Options.BrokerAccountId);
    }

    /// <summary>
    /// The same canonical content as the CSV export, as an editable workbook. The content-hash header
    /// identifies that canonical content, so a CSV and a workbook export can be compared.
    /// </summary>
    private static IResult Workbook(HttpContext context, HoldingsExportResult export, string fileName)
    {
        Csv(context, export);
        context.Response.Headers["X-Meridian-Exchange-Format"] = "xlsx";
        return Results.File(ExchangeWorkbookWriter.FromCanonicalCsv(export, HoldingsSnapshotSchema.WorkbookLayout),
            ExchangeWorkbookWriter.ContentType, fileName);
    }

    private static IResult Csv(HttpContext context, HoldingsExportResult export)
    {
        context.Response.Headers["X-Meridian-Exchange-Schema"] = $"{export.SchemaId}/{export.SchemaVersion}";
        context.Response.Headers["X-Meridian-Exchange-Content-Hash"] = export.ContentHash;
        context.Response.Headers["X-Meridian-Exchange-Omitted-Fields"] = export.OmittedFields.Count == 0
            ? "none" : string.Join("; ", export.OmittedFields);
        return Results.Text(export.Csv, "text/csv");
    }
}
