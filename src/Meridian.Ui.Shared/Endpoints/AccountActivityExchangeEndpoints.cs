using System.Text.Json;
using Meridian.Application.Subscriptions.HoldingsMigration;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// File-based account-activity exchange (<c>meridian.account-activity</c> v1). Profiles and stages
/// are retained evidence with no financial effect; retention appends source observations to the
/// account's activity register and posts nothing; roll-forward and export are read-only.
/// </summary>
public static class AccountActivityExchangeEndpoints
{
    public static void MapAccountActivityExchangeEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/portfolio/activity-exchange").WithTags("Account Activity Exchange")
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
            catch (JsonException) { return Results.Problem("The activity-exchange request is malformed.", statusCode: 400); }
            catch (InvalidDataException ex) { return Results.Problem(ex.Message, statusCode: 422); }
            catch (InvalidOperationException ex) { return Results.Problem(ex.Message, statusCode: 409); }
        });

        group.MapPut("/profiles/{profileId}", async (string profileId, HttpContext context) =>
        {
            var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var profile = await JsonSerializer.DeserializeAsync(context.Request.Body,
                AccountActivityJsonContext.Default.AccountActivityProfile, context.RequestAborted)
                ?? throw new ArgumentException("A mapping profile is required.");
            if (profile.ProfileId != profileId)
                throw new ArgumentException("The route and body profile ids differ.");
            var record = await Service(context).SaveProfileAsync(scope.TenantId!, scope.CompanyId!, profile, scope.Actor!, context.RequestAborted);
            return Results.Json(record, AccountActivityJsonContext.Default.AccountActivityProfileRecord);
        }).WithName("SaveAccountActivityProfile").RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapGet("/profiles", async (HttpContext context) =>
        {
            var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var profiles = await Service(context).ListProfilesAsync(scope.TenantId!, scope.CompanyId!, context.RequestAborted);
            return Results.Json(profiles, AccountActivityJsonContext.Default.AccountActivityProfileList);
        }).WithName("ListAccountActivityProfiles");

        group.MapGet("/profiles/{profileId}", async (string profileId, int? revision, HttpContext context) =>
        {
            var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var record = await Service(context).GetProfileAsync(scope.TenantId!, scope.CompanyId!, profileId, revision, context.RequestAborted);
            return record is null ? Results.NotFound() : Results.Json(record, AccountActivityJsonContext.Default.AccountActivityProfileRecord);
        }).WithName("GetAccountActivityProfile");

        group.MapPost("/stages", async (string profileId, string? fileName, HttpContext context) =>
        {
            var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            if (context.Request.ContentLength > HoldingsSnapshotStager.MaxSourceBytes)
                throw new ArgumentException($"Activity files are limited to {HoldingsSnapshotStager.MaxSourceBytes} bytes.");
            var stage = await Service(context).StageAsync(scope.TenantId!, scope.CompanyId!, scope.Actor!, profileId,
                fileName ?? "activity.csv", context.Request.Body, context.RequestAborted);
            return Results.Json(stage, AccountActivityJsonContext.Default.AccountActivityStage);
        }).WithName("StageAccountActivityFile").RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapGet("/stages", async (int? limit, HttpContext context) =>
        {
            var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var stages = await Service(context).ListStagesAsync(scope.TenantId!, scope.CompanyId!, limit, context.RequestAborted);
            return Results.Json(stages, AccountActivityJsonContext.Default.AccountActivityStageList);
        }).WithName("ListAccountActivityStages");

        group.MapGet("/stages/{stageId}/retention", async (string stageId, HttpContext context) =>
        {
            var stage = await GetStageAsync(context, stageId);
            return stage is null ? Results.NotFound() : Results.Json(
                await Service(context).GetRetentionAsync(stage, context.RequestAborted),
                AccountActivityJsonContext.Default.AccountActivityStageRetention);
        }).WithName("GetAccountActivityStageRetention");

        group.MapGet("/stages/{stageId}", async (string stageId, HttpContext context) =>
        {
            var stage = await GetStageAsync(context, stageId);
            return stage is null ? Results.NotFound() : Results.Json(stage, AccountActivityJsonContext.Default.AccountActivityStage);
        }).WithName("GetAccountActivityStage");

        group.MapGet("/stages/{stageId}/rejections.csv", async (string stageId, HttpContext context) =>
        {
            var stage = await GetStageAsync(context, stageId);
            return stage is null ? Results.NotFound() : Results.Text(AccountActivityCsvWriter.Rejections(stage), "text/csv");
        }).WithName("ExportAccountActivityRejections");

        group.MapGet("/stages/{stageId}/activity.csv", async (string stageId, HttpContext context) =>
        {
            var stage = await GetStageAsync(context, stageId);
            return stage is null ? Results.NotFound() : Csv(context, AccountActivityCsvWriter.FromStage(stage));
        }).WithName("ExportAccountActivityStage");

        group.MapGet("/stages/{stageId}/activity.xlsx", async (string stageId, HttpContext context) =>
        {
            var stage = await GetStageAsync(context, stageId);
            return stage is null ? Results.NotFound()
                : Workbook(context, AccountActivityCsvWriter.FromStage(stage), AccountActivitySchema.WorkbookLayout, "activity.xlsx");
        }).WithName("ExportAccountActivityStageWorkbook");

        group.MapPost("/stages/{stageId}/retain", async (string stageId, HttpContext context) =>
        {
            OperationsOriginGuard.RequireHumanOperator(
                EndpointAuthorization.ResolveTrustedActionOrigin(context, OperationsActionOriginDto.HumanOperator), "retain imported account activity");
            var body = await JsonSerializer.DeserializeAsync(context.Request.Body,
                AccountActivityJsonContext.Default.AccountActivityRetainRequest, context.RequestAborted)
                ?? throw new ArgumentException("A retention command is required.");
            var stage = await GetStageAsync(context, stageId) ?? throw new ArgumentException("The stage does not exist.");
            var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var receipt = await Service(context).RetainAsync(stage, body, scope.Actor!, context.RequestAborted);
            return Results.Json(receipt, AccountActivityJsonContext.Default.AccountActivityRetentionReceipt);
        }).WithName("RetainAccountActivityStage").RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapGet("/registers/activity.csv", async (string sourceSystem, string accountId, HttpContext context) =>
        {
            var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var register = await Service(context).GetRegisterAsync(scope.TenantId!, scope.CompanyId!, sourceSystem, accountId, context.RequestAborted);
            if (register.Entries.Count == 0)
                return Results.NotFound();
            context.Response.Headers["X-Meridian-Exchange-Register-Head"] = register.HeadHash;
            return Csv(context, AccountActivityCsvWriter.FromRegister(register));
        }).WithName("ExportAccountActivityRegister");

        group.MapGet("/registers/activity.xlsx", async (string sourceSystem, string accountId, HttpContext context) =>
        {
            var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var register = await Service(context).GetRegisterAsync(scope.TenantId!, scope.CompanyId!, sourceSystem, accountId, context.RequestAborted);
            if (register.Entries.Count == 0)
                return Results.NotFound();
            context.Response.Headers["X-Meridian-Exchange-Register-Head"] = register.HeadHash;
            return Workbook(context, AccountActivityCsvWriter.FromRegister(register), AccountActivitySchema.WorkbookLayout, "activity-register.xlsx");
        }).WithName("ExportAccountActivityRegisterWorkbook");

        group.MapGet("/roll-forwards", async (string openingStageId, string closingStageId, ActivityCashDateBasis cashDateBasis,
            string? activityStageId, string? activitySourceSystem, ExchangeIdentityBasis? identityBasis, HttpContext context) =>
        {
            var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            var report = await Service(context).RollForwardAsync(scope.TenantId!, scope.CompanyId!, openingStageId, closingStageId,
                cashDateBasis, activityStageId, activitySourceSystem, context.RequestAborted, identityBasis ?? ExchangeIdentityBasis.SourceIdentifiers);
            return Results.Json(report, AccountActivityJsonContext.Default.AccountActivityRollForwardReport);
        }).WithName("RollForwardAccountActivity");
    }

    private static AccountActivityExchangeService Service(HttpContext context)
        => context.RequestServices.GetRequiredService<AccountActivityExchangeService>();

    private static Task<AccountActivityStage?> GetStageAsync(HttpContext context, string stageId)
    {
        var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        return Service(context).GetStageAsync(scope.TenantId!, scope.CompanyId!, stageId, context.RequestAborted);
    }

    /// <summary>
    /// The same canonical content as the CSV export, as an editable workbook. The content-hash header
    /// identifies that canonical content, so a CSV and a workbook export can be compared.
    /// </summary>
    private static IResult Workbook(HttpContext context, HoldingsExportResult export, ExchangeWorkbookLayout layout, string fileName)
    {
        Csv(context, export);
        context.Response.Headers["X-Meridian-Exchange-Format"] = "xlsx";
        return Results.File(ExchangeWorkbookWriter.FromCanonicalCsv(export, layout), ExchangeWorkbookWriter.ContentType, fileName);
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
