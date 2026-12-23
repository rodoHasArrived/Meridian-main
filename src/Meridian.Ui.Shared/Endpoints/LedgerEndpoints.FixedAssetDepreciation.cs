using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.FundAdministration;
using Meridian.Identity.Auth;
using Meridian.Ledger;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public sealed record RetainDepreciationScheduleRequest(DepreciationScheduleInput Input, string PreviewFingerprint);
public sealed record RunDepreciationScheduleRequest(string FundProfileId, Guid LedgerBookId, int ExpectedVersion);

public static partial class LedgerEndpoints
{
    private static void MapFixedAssetDepreciationEndpoints(WebApplication app, JsonSerializerOptions jsonOptions)
    {
        app.MapGet(UiApiRoutes.LedgerFixedAssetDepreciation, async (HttpContext context) =>
        {
            if (!HasLedgerReadPermission(context))
                return EndpointHelpers.Forbidden();
            if (context.RequestServices.GetService<FixedAssetDepreciationService>() is not { } service)
                return ServiceUnavailable();
            var fund = context.Request.Query["fundProfileId"].ToString();
            if (string.IsNullOrWhiteSpace(fund) || !Guid.TryParse(context.Request.Query["ledgerBookId"], out var book) || book == Guid.Empty)
                return Results.BadRequest(new { error = "Select a fund and ledger book." });
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            return await DepreciationResultAsync(context, async () => Results.Json(await service.GetAsync(tenant.TenantId!, tenant.CompanyId!, fund, book,
                TryResolveActor(context, out _) && EndpointAuthorization.HasPermission(context, UserPermission.ManageLedgerReports),
                TryResolveActor(context, out _) && EndpointAuthorization.HasPermission(context, UserPermission.AdminMaintenance),
                context.RequestAborted).ConfigureAwait(false), jsonOptions)).ConfigureAwait(false);
        }).WithName("GetFixedAssetDepreciation")
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports)
            .RequireWorkstationTenantCompanyScope()
            .Produces<FixedAssetWorkbenchDto>(StatusCodes.Status200OK);

        app.MapPost(UiApiRoutes.LedgerFixedAssetDepreciationPreview, async (HttpContext context) =>
        {
            if (context.RequestServices.GetService<FixedAssetDepreciationService>() is not { } service)
                return ServiceUnavailable();
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            return await DepreciationResultAsync(context, async () =>
            {
                var input = await context.Request.ReadFromJsonAsync<DepreciationScheduleInput>(jsonOptions, context.RequestAborted).ConfigureAwait(false)
                    ?? throw new ArgumentException("Schedule inputs are required.");
                return Results.Json(await service.PreviewAsync(input, tenant.TenantId!, tenant.CompanyId!, context.RequestAborted).ConfigureAwait(false), jsonOptions);
            }).ConfigureAwait(false);
        }).WithName("PreviewDepreciationSchedule").Accepts<DepreciationScheduleInput>("application/json")
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageLedgerReports)
            .RequireWorkstationTenantCompanyScope().RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<DepreciationPreviewDto>(StatusCodes.Status200OK);

        app.MapPost(UiApiRoutes.LedgerFixedAssetDepreciationSchedules, async (HttpContext context) =>
        {
            if (!TryResolveActor(context, out var actor))
                return EndpointHelpers.Forbidden();
            if (context.RequestServices.GetService<FixedAssetDepreciationService>() is not { } service)
                return ServiceUnavailable();
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            return await DepreciationResultAsync(context, async () =>
            {
                var request = await context.Request.ReadFromJsonAsync<RetainDepreciationScheduleRequest>(jsonOptions, context.RequestAborted).ConfigureAwait(false);
                if (request?.Input is null || string.IsNullOrWhiteSpace(request.PreviewFingerprint))
                    throw new ArgumentException("The reviewed schedule and its preview are required.");
                return Results.Json(await service.ConfigureAsync(request.Input, request.PreviewFingerprint, actor, tenant.TenantId!, tenant.CompanyId!,
                    context.RequestAborted).ConfigureAwait(false), jsonOptions);
            }).ConfigureAwait(false);
        }).WithName("RetainDepreciationSchedule").Accepts<RetainDepreciationScheduleRequest>("application/json")
            .RequirePermission(UserPermission.ManageLedgerReports)
            .RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope().RequireFundScopedWriteTenant()
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<DepreciationScheduleDto>(StatusCodes.Status200OK);

        app.MapPost(UiApiRoutes.LedgerFixedAssetDepreciationRun, async (string scheduleId, HttpContext context) =>
        {
            if (!TryResolveActor(context, out _))
                return EndpointHelpers.Forbidden();
            if (context.RequestServices.GetService<IRecurringJournalStore>() is not { } store)
                return ServiceUnavailable();
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            return await DepreciationResultAsync(context, async () =>
            {
                var request = await context.Request.ReadFromJsonAsync<RunDepreciationScheduleRequest>(jsonOptions, context.RequestAborted).ConfigureAwait(false)
                    ?? throw new ArgumentException("The schedule's fund, book and version are required.");
                RecurringScheduleDefinition? definition;
                await using (var session = await store.OpenSessionAsync(context.RequestAborted).ConfigureAwait(false))
                    definition = session.CurrentSchedules.SingleOrDefault(item => string.Equals(item.ScheduleId, scheduleId, StringComparison.OrdinalIgnoreCase)
                        && FixedAssetDepreciationHistory.IsDepreciation(session.GetCurrentTemplate(item.Schedule.TemplateId).Template));
                // Another tenant's or book's schedule answers exactly like one that does not exist.
                if (definition is null || definition.Scope.LedgerBookId != request.LedgerBookId || !SameAccrual(definition.Scope.FundProfileId, request.FundProfileId)
                    || !SameAccrual(definition.Scope.TenantId, tenant.TenantId) || !SameAccrual(definition.Scope.CompanyId, tenant.CompanyId))
                    return Results.NotFound(new { error = "The depreciation schedule was not found for this book." });
                if (context.RequestServices.GetService<RecurringJournalRunner>() is not { } runner)
                    return ServiceUnavailable();
                var now = (context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
                return Results.Json(await runner.RunDueAsync(now, tenant.TenantId, tenant.CompanyId, true, context.RequestAborted,
                    definition.ScheduleId, definition.Scope, request.ExpectedVersion).ConfigureAwait(false), jsonOptions);
            }).ConfigureAwait(false);
        }).WithName("RunDepreciationSchedule").Accepts<RunDepreciationScheduleRequest>("application/json")
            .RequirePermission(UserPermission.ManageLedgerReports)
            .RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope().RequireFundScopedWriteTenant()
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);
    }

    private static async Task<IResult> DepreciationResultAsync(HttpContext context, Func<Task<IResult>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (JsonException) { return Results.BadRequest(new { error = "The request contains invalid JSON or enum values." }); }
        catch (Exception ex) when (ex is ArgumentException or LedgerValidationException) { return Results.BadRequest(new { error = ex.Message }); }
        catch (DepreciationPreviewStaleException ex) { return Results.Conflict(new { code = "DEPRECIATION_PREVIEW_STALE", error = ex.Message }); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException) { return ApiProblemDetails.Conflict(context, ex.Message); }
    }
}
