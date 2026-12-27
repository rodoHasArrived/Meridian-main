using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Banking;
using Meridian.Contracts.PrivateCapital;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Banking;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class FundAccountEndpoints
{
    /// <summary>
    /// Money owed to lenders outside the broker, scoped like the treasury evidence read: one fund
    /// the caller's tenant and company own and the caller may access. Nothing here posts to the ledger.
    /// </summary>
    private static void MapExternalLiabilities(WebApplication app, JsonSerializerOptions jsonOptions)
    {
        MapTreasuryOverview(app, jsonOptions);
        app.MapPost(UiApiRoutes.FundAccountLenderStatementPreview, async (
            LenderStatementPreviewRequest request, HttpContext context, CancellationToken ct) =>
        {
            var (fund, refusal) = await ResolveLiabilityFundAsync(context, ct).ConfigureAwait(false);
            if (refusal is not null)
                return refusal;
            if (!EndpointAuthorization.TryResolveActor(context, out var actor) || string.IsNullOrWhiteSpace(actor))
                return EndpointHelpers.Forbidden();
            try
            {
                return Results.Json(await fund!.Service.PreviewStatementAsync(fund.Scope, fund.ProfileId,
                    request.Csv, actor, ct).ConfigureAwait(false), jsonOptions);
            }
            catch (BankingException ex)
            {
                return Results.Problem(ex.Message, statusCode: ex is BankingConflictException ? 409 : 422);
            }
        })
        .WithTags("FundAccounts").WithName("PreviewLenderStatement")
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope()
        .Produces<LenderStatementPreviewDto>().Produces(400).Produces(403).Produces(409).Produces(422);

        app.MapPost(UiApiRoutes.FundAccountExternalLiabilities, async (
            RecordExternalLiabilityRequest request, HttpContext context, CancellationToken ct) =>
        {
            var (fund, refusal) = await ResolveLiabilityFundAsync(context, ct).ConfigureAwait(false);
            if (refusal is not null)
                return refusal;
            if (!EndpointAuthorization.TryResolveActor(context, out var actor) || string.IsNullOrWhiteSpace(actor))
                return EndpointHelpers.Forbidden();

            try
            {
                var recorded = await fund!.Service.RecordAsync(fund.Scope, fund.ProfileId, request, actor, ct).ConfigureAwait(false);
                return Results.Json(recorded, jsonOptions, statusCode: StatusCodes.Status201Created);
            }
            catch (BankingConflictException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
            }
            catch (BankingException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity);
            }
        })
        .WithTags("FundAccounts").WithName("RecordExternalLiability")
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .RequireWorkstationTenantCompanyScope()
        .Produces<ExternalLiabilityObservationDto>(StatusCodes.Status201Created)
        .Produces(400).Produces(403).Produces(409).Produces(422);

        app.MapGet(UiApiRoutes.FundAccountExternalLiabilities, async (HttpContext context, CancellationToken ct) =>
        {
            var (fund, refusal) = await ResolveLiabilityFundAsync(context, ct).ConfigureAwait(false);
            return refusal ?? Results.Json(
                await fund!.Service.ListAsync(fund.Scope, fund.ProfileId, ct).ConfigureAwait(false), jsonOptions);
        })
        .WithTags("FundAccounts").WithName("ListExternalLiabilities")
        .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .RequireWorkstationTenantCompanyScope()
        .Produces<ExternalLiabilityListDto>()
        .Produces(400).Produces(403);

        app.MapGet(UiApiRoutes.FundAccountExternalLiabilityTotals, async (HttpContext context, CancellationToken ct) =>
        {
            var (fund, refusal) = await ResolveLiabilityFundAsync(context, ct).ConfigureAwait(false);
            if (refusal is not null)
                return refusal;

            var list = await fund!.Service.ListAsync(fund.Scope, fund.ProfileId, ct).ConfigureAwait(false);
            var totals = ExternalLiabilityService.TotalByCurrency(list.Facilities);
            var notes = new List<string>
            {
                "Outside borrowing and broker margin are separate figures. They are not added together and nothing is converted."
            };
            if (totals.Any(t => t.TotalUnavailable))
                notes.Add("Some outside borrowing totals exceed exact decimal precision. Review the individual facilities.");
            if (totals.Sum(static total => total.FacilitiesWithUnknownPrincipal) is > 0 and var unknown)
                notes.Add($"{unknown} of {list.Facilities.Count} facilities have no known principal. Their currency totals are the least that is owed.");

            var margin = await ReadFundBrokerMarginAsync(context, fund.FundId, ct).ConfigureAwait(false);
            if (margin is null)
                notes.Add("Broker margin could not be shown: broker account reports are not available to this request.");
            return Results.Json(new ExternalLiabilityTotalsDto(
                fund.ProfileId, list.GeneratedAt, totals, margin?.Currencies, margin?.NotReported, notes), jsonOptions);
        })
        .WithTags("FundAccounts").WithName("GetExternalLiabilityTotals")
        .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
        .RequireWorkstationTenantCompanyScope()
        .Produces<ExternalLiabilityTotalsDto>()
        .Produces(400).Produces(403);
    }

    private sealed record LiabilityFund(
        ExternalLiabilityService Service, PrivateCapitalScope Scope, string ProfileId, Guid FundId);

    private static async Task<(LiabilityFund? Fund, IResult? Refusal)> ResolveLiabilityFundAsync(HttpContext context, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        var ids = context.Request.Query["fundProfileId"];
        if (ids.Count != 1 || string.IsNullOrWhiteSpace(ids[0]))
            return (null, Results.Problem("Select one fund profile.", statusCode: StatusCodes.Status400BadRequest));

        var registry = context.RequestServices.GetService<IFundProfileTenancyRegistry>();
        var service = context.RequestServices.GetService<ExternalLiabilityService>();
        if (registry is null || service is null)
            return (null, Results.Problem("External liability records are not available on this host.", statusCode: StatusCodes.Status501NotImplemented));

        var profile = ids[0]!.Trim();
        var fundId = FundOperationsWorkspaceReadService.TranslateFundProfileId(profile);
        var tenant = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        bool Matches(FundProfileOwnership binding) =>
            binding.IsHeldBy(tenant.TenantId) &&
            string.Equals(binding.CompanyId?.Trim(), tenant.CompanyId, StringComparison.OrdinalIgnoreCase);

        var owner = await registry.ResolveAsync(profile, ct).ConfigureAwait(false);
        var accountOwner = await registry.ResolveAsync(fundId.ToString("D"), ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(tenant.TenantId) || string.IsNullOrWhiteSpace(tenant.CompanyId)
            || owner is null || !Matches(owner) || (accountOwner is not null && !Matches(accountOwner)))
            return (null, EndpointHelpers.Forbidden());

        return await RequireScopedFundAccessAsync(fundId, context).ConfigureAwait(false) is { } refusal
            ? (null, refusal)
            : (new LiabilityFund(service, new PrivateCapitalScope(tenant.TenantId, tenant.CompanyId), profile, fundId), null);
    }

    /// <summary>
    /// The fund's broker-reported borrowing, or null when this request may not or cannot read it. An
    /// account whose report is missing or withheld is counted as not reported, never as owing nothing.
    /// </summary>
    private static async Task<(IReadOnlyList<BrokerFinancingCurrencyDto> Currencies, int NotReported)?> ReadFundBrokerMarginAsync(
        HttpContext context, Guid fundId, CancellationToken ct)
    {
        var sync = ResolveBrokerageSyncService(context);
        var query = ResolveQueryService(context);
        if (sync is null || query is null || !HasBrokerageSyncAccess(context))
            return null;

        var grouped = await query.GetFundAccountsAsync(fundId, ct).ConfigureAwait(false);
        var fundAccounts = grouped.BrokerageAccounts.Concat(grouped.OtherAccounts)
            .Where(static account => account.IsActive && TreasuryMarginBasis.CanCarryMargin(account.AccountType))
            .Select(static account => account.AccountId)
            .ToHashSet();
        var states = await sync.GetReportedAccountStatesAsync(async (candidates, token) =>
        {
            var accessible = await ResolveAccessibleBrokerageFundAccountsAsync(candidates, context, token).ConfigureAwait(false);
            return accessible.Where(fundAccounts.Contains).ToHashSet();
        }, ct).ConfigureAwait(false);
        var clock = context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
        var capacity = BrokerFinancingCapacity.Build(states, clock.GetUtcNow(), sync.StaleAfter);
        var reported = capacity.Accounts
            .Where(static account => account.ReportedAt is not null && !string.IsNullOrWhiteSpace(account.Currency))
            .Select(static account => account.FundAccountId)
            .ToHashSet();
        return (capacity.Currencies, fundAccounts.Count(account => !reported.Contains(account)));
    }
}
