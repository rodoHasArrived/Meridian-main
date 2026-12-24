using System.Text.Json;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class FundAccountEndpoints
{
    private static void MapTreasuryEvidence(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapGet("/treasury-evidence", async (HttpContext context, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var ids = context.Request.Query["fundProfileId"];
            if (ids.Count != 1 || string.IsNullOrWhiteSpace(ids[0]))
            {
                return Results.Problem("Select one fund profile.", statusCode: StatusCodes.Status400BadRequest);
            }

            var profile = ids[0]!.Trim();
            var fund = FundOperationsWorkspaceReadService.TranslateFundProfileId(profile);
            var registry = context.RequestServices.GetService<IFundProfileTenancyRegistry>();
            var query = ResolveQueryService(context);
            if (registry is null || query is null)
            {
                return TreasuryUnavailable();
            }

            try
            {
                var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
                var owner = await registry.ResolveAsync(profile, ct).ConfigureAwait(false);
                var accountOwner = await registry.ResolveAsync(fund.ToString("D"), ct).ConfigureAwait(false);
                bool Matches(FundProfileOwnership binding) =>
                    binding.IsHeldBy(tenant.TenantId) &&
                    string.Equals(binding.CompanyId?.Trim(), tenant.CompanyId, StringComparison.OrdinalIgnoreCase);

                if (owner is null || !Matches(owner) || (accountOwner is not null && !Matches(accountOwner)))
                {
                    return EndpointHelpers.Forbidden();
                }

                var guard = await RequireScopedFundAccessAsync(fund, context).ConfigureAwait(false);
                if (guard is not null)
                {
                    return guard;
                }

                var grouped = await query.GetFundAccountsAsync(fund, ct).ConfigureAwait(false);
                var accounts = grouped.BankAccounts.Concat(grouped.CustodianAccounts)
                    .Concat(grouped.BrokerageAccounts).Concat(grouped.OtherAccounts).ToArray();
                var accountIds = accounts.Select(account => account.AccountId).ToHashSet();
                if (grouped.FundId != fund || accounts.Any(account => account.FundId != fund || !account.IsActive)
                    || accountIds.Count != accounts.Length || accountIds.Contains(Guid.Empty))
                {
                    return TreasuryUnavailable();
                }

                if (!await HasTreasuryAccountAccessAsync(context, accountIds, ct).ConfigureAwait(false))
                {
                    return EndpointHelpers.Forbidden();
                }

                // Never silently sample a fund or expose a partial authorized population.
                if (accounts.Length > 500)
                {
                    return Results.Problem("Treasury investigation supports up to 500 active accounts per fund.",
                        statusCode: StatusCodes.Status422UnprocessableEntity);
                }

                var result = await FundOperationsWorkspaceReadService.ReadTreasuryEvidenceAsync(query, profile, accounts,
                    context.RequestServices.GetService<BrokeragePortfolioSyncService>(), ct).ConfigureAwait(false);
                return Results.Json(result, jsonOptions);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(FundAccountEndpoints))
                    .LogWarning("Treasury evidence read failed ({FailureType}).", ex.GetType().Name);
                return TreasuryUnavailable();
            }
        })
        .WithName("GetFundAccountTreasuryEvidence")
        .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .RequireWorkstationTenantCompanyScope()
        .Produces<TreasuryEvidenceDto>()
        .Produces(400).Produces(401).Produces(403).Produces(422).Produces(503);
    }

    // Only the authenticated principal and the complete server-resolved account set determine access.
    private static async Task<bool> HasTreasuryAccountAccessAsync(
        HttpContext context, HashSet<Guid> accountIds, CancellationToken ct)
    {
        if (EndpointAuthorization.HasPermission(context, UserPermission.AdminMaintenance))
        {
            return true;
        }

        var allowed = await EndpointAuthorization.AuthorizeScopedManyAsync(context,
            UserPermission.ManageDirectLending, AccessScopeKindDto.Account, accountIds, ct).ConfigureAwait(false);
        return accountIds.IsSubsetOf(allowed);
    }

    private static IResult TreasuryUnavailable() =>
        Results.Problem("Current account evidence is unavailable.", statusCode: StatusCodes.Status503ServiceUnavailable);
}
