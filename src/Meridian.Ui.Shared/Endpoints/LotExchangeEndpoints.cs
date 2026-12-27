using System.Text.Json;
using Meridian.Application.Subscriptions.HoldingsMigration;
using Meridian.Contracts.Tenancy;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// File-based open-lot exchange (<c>meridian.open-lots</c> v1). Profiles and stages are retained evidence
/// with no financial effect; tie-out, comparison and export are read-only.
/// </summary>
public static class LotExchangeEndpoints
{
    public static void MapLotExchangeEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/portfolio/lot-exchange").WithTags("Open Lot Exchange")
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageFundStructure);
        group.AddEndpointFilter(async (invocation, next) =>
        {
            var scope = HttpContextWorkstationTenantContextAccessor.Resolve(invocation.HttpContext);
            if (!scope.HasTenantScope || !TenantReadPredicate.IsResolvedTenant(scope.CompanyId) || string.IsNullOrWhiteSpace(scope.Actor))
                return EndpointHelpers.Forbidden();
            try
            { return await next(invocation); }
            catch (UnauthorizedAccessException) { return EndpointHelpers.Forbidden(); }
            catch (ArgumentException ex) { return Results.Problem(ex.Message, statusCode: 400); }
            catch (JsonException) { return Results.Problem("The lot-exchange request is malformed.", statusCode: 400); }
            catch (InvalidDataException ex) { return Results.Problem(ex.Message, statusCode: 422); }
            catch (OverflowException) { return Results.Problem("The quantities or amounts are too large to be totalled exactly.", statusCode: 422); }
            catch (InvalidOperationException ex) { return Results.Problem(ex.Message, statusCode: 409); }
        });

        group.MapPut("/profiles/{profileId}", async (string profileId, HttpContext context) =>
        {
            var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var profile = await JsonSerializer.DeserializeAsync(context.Request.Body, LotExchangeJsonContext.Default.LotExchangeProfile, context.RequestAborted)
                ?? throw new ArgumentException("A mapping profile is required.");
            if (profile.ProfileId != profileId)
                throw new ArgumentException("The route and body profile ids differ.");
            return Results.Json(await Service(context).SaveProfileAsync(scope.TenantId!, scope.CompanyId!, profile, scope.Actor!, context.RequestAborted),
                LotExchangeJsonContext.Default.LotExchangeProfileRecord);
        }).WithName("SaveLotExchangeProfile").RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapGet("/profiles", async (HttpContext context) =>
        {
            var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            return Results.Json(await Service(context).ListProfilesAsync(scope.TenantId!, scope.CompanyId!, context.RequestAborted),
                LotExchangeJsonContext.Default.LotProfileList);
        }).WithName("ListLotExchangeProfiles");

        group.MapGet("/profiles/{profileId}", async (string profileId, int? revision, HttpContext context) =>
        {
            var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var record = await Service(context).GetProfileAsync(scope.TenantId!, scope.CompanyId!, profileId, revision, context.RequestAborted);
            return record is null ? Results.NotFound() : Results.Json(record, LotExchangeJsonContext.Default.LotExchangeProfileRecord);
        }).WithName("GetLotExchangeProfile");

        group.MapPost("/stages", async (string profileId, string? fileName, HttpContext context) =>
        {
            var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (context.Request.ContentLength > HoldingsSnapshotStager.MaxSourceBytes)
                throw new ArgumentException($"Lot files are limited to {HoldingsSnapshotStager.MaxSourceBytes} bytes.");
            var stage = await Service(context).StageAsync(scope.TenantId!, scope.CompanyId!, scope.Actor!, profileId,
                fileName ?? "lots.csv", context.Request.Body, context.RequestAborted);
            return Results.Json(stage, LotExchangeJsonContext.Default.LotExchangeStage);
        }).WithName("StageLotFile").RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapGet("/stages", async (int? limit, HttpContext context) =>
        {
            var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            return Results.Json(await Service(context).ListStagesAsync(scope.TenantId!, scope.CompanyId!, limit, context.RequestAborted),
                LotExchangeJsonContext.Default.LotStageList);
        }).WithName("ListLotStages");

        group.MapGet("/stages/{stageId}", async (string stageId, HttpContext context) =>
            await GetStageAsync(context, stageId) is { } stage ? Results.Json(stage, LotExchangeJsonContext.Default.LotExchangeStage) : Results.NotFound())
            .WithName("GetLotStage");

        group.MapGet("/stages/{stageId}/rejections.csv", async (string stageId, HttpContext context) =>
            await GetStageAsync(context, stageId) is { } stage ? Results.Text(LotExchangeCsvWriter.Rejections(stage), "text/csv") : Results.NotFound())
            .WithName("ExportLotRejections");

        group.MapGet("/stages/{stageId}/lots.csv", async (string stageId, HttpContext context) =>
        {
            if (await GetStageAsync(context, stageId) is not { } stage)
                return Results.NotFound();
            var export = LotExchangeCsvWriter.FromStage(stage);
            ExchangeExportHeaders.Write(context, export);
            return Results.Text(export.Csv, "text/csv");
        }).WithName("ExportLotStage");

        group.MapGet("/stages/{stageId}/lots.xlsx", async (string stageId, HttpContext context) =>
        {
            if (await GetStageAsync(context, stageId) is not { } stage)
                return Results.NotFound();
            var export = LotExchangeCsvWriter.FromStage(stage);
            ExchangeExportHeaders.Write(context, export);
            context.Response.Headers["X-Meridian-Exchange-Format"] = "xlsx";
            return Results.File(ExchangeWorkbookWriter.FromCanonicalCsv(export, LotExchangeSchema.WorkbookLayout), ExchangeWorkbookWriter.ContentType, "lots.xlsx");
        }).WithName("ExportLotStageWorkbook");

        group.MapGet("/tie-outs", async (string lotStageId, string holdingsStageId, ExchangeIdentityBasis? identityBasis, HttpContext context) =>
        {
            var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            return Results.Json(await Service(context).TieOutAsync(scope.TenantId!, scope.CompanyId!, lotStageId, holdingsStageId,
                identityBasis ?? ExchangeIdentityBasis.SourceIdentifiers, context.RequestAborted), LotExchangeJsonContext.Default.LotTieOutReport);
        }).WithName("TieOutLots");

        group.MapGet("/comparisons", async (string sourceStageId, string destinationStageId, LotMatchBasis matchBasis,
            ExchangeIdentityBasis? identityBasis, HttpContext context) =>
        {
            var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            return Results.Json(await Service(context).CompareAsync(scope.TenantId!, scope.CompanyId!, sourceStageId, destinationStageId, matchBasis,
                identityBasis ?? ExchangeIdentityBasis.SourceIdentifiers, context.RequestAborted), LotExchangeJsonContext.Default.LotComparisonReport);
        }).WithName("CompareLots");
    }

    private static LotExchangeService Service(HttpContext context) => context.RequestServices.GetRequiredService<LotExchangeService>();

    private static Task<LotExchangeStage?> GetStageAsync(HttpContext context, string stageId)
    {
        var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        return Service(context).GetStageAsync(scope.TenantId!, scope.CompanyId!, stageId, context.RequestAborted);
    }
}
