using System.Text.Json;
using Meridian.Application.ProviderRouting;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.DataIntegration.Credentials;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class FundAccountEndpoints
{
    private static void MapBrokerageRefresh(WebApplication app, JsonSerializerOptions jsonOptions)
    {
        app.MapGet(UiApiRoutes.FundAccountBrokerageReview, async (HttpContext context, string? intent) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            intent ??= "equity";
            if (!BrokerOrderTerms.Recognized(intent))
                return Results.BadRequest(new { error = "Choose a supported order type." });
            if (RefreshIdentity(context) is not { } caller || !HasBrokerageSyncAccess(context))
                return EndpointHelpers.Forbidden();
            var ct = context.RequestAborted;
            var services = context.RequestServices;
            if (ResolveBrokerageSyncService(context) is not { } sync || ResolveQueryService(context) is not { } accounts ||
                services.GetService<BrokerageRefreshSchedule>() is not { } schedules)
                return BrokerageSyncUnavailable();

            var reports = EndpointAuthorization.HasPermission(context, UserPermission.ManageCredentials) &&
                services.GetService<ProviderConnectionCapabilityService>() is { } capabilities
                    ? await capabilities.GetReportsForTenantAsync(caller.Tenant, ct).ConfigureAwait(false)
                    : Array.Empty<ProviderConnectionCapabilityReportDto>();
            var candidates = await accounts.ListAccountsAsync(null, true, null, ct).ConfigureAwait(false);
            var allowed = await ResolveAccessibleBrokerageFundAccountsAsync(
                candidates.Select(a => a.AccountId).Distinct().ToArray(), context, ct).ConfigureAwait(false);
            var rows = new List<BrokerageRefreshAccount>();
            foreach (var id in allowed)
            {
                if (await schedules.AccountAsync(id, caller, ct).ConfigureAwait(false) is not { } account ||
                    await ((IBrokerageRefreshSource)sync).CurrentAsync(id, ct).ConfigureAwait(false) is not { LinkId: { } linkId } link ||
                    link.FundAccountId != id || linkId == Guid.Empty || !BrokeragePortfolioSyncService.MatchesLinkOwner(link, caller.Tenant, caller.Company))
                    continue;
                var change = EndpointAuthorization.HasAnyPermission(context, UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
                    && await CanAccessFundAccountBrokerageSyncAsync(id, context, requireWriteAccess: true).ConfigureAwait(false);
                var schedule = await schedules.DescribeAsync(caller, link, ct).ConfigureAwait(false);
                var report = reports.Where(r => r.Source is null && r.ConnectionId == link.ConnectionId).ToArray();
                var state = await sync.GetReportedAccountStateAsync(id, ct).ConfigureAwait(false);
                var evidence = BrokerOrderTerms.Describe(intent, link, state, report is [var match] ? match : null,
                    sync.Now, sync.StaleAfter);
                var comparison = ProviderCredentialCatalog.Find(link.ProviderId) is { SnapshotOnly: true };
                var dependencies = new List<string> { comparison ? "Read-only portfolio comparison" : "Portfolio and activity refresh" };
                if (!comparison && state is not null)
                    dependencies.Add("Account permissions and balance history");
                if (schedule.UtcTime is not null)
                    dependencies.Add($"Daily refresh at {schedule.UtcTime} UTC");
                if (report is [var configured])
                    dependencies.AddRange(configured.Capabilities.Where(c => c.EnabledBindingCount > 0)
                        .Select(c => $"{c.Capability} · {c.EnabledBindingCount} connection bindings"));
                var identifier = link.ExternalAccountId;
                rows.Add(new(id, account.DisplayName, linkId, link.ProviderId, link.ConnectionId, link.Environment,
                    identifier.Length > 4 ? "…" + identifier[^4..] : "Masked",
                    change && await schedules.AuthorizedUserAsync(caller, id, ct).ConfigureAwait(false) is not null, change,
                    schedule, dependencies, evidence));
            }
            return Results.Json(rows.OrderBy(r => r.ProviderId).ThenBy(r => r.Name).ThenBy(r => r.AccountId), jsonOptions);
        })
        .WithName("ReviewBrokerageAccountLinks").RequirePermission(UserPermission.ViewTrades)
        .RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope()
        .Produces<BrokerageRefreshAccount[]>(200).Produces(400).Produces(403).Produces(501);

        app.MapPut(UiApiRoutes.FundAccountBrokerageRefresh, async (Guid accountId, BrokerageRefreshChange change, HttpContext context) =>
        {
            if (RefreshIdentity(context) is not { } caller ||
                !await CanAccessFundAccountBrokerageSyncAsync(accountId, context, requireWriteAccess: true).ConfigureAwait(false))
                return EndpointHelpers.Forbidden();
            if (context.RequestServices.GetService<BrokerageRefreshSchedule>() is not { } service)
                return BrokerageSyncUnavailable();
            try
            {
                var result = await service.ChangeAsync(caller, accountId, change, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(result, jsonOptions);
            }
            catch (UnauthorizedAccessException)
            {
                return EndpointHelpers.Forbidden();
            }
            catch (ArgumentException)
            {
                return Results.BadRequest(new { error = "Use a daily UTC time in HH:mm format." });
            }
            catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException or InvalidDataException or TimeoutException)
            {
                return Results.Conflict(new { error = "Review the account link and latest schedule before saving." });
            }
        })
        .WithName("SetBrokerageAccountRefreshSchedule")
        .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<BrokerageRefreshStatus>(200).Produces(400).Produces(403).Produces(409).Produces(501);
    }

    private static RefreshOwner? RefreshIdentity(HttpContext context)
    {
        var scope = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        return scope.HasTenantScope && !string.IsNullOrWhiteSpace(scope.CompanyId) && !string.IsNullOrWhiteSpace(scope.Actor)
            ? new(scope.TenantId!, scope.CompanyId, scope.Actor) : null;
    }
}
