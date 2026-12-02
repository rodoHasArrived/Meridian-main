using System.Text.Json;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Services;
using Meridian.FinancialOperations.Intercompany;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// The amendment and renewal workflow (ADR-036): profile coverage gaps, field-level proposal changes, drafting re-pinned
/// accounting profile revisions after legal approval, and the reviewed per-tenant expiry horizon. Nothing here approves
/// legal terms or accounting configuration, and nothing posts.
/// </summary>
public static class IntercompanyAmendmentEndpoints
{
    private const string Agreements = "/api/fund-structure/intercompany-agreements";
    private const string Horizon = "/api/ledger/intercompany/obligation-horizon";

    public static void MapIntercompanyAmendmentEndpoints(this WebApplication app, JsonSerializerOptions options)
    {
        var json = IntercompanyAmendmentJsonContext.Default;

        app.MapGet("/api/ledger/intercompany/profile-coverage", async (Guid ledgerBookId, DateOnly from, DateOnly through, HttpContext http) =>
        {
            var service = http.RequestServices.GetService<IntercompanyAmendmentService>();
            if (service is null)
                return Unavailable();
            if (!await IntercompanyOperationsEndpoints.BookAllowedAsync(http, ledgerBookId).ConfigureAwait(false))
                return EndpointHelpers.Forbidden();
            using var reportAccess = IntercompanyLedgerReadPermissionScope.TryEnter(http);
            if (reportAccess is null)
                return EndpointHelpers.Forbidden();
            return await RunAsync(async () => Results.Json(await service.GetAsync(Context(http), ledgerBookId, from, through,
                http.RequestAborted).ConfigureAwait(false), json.IntercompanyProfileCoverageDto)).ConfigureAwait(false);
        }).RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope()
            .RequireAnyPermission(UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports, UserPermission.AdminMaintenance);

        app.MapGet(Agreements + "/{id:guid}/proposals/{proposalId:guid}/changes", async (Guid id, Guid proposalId, HttpContext http) =>
        {
            var service = http.RequestServices.GetService<IntercompanyAmendmentService>();
            return service is null ? Unavailable() : await RunAsync(async () => Results.Json(await service.GetProposalChangesAsync(Context(http), id,
                proposalId, http.RequestAborted).ConfigureAwait(false), json.IntercompanyAgreementProposalChangesDto)).ConfigureAwait(false);
        }).RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope()
            .RequireAnyPermission(UserPermission.ManageFundStructure, UserPermission.ManageDirectLending,
                UserPermission.ManageCompliance, UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports, UserPermission.AdminMaintenance);

        app.MapPost(Agreements + "/{id:guid}/profile-repins", async (Guid id, DraftIntercompanyProfileRepinsRequest request, HttpContext http) =>
        {
            var service = http.RequestServices.GetService<IntercompanyAmendmentService>();
            if (service is null)
                return Unavailable();
            // Every dependent profile must be within the operator's organization and party grants before anything is drafted.
            return await RunAsync(async () => Results.Json(await service.DraftRepinsAsync(Context(http), id, request,
                (profile, legal, _) => IntercompanyAccountingArrangementEndpoints.CanAccessAsync(http, profile.OrganizationId,
                    legal.Terms.PartyOneId, legal.Terms.PartyTwoId), http.RequestAborted).ConfigureAwait(false),
                json.IntercompanyProfileRepinResultDto)).ConfigureAwait(false);
        }).RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope().RequireFundScopedWriteTenant()
            .RequireAnyPermission(UserPermission.ManageFundStructure, UserPermission.AdminMaintenance)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapGet(Horizon, async (HttpContext http) =>
        {
            var service = http.RequestServices.GetService<IntercompanyObligationHorizonService>();
            return service is null ? Unavailable() : await RunAsync(async () => Results.Json(await service.GetAsync(Tenant(http),
                http.RequestAborted).ConfigureAwait(false), json.IntercompanyObligationHorizonDto)).ConfigureAwait(false);
        }).RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope()
            .RequireAnyPermission(UserPermission.ViewLedgerReports, UserPermission.ManageLedgerReports, UserPermission.AdminMaintenance);

        app.MapPost(Horizon, async (ProposeIntercompanyObligationHorizonRequest request, HttpContext http) =>
        {
            var service = http.RequestServices.GetService<IntercompanyObligationHorizonService>();
            if (service is null)
                return Unavailable();
            if (!EndpointAuthorization.TryResolveActor(http, out var actor))
                return Results.Unauthorized();
            var scope = HttpContextWorkstationTenantContextAccessor.Resolve(http);
            return await RunAsync(async () => Results.Json(await service.ProposeAsync(Tenant(http), scope.CompanyId, actor!, request,
                http.RequestAborted).ConfigureAwait(false), json.IntercompanyObligationHorizonSettingDto)).ConfigureAwait(false);
        }).RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope().RequireFundScopedWriteTenant()
            .RequireAnyPermission(UserPermission.ManageLedgerReports, UserPermission.AdminMaintenance)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapPost(Horizon + "/{settingId:guid}/decisions", async (Guid settingId, DecideIntercompanyObligationHorizonRequest request, HttpContext http) =>
        {
            var service = http.RequestServices.GetService<IntercompanyObligationHorizonService>();
            if (service is null)
                return Unavailable();
            if (!EndpointAuthorization.TryResolveActor(http, out var actor))
                return Results.Unauthorized();
            return await RunAsync(async () => Results.Json(await service.DecideAsync(Tenant(http), actor!, settingId, request,
                http.RequestAborted).ConfigureAwait(false), json.IntercompanyObligationHorizonSettingDto)).ConfigureAwait(false);
        }).RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope().RequireFundScopedWriteTenant()
            .RequireAnyPermission(UserPermission.ManageLedgerReports, UserPermission.AdminMaintenance)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);
    }

    /// <summary>The horizon a monitor or work-queue read uses: the caller's value, else the tenant's reviewed default, else 30 days.</summary>
    internal static async Task<int> HorizonAsync(HttpContext http, string tenantId, int? requested)
        => requested ?? (http.RequestServices.GetService<IntercompanyObligationHorizonService>() is { } service
            ? await service.ResolveAsync(tenantId, null, http.RequestAborted).ConfigureAwait(false)
            : IntercompanyObligationHorizonDefaults.Days);

    private static IntercompanyAgreementCallContext Context(HttpContext http)
    {
        var scope = HttpContextWorkstationTenantContextAccessor.Resolve(http);
        return new(Tenant(http), scope.Actor ?? throw new UnauthorizedAccessException("An authenticated operator is required."));
    }

    private static string Tenant(HttpContext http) => HttpContextWorkstationTenantContextAccessor.Resolve(http).TenantId
        ?? throw new UnauthorizedAccessException("A tenant scope is required.");

    private static async Task<IResult> RunAsync(Func<Task<IResult>> action)
    {
        try
        { return await action().ConfigureAwait(false); }
        catch (Exception error) when (error is UnauthorizedAccessException or IntercompanyAgreementForbiddenException
            or Meridian.Contracts.Tenancy.TenantScopeRejectedException)
        { return EndpointHelpers.Forbidden(); }
        catch (Exception error) when (error is KeyNotFoundException or IntercompanyAgreementNotFoundException)
        { return Results.NotFound(); }
        catch (Exception error) when (error is ArgumentException or IntercompanyAgreementValidationException)
        { return Results.BadRequest(new { error = error.Message }); }
        catch (InvalidOperationException error) { return Results.Conflict(new { error = error.Message }); }
        catch (Npgsql.NpgsqlException) { return Unavailable(); }
    }

    private static IResult Unavailable() => Results.Problem("Intercompany amendment authority is unavailable.", statusCode: 503);
}
