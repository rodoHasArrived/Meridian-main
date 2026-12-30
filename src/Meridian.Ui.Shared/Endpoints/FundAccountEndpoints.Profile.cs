using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Tenancy;
using Meridian.Identity.Auth;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class FundAccountEndpoints
{
    private static void MapPhysicalAccountProfile(RouteGroupBuilder group)
    {
        group.MapGet(UiApiRoutes.FundAccountProfile["/api/fund-accounts".Length..], ReadPhysicalAccountProfileAsync)
            .WithName("GetPhysicalAccountProfile")
            .WithDescription("Read the selected financial account and its retained evidence without contacting an institution.")
            .RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope()
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
            .Produces<PhysicalAccountProfileDto>().Produces(400).Produces(401).Produces(403).Produces(404).Produces(503);
    }

    private static async Task<IResult> ReadPhysicalAccountProfileAsync(Guid accountId, HttpContext context, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        var profiles = context.Request.Query["fundProfileId"];
        if (context.Request.Query.Keys.Any(key => !string.Equals(key, "fundProfileId", StringComparison.OrdinalIgnoreCase)))
            return Results.Problem("This profile supports current observations only. Only fundProfileId is accepted.",
                statusCode: StatusCodes.Status400BadRequest);
        if (accountId == Guid.Empty || profiles.Count > 1 || profiles.Count == 1 && string.IsNullOrWhiteSpace(profiles[0]))
            return Results.Problem("Select one account and one fund profile.", statusCode: StatusCodes.Status400BadRequest);

        if (await RequireScopedAccountAccessAsync(accountId, context).ConfigureAwait(false) is { } denied)
            return denied;
        if (ResolveQueryService(context) is not { } query ||
            context.RequestServices.GetService<IFundProfileTenancyRegistry>() is not { } registry)
            return TreasuryUnavailable();

        try
        {
            var account = await query.GetAccountAsync(accountId, ct).ConfigureAwait(false);
            if (account is null || account.AccountId != accountId || account.FundId is not { } fund || fund == Guid.Empty)
                return Results.NotFound();

            // A named profile and its translated account fund can each have a registry entry.
            // Visibility of an unclaimed legacy row is insufficient. Never bind it on a read.
            var fundKey = fund.ToString("D");
            var profile = profiles.Count == 1 ? profiles[0]!.Trim() : fundKey;
            var named = !string.Equals(profile, fundKey, StringComparison.OrdinalIgnoreCase);
            var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
            bool Matches(FundProfileOwnership? owner, string key) =>
                owner is not null && string.Equals(owner.FundProfileId, key, StringComparison.OrdinalIgnoreCase)
                && owner.IsHeldBy(tenant.TenantId)
                && string.Equals(owner.CompanyId?.Trim(), tenant.CompanyId, StringComparison.OrdinalIgnoreCase);

            if (named && FundOperationsWorkspaceReadService.TranslateFundProfileId(profile) != fund ||
                !Matches(await registry.ResolveAsync(profile, ct).ConfigureAwait(false), profile) ||
                named && await registry.ResolveAsync(fundKey, ct).ConfigureAwait(false) is { } alias && !Matches(alias, fundKey))
                return EndpointHelpers.Forbidden();
            if (await RequireScopedFundAccessAsync(fund, context).ConfigureAwait(false) is { } fundDenied)
                return fundDenied;
            if (account.EntityId is { } entity && (entity == Guid.Empty ||
                await RequireScopedFundAccountAccessAsync(AccessScopeKindDto.LegalEntity, entity, context).ConfigureAwait(false) is not null))
                return EndpointHelpers.Forbidden();
            if (!PhysicalAccountProfileQuery.Supports(account.AccountType))
                return Results.NotFound();

            var canSeeTrades = HasBrokerageSyncAccess(context) &&
                (EndpointAuthorization.HasPermission(context, UserPermission.AdminMaintenance) ||
                await EndpointAuthorization.HasScopedPermissionAsync(context, UserPermission.ViewTrades,
                    AccessScopeKindDto.Account, accountId, ct).ConfigureAwait(false));
            var canSeeBankLink = account.AccountType == AccountTypeDto.Bank && PlaidEndpoints.HasPlaidReadAccess(context);
            var now = (context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
            var broker = canSeeTrades ? ResolveBrokerageSyncService(context) : null;
            var plaid = canSeeBankLink ? context.RequestServices.GetService<PlaidWorkstationService>() : null;
            var result = await PhysicalAccountProfileQuery.ReadAsync(profile, account, query, now, canSeeTrades,
                broker is null || account.AccountType == AccountTypeDto.Bank && !broker.HasSavedLink(accountId) ? null :
                    async (balance, notices, token) =>
                    {
                        var peers = await ReadBrokerLinkScopeAsync(query, account, context, token).ConfigureAwait(false);
                        return await broker.ReadProfileBrokerAsync(accountId, peers, balance, now, notices, token).ConfigureAwait(false);
                    },
                plaid is null ? null : (balance, token) => plaid.ReadProfileBankLinkAsync(account, balance, now, token), ct).ConfigureAwait(false);
            return Results.Json(result, FundStructureContractsJsonContext.Default.PhysicalAccountProfileDto);
        }
        catch (UnauthorizedAccessException)
        {
            return EndpointHelpers.Forbidden();
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or JsonException or IOException
            or TimeoutException or System.Data.Common.DbException or NotSupportedException)
        {
            return TreasuryUnavailable();
        }
    }

    private static async Task<AccountSummaryDto[]> ReadActiveTreasuryAccountsAsync(IAccountQueryService query,
        Guid fund, CancellationToken ct)
    {
        var grouped = await query.GetFundAccountsAsync(fund, ct).ConfigureAwait(false);
        var accounts = grouped.BankAccounts.Concat(grouped.CustodianAccounts).Concat(grouped.BrokerageAccounts)
            .Concat(grouped.OtherAccounts).ToArray();
        if (grouped.FundId != fund || accounts.Length > 500 || accounts.DistinctBy(a => a.AccountId).Count() != accounts.Length ||
            accounts.Any(a => a.AccountId == Guid.Empty || a.FundId != fund || !a.IsActive))
            throw new InvalidDataException("Invalid treasury account scope.");
        return accounts;
    }

    // Resolve access in batches before inspecting any other link pointer. A partial scope cannot
    // establish uniqueness. Keep the profile usable without publishing a peer's identity or status.
    private static async Task<IReadOnlySet<Guid>> ReadBrokerLinkScopeAsync(IAccountQueryService query, AccountSummaryDto selected,
        HttpContext context, CancellationToken ct)
    {
        var accounts = await ReadActiveTreasuryAccountsAsync(query, selected.FundId!.Value, ct).ConfigureAwait(false);
        var current = accounts.SingleOrDefault(a => a.AccountId == selected.AccountId);
        if (selected.IsActive != (current is not null) ||
            current is not null && (current.EntityId != selected.EntityId || current.AccountType != selected.AccountType))
            throw new InvalidDataException("The selected account changed during profile review.");
        var ids = accounts.Select(a => a.AccountId).ToHashSet();
        if (EndpointAuthorization.HasPermission(context, UserPermission.AdminMaintenance))
            return ids;
        var entities = accounts.Where(a => a.EntityId.HasValue).Select(a => a.EntityId!.Value).ToHashSet();
        if (entities.Contains(Guid.Empty) || !await HasTreasuryAccountAccessAsync(context, ids, ct).ConfigureAwait(false)
            || !ids.IsSubsetOf(await EndpointAuthorization.AuthorizeScopedManyAsync(context, UserPermission.ViewTrades,
                AccessScopeKindDto.Account, ids, ct).ConfigureAwait(false))
            || !entities.IsSubsetOf(await EndpointAuthorization.AuthorizeScopedManyAsync(context, UserPermission.ManageDirectLending,
                AccessScopeKindDto.LegalEntity, entities, ct).ConfigureAwait(false)))
            throw new UnauthorizedAccessException();
        return ids;
    }
}
