using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.FundAdministration;
using Meridian.Identity.Auth;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public sealed record ConfigureRecurringJournalRequest(RecurringJournalScheduleSnapshot Schedule,
    JournalTemplate Template, RecurringJournalScope Scope, IReadOnlyList<JournalEvidenceReference> Evidence,
    int ExpectedScheduleVersion, int ExpectedTemplateVersion);
public sealed record RestoreRecurringJournalDefinitionsRequest(string ScheduleId, int ScheduleVersion,
    int TemplateVersion, string Reason);

/// <summary>Registers or replaces one fixed asset on a fund book's depreciation register.</summary>
public sealed record RegisterFixedAssetRequest(string FundProfileId, Guid LedgerBookId, FixedAssetRecord Asset,
    string EvidenceUri, DateOnly? RetiredOn = null, DateOnly? DepreciatedThrough = null);

public static partial class LedgerEndpoints
{
    private static void MapFixedAssetRegisterEndpoints(WebApplication app, JsonSerializerOptions jsonOptions)
    {
        app.MapGet(UiApiRoutes.LedgerFixedAssetRegister, async (HttpContext context) =>
        {
            if (!HasLedgerReadPermission(context))
                return EndpointHelpers.Forbidden();
            var register = context.RequestServices.GetService<IFixedAssetRegister>();
            if (register is null)
                return ServiceUnavailable();
            var fund = context.Request.Query["fundProfileId"].ToString();
            if (string.IsNullOrWhiteSpace(fund) || !Guid.TryParse(context.Request.Query["ledgerBookId"], out var book) || book == Guid.Empty)
                return Results.BadRequest(new { error = "The fixed-asset register requires an exact fund and ledger book." });
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            try
            {
                return Results.Json(await register.ListAsync(tenant.TenantId!, tenant.CompanyId!, fund, book,
                    context.RequestAborted).ConfigureAwait(false), jsonOptions);
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException)
            { return Results.Problem("The fixed-asset register is unavailable.", statusCode: StatusCodes.Status503ServiceUnavailable); }
        }).WithName("ListFixedAssetRegister")
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports)
            .RequireWorkstationTenantCompanyScope()
            .Produces<IReadOnlyList<FixedAssetRegisterEntry>>(StatusCodes.Status200OK);

        app.MapPost(UiApiRoutes.LedgerFixedAssetRegister, async (HttpContext context) =>
        {
            if (!TryResolveActor(context, out var actor))
                return EndpointHelpers.Forbidden();
            var register = context.RequestServices.GetService<IFixedAssetRegister>();
            if (register is null)
                return ServiceUnavailable();
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            try
            {
                var request = await context.Request.ReadFromJsonAsync<RegisterFixedAssetRequest>(jsonOptions, context.RequestAborted).ConfigureAwait(false);
                if (request?.Asset is null || string.IsNullOrWhiteSpace(request.FundProfileId) || string.IsNullOrWhiteSpace(request.EvidenceUri))
                    return Results.BadRequest(new { error = "Fund, ledger book, asset and retained evidence are required." });
                // One asset the book cannot depreciate would block every run, so it is refused here. An
                // already registered one can still be retired, which clears that block.
                if (request.RetiredOn is null && context.RequestServices.GetService<ILedgerJournalStore>() is { } ledger)
                {
                    var book = await ledger.GetLedgerBookAsync(request.LedgerBookId, context.RequestAborted).ConfigureAwait(false);
                    if (book is null || !string.Equals(book.FundProfileId, request.FundProfileId.Trim(), StringComparison.OrdinalIgnoreCase))
                        return Results.BadRequest(new { error = "The ledger book was not found for this fund." });
                    if (FixedAssetDepreciationPlanner.UnsupportedReason(request.Asset, book.BaseCurrency) is { } unsupported)
                        return Results.BadRequest(new { error = unsupported });
                }
                var now = (context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
                var saved = await register.UpsertAsync(new FixedAssetRegisterEntry(request.Asset, tenant.TenantId!, tenant.CompanyId!,
                    request.FundProfileId, request.LedgerBookId, actor, now, request.EvidenceUri, request.RetiredOn)
                { DepreciatedThrough = request.DepreciatedThrough },
                    context.RequestAborted).ConfigureAwait(false);
                return Results.Json(saved, jsonOptions);
            }
            catch (JsonException) { return Results.BadRequest(new { error = "The fixed-asset request contains invalid JSON or enum values." }); }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            { return ApiProblemDetails.Conflict(context, ex.Message); }
        }).WithName("RegisterFixedAsset").Accepts<RegisterFixedAssetRequest>("application/json")
            .RequirePermission(UserPermission.ManageLedgerReports)
            .RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope().RequireFundScopedWriteTenant()
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);
    }

    private static void MapRecurringJournalEndpoints(WebApplication app, JsonSerializerOptions jsonOptions)
    {
        // Cadence, method and account type are Ledger enums without a converter of their own, and the host's
        // options have none either, so these pages' readable names would be refused. Numbers still bind.
        var namedEnums = new JsonSerializerOptions(jsonOptions);
        namedEnums.Converters.Add(new JsonStringEnumConverter());
        MapFixedAssetRegisterEndpoints(app, namedEnums);
        MapFixedAssetDepreciationEndpoints(app, namedEnums);
        MapAccrualScheduleEndpoints(app, namedEnums);
        MapFundFeeEndpoints(app, namedEnums);
        app.MapGet(UiApiRoutes.LedgerJournalAutomationRecurringOccurrences, async (HttpContext context) =>
        {
            if (!HasLedgerReadPermission(context))
                return EndpointHelpers.Forbidden();
            var source = context.RequestServices.GetService<IRecurringJournalQueueSource>();
            if (source is null)
                return ServiceUnavailable();
            var fund = context.Request.Query["fundProfileId"].ToString();
            var entity = context.Request.Query["entityId"].ToString();
            if (string.IsNullOrWhiteSpace(fund) || string.IsNullOrWhiteSpace(entity) ||
                !Guid.TryParse(context.Request.Query["ledgerBookId"], out var book) || book == Guid.Empty)
                return Results.BadRequest(new { error = "The recurring queue requires exact fund, ledger book and entity scope." });
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            try
            {
                return Results.Json(await source.GetQueueAsync(fund, book, entity, context.RequestAborted,
                    tenant.TenantId, tenant.CompanyId).ConfigureAwait(false), jsonOptions);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException)
            { return Results.Problem("The durable recurring journal queue is unavailable.", statusCode: StatusCodes.Status503ServiceUnavailable); }
        }).WithName("ListRecurringJournalOccurrences")
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports)
            .RequireWorkstationTenantCompanyScope()
            .Produces<RecurringJournalQueueDto>(StatusCodes.Status200OK);

        app.MapPost(UiApiRoutes.LedgerJournalAutomationRecurringInitialize, async (HttpContext context) =>
        {
            if (!TryResolveActor(context, out _))
                return EndpointHelpers.Forbidden();
            // Provision whichever store the host composed (file or ledger database), never a fallback.
            var composed = context.RequestServices.GetService<IRecurringJournalStore>();
            if (composed is not IRecurringJournalStoreProvisioning store)
                return ServiceUnavailable();
            try
            {
                // A host moving to the ledger database carries its retained file state forward once,
                // so earlier claims and draft identities are not reissued.
                if (composed is PostgresRecurringJournalStore database)
                    await database.InitializeAsync(context.RequestServices.GetService<FileRecurringJournalStore>(), context.RequestAborted).ConfigureAwait(false);
                else
                    await store.InitializeAsync(context.RequestAborted).ConfigureAwait(false);
                return Results.Ok(new { initialized = true });
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Data.Common.DbException)
            { return ApiProblemDetails.Conflict(context, "Recurring state cannot be initialized. Restore its retained snapshot and initialization marker."); }
        }).WithName("InitializeRecurringJournalStore").RequirePermission(UserPermission.AdminMaintenance)
            .RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope()
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapPost(UiApiRoutes.LedgerJournalAutomationRecurringSchedules,
            async (HttpContext context) =>
        {
            if (!TryResolveActor(context, out var actor))
                return EndpointHelpers.Forbidden();
            var store = context.RequestServices.GetService<IRecurringJournalStore>();
            var periodAuthority = context.RequestServices.GetService<IRecurringJournalPeriodAuthority>();
            if (store is null || periodAuthority is null)
                return ServiceUnavailable();
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            try
            {
                // Round-trip the workstation's string-valued cadence, ledger view and line-side enums.
                var request = await context.Request.ReadFromJsonAsync<ConfigureRecurringJournalRequest>(
                    jsonOptions, context.RequestAborted).ConfigureAwait(false);
                if (request?.Schedule is null || request.Template is null || request.Scope is null || request.Evidence is null)
                    return Results.BadRequest(new { error = "Schedule, template, scope and source evidence collection are required." });
                var scope = request.Scope with { TenantId = tenant.TenantId!, CompanyId = tenant.CompanyId! };
                await periodAuthority.ResolveAsync(scope, request.Schedule.AnchorDate, context.RequestAborted).ConfigureAwait(false);
                await using var session = await store.OpenSessionAsync(context.RequestAborted).ConfigureAwait(false);
                var prior = session.Schedules.LastOrDefault(s => string.Equals(s.ScheduleId, request.Schedule.ScheduleId, StringComparison.OrdinalIgnoreCase));
                if (prior is not null && prior.Scope != scope)
                    return EndpointHelpers.Forbidden();
                var template = session.Templates.LastOrDefault(t => string.Equals(t.TemplateId, request.Template.TemplateId, StringComparison.OrdinalIgnoreCase));
                if (template is not null && template.Scope != scope)
                    return EndpointHelpers.Forbidden();
                if (!string.Equals(request.Template.TemplateId, request.Schedule.TemplateId, StringComparison.OrdinalIgnoreCase))
                    return Results.BadRequest(new { error = "Schedule and template identity must match." });
                if (request.Template.Calculation is { } calculation &&
                    context.RequestServices.GetService<RecurringJournalRunner>()?.SupportsCalculation(calculation.Kind) != true)
                    return Results.BadRequest(new { error = $"Posting calculation '{calculation.Kind}' is not available on this host." });
                if (request.Template.Calculation is { } stated &&
                    context.RequestServices.GetService<RecurringJournalRunner>()?.MissingCalculationInputs(stated) is { Count: > 0 } missing)
                    return Results.BadRequest(new { error = $"Posting calculation '{stated.Kind}' needs the template input(s): {string.Join(", ", missing)}." });
                var now = (context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
                var schedule = request.Schedule with
                {
                    CreatedBy = prior?.Schedule.CreatedBy ?? actor,
                    CreatedAtUtc = prior?.Schedule.CreatedAtUtc ?? now
                };
                var saved = await session.ConfigureAsync(schedule.ToSchedule(), request.Template, scope, request.Evidence,
                    actor, request.ExpectedScheduleVersion, request.ExpectedTemplateVersion, now, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(saved, jsonOptions);
            }
            catch (JsonException) { return Results.BadRequest(new { error = "The recurring schedule request contains invalid JSON or enum values." }); }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            { return ApiProblemDetails.Conflict(context, ex.Message); }
        }).WithName("ConfigureRecurringJournalSchedule").Accepts<ConfigureRecurringJournalRequest>("application/json")
            .RequirePermission(UserPermission.ManageLedgerReports)
            .RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope().RequireFundScopedWriteTenant()
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapPost(UiApiRoutes.LedgerJournalAutomationRecurringRestore,
            async (RestoreRecurringJournalDefinitionsRequest request, HttpContext context) =>
        {
            if (!TryResolveActor(context, out var actor))
                return EndpointHelpers.Forbidden();
            var store = context.RequestServices.GetService<IRecurringJournalStore>();
            if (store is null)
                return ServiceUnavailable();
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            try
            {
                await using var session = await store.OpenSessionAsync(context.RequestAborted).ConfigureAwait(false);
                var schedule = session.GetCurrentSchedule(request.ScheduleId);
                if (!string.Equals(schedule.Scope.TenantId, tenant.TenantId, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(schedule.Scope.CompanyId, tenant.CompanyId, StringComparison.OrdinalIgnoreCase))
                    return EndpointHelpers.Forbidden();
                await session.ActivateDefinitionsAsync(request.ScheduleId, request.ScheduleVersion, request.TemplateVersion,
                    actor, request.Reason, (context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow(),
                    context.RequestAborted).ConfigureAwait(false);
                return Results.Ok(new { restored = true });
            }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            { return ApiProblemDetails.Conflict(context, ex.Message); }
        }).WithName("RestoreRecurringJournalDefinitions").RequirePermission(UserPermission.ManageLedgerReports)
            .RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope().RequireFundScopedWriteTenant()
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);
    }
}
