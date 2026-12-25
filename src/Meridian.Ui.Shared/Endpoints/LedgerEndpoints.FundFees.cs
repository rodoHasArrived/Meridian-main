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

public sealed record RetainFundFeeScheduleRequest(FundFeeScheduleInput Input, string PreviewFingerprint);
public sealed record RunFundFeeScheduleRequest(string FundProfileId, Guid LedgerBookId, int ExpectedVersion);

/// <param name="LastRunOn">The last run to keep, or null to end the schedule before any run.</param>
public sealed record EndFundFeeScheduleRequest(string FundProfileId, Guid LedgerBookId, int ExpectedVersion, DateOnly? LastRunOn, string Reason);

public static partial class LedgerEndpoints
{
    private static void MapFundFeeEndpoints(WebApplication app, JsonSerializerOptions jsonOptions)
    {
        app.MapGet(UiApiRoutes.LedgerFundFees, async (HttpContext context) =>
        {
            if (!HasLedgerReadPermission(context))
                return EndpointHelpers.Forbidden();
            if (context.RequestServices.GetService<FundFeeScheduleService>() is not { } service)
                return ServiceUnavailable();
            var fund = context.Request.Query["fundProfileId"].ToString();
            if (string.IsNullOrWhiteSpace(fund) || !Guid.TryParse(context.Request.Query["ledgerBookId"], out var book) || book == Guid.Empty)
                return Results.BadRequest(new { error = "Select a fund and ledger book." });
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            return await FundFeeResultAsync(context, async () => Results.Json(await service.GetAsync(tenant.TenantId!, tenant.CompanyId!, fund, book,
                TryResolveActor(context, out _) && EndpointAuthorization.HasPermission(context, UserPermission.ManageLedgerReports),
                TryResolveActor(context, out _) && EndpointAuthorization.HasPermission(context, UserPermission.AdminMaintenance),
                context.RequestAborted).ConfigureAwait(false), jsonOptions)).ConfigureAwait(false);
        }).WithName("GetFundFees")
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports)
            .RequireWorkstationTenantCompanyScope()
            .Produces<FundFeeWorkbenchDto>(StatusCodes.Status200OK);

        app.MapPost(UiApiRoutes.LedgerFundFeePreview, async (HttpContext context) =>
        {
            if (context.RequestServices.GetService<FundFeeScheduleService>() is not { } service)
                return ServiceUnavailable();
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            return await FundFeeResultAsync(context, async () => Results.Json(await service.PreviewAsync(
                await ReadFundFeeBodyAsync<FundFeeScheduleInput>(context, jsonOptions).ConfigureAwait(false),
                tenant.TenantId!, tenant.CompanyId!, context.RequestAborted).ConfigureAwait(false), jsonOptions)).ConfigureAwait(false);
        }).WithName("PreviewFundFeeSchedule").Accepts<FundFeeScheduleInput>("application/json")
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageLedgerReports)
            .RequireWorkstationTenantCompanyScope().RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<FundFeePreviewDto>(StatusCodes.Status200OK);

        app.MapPost(UiApiRoutes.LedgerFundFeeSchedules, async (HttpContext context) =>
        {
            if (!TryResolveActor(context, out var actor))
                return EndpointHelpers.Forbidden();
            if (context.RequestServices.GetService<FundFeeScheduleService>() is not { } service)
                return ServiceUnavailable();
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            return await FundFeeResultAsync(context, async () =>
            {
                var request = await ReadFundFeeBodyAsync<RetainFundFeeScheduleRequest>(context, jsonOptions).ConfigureAwait(false);
                if (request.Input is null || string.IsNullOrWhiteSpace(request.PreviewFingerprint))
                    throw new ArgumentException("The reviewed schedule and its preview are required.");
                return Results.Json(await service.ConfigureAsync(request.Input, request.PreviewFingerprint, actor, tenant.TenantId!, tenant.CompanyId!,
                    context.RequestAborted).ConfigureAwait(false), jsonOptions);
            }).ConfigureAwait(false);
        }).WithName("RetainFundFeeSchedule").Accepts<RetainFundFeeScheduleRequest>("application/json")
            .RequirePermission(UserPermission.ManageLedgerReports)
            .RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope().RequireFundScopedWriteTenant()
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<FundFeeScheduleDto>(StatusCodes.Status200OK);

        app.MapPost(UiApiRoutes.LedgerFundFeeRun, async (string scheduleId, HttpContext context) =>
        {
            if (!TryResolveActor(context, out _))
                return EndpointHelpers.Forbidden();
            if (context.RequestServices.GetService<FundFeeScheduleService>() is not { } service)
                return ServiceUnavailable();
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            return await FundFeeResultAsync(context, async () =>
            {
                var request = await ReadFundFeeBodyAsync<RunFundFeeScheduleRequest>(context, jsonOptions).ConfigureAwait(false);
                if (await service.FindAsync(scheduleId, tenant.TenantId!, tenant.CompanyId!, request.FundProfileId, request.LedgerBookId,
                        context.RequestAborted).ConfigureAwait(false) is not { } definition)
                    return FundFeeScheduleNotFound();
                if (context.RequestServices.GetService<RecurringJournalRunner>() is not { } runner)
                    return ServiceUnavailable();
                var now = (context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
                return Results.Json(await runner.RunDueAsync(now, tenant.TenantId, tenant.CompanyId, true, context.RequestAborted,
                    definition.ScheduleId, definition.Scope, request.ExpectedVersion).ConfigureAwait(false), jsonOptions);
            }).ConfigureAwait(false);
        }).WithName("RunFundFeeSchedule").Accepts<RunFundFeeScheduleRequest>("application/json")
            .RequirePermission(UserPermission.ManageLedgerReports)
            .RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope().RequireFundScopedWriteTenant()
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapPost(UiApiRoutes.LedgerFundFeeEnd, async (string scheduleId, HttpContext context) =>
        {
            if (!TryResolveActor(context, out var actor))
                return EndpointHelpers.Forbidden();
            if (context.RequestServices.GetService<FundFeeScheduleService>() is not { } service)
                return ServiceUnavailable();
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            return await FundFeeResultAsync(context, async () =>
            {
                var request = await ReadFundFeeBodyAsync<EndFundFeeScheduleRequest>(context, jsonOptions).ConfigureAwait(false);
                return await service.EndAsync(scheduleId, request.FundProfileId, request.LedgerBookId, request.ExpectedVersion, request.LastRunOn,
                    request.Reason, actor, tenant.TenantId!, tenant.CompanyId!, context.RequestAborted).ConfigureAwait(false) is { } ended
                    ? Results.Json(ended, jsonOptions) : FundFeeScheduleNotFound();
            }).ConfigureAwait(false);
        }).WithName("EndFundFeeSchedule").Accepts<EndFundFeeScheduleRequest>("application/json")
            .RequirePermission(UserPermission.ManageLedgerReports)
            .RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope().RequireFundScopedWriteTenant()
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<FundFeeScheduleDto>(StatusCodes.Status200OK);
    }

    private static IResult FundFeeScheduleNotFound() => Results.NotFound(new { error = "The fee schedule was not found for this book." });

    private static async Task<T> ReadFundFeeBodyAsync<T>(HttpContext context, JsonSerializerOptions jsonOptions) where T : class
        => await context.Request.ReadFromJsonAsync<T>(jsonOptions, context.RequestAborted).ConfigureAwait(false)
            ?? throw new ArgumentException("The request body is required.");

    private static async Task<IResult> FundFeeResultAsync(HttpContext context, Func<Task<IResult>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (FundFeePreviewStaleException ex) { return Results.Conflict(new { code = "FUND_FEE_PREVIEW_STALE", error = ex.Message }); }
        catch (JsonException) { return Results.BadRequest(new { error = "The request contains invalid JSON or enum values." }); }
        catch (Exception ex) when (ex is ArgumentException or LedgerValidationException) { return Results.BadRequest(new { error = ex.Message }); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException) { return ApiProblemDetails.Conflict(context, ex.Message); }
    }
}
