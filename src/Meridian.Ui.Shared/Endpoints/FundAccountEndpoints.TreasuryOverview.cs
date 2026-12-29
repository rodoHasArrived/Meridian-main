using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Banking;
using Meridian.Contracts.FundStructure;
using Meridian.FinancialOperations.Banking;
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
    private sealed record TreasuryRequest(LiabilityFund Fund, string Actor, IAccountQueryService Query,
        IReadOnlyList<AccountSummaryDto> Accounts, IReadOnlySet<Guid> TradeAccess, BrokeragePortfolioSyncService? Sync)
    {
        public async Task<TreasuryOverviewDto> OverviewAsync(CancellationToken ct) =>
            await TreasuryOverview.ReadAsync(
                await Fund.Service.ListAsync(Fund.Scope, Fund.ProfileId, ct).ConfigureAwait(false),
                await Fund.Service.ReadRegisterAsync(Fund.Scope, Fund.ProfileId, ct).ConfigureAwait(false),
                Query, Fund.FundId, Accounts, TradeAccess, Sync, ct).ConfigureAwait(false);

        public bool Contains(Guid account) => Accounts.Any(row => row.AccountId == account);
    }

    private static async Task<IResult> WithTreasuryAsync(HttpContext context, Func<TreasuryRequest, CancellationToken, Task<IResult>> action)
    {
        var ct = context.RequestAborted;
        try
        {
            var (fund, refusal) = await ResolveLiabilityFundAsync(context, ct).ConfigureAwait(false);
            if (refusal is not null)
                return refusal;
            if (!EndpointAuthorization.TryResolveActor(context, out var actor) || string.IsNullOrWhiteSpace(actor))
                return EndpointHelpers.Forbidden();
            if (fund is null || ResolveQueryService(context) is not { } query)
                return TreasuryUnavailable();
            var grouped = await query.GetFundAccountsAsync(fund.FundId, ct).ConfigureAwait(false);
            var accounts = grouped.BankAccounts.Concat(grouped.CustodianAccounts).Concat(grouped.BrokerageAccounts)
                .Concat(grouped.OtherAccounts).ToArray();
            var ids = accounts.Select(a => a.AccountId).ToHashSet();
            if (grouped.FundId != fund.FundId || accounts.Length > 500 || ids.Count != accounts.Length ||
                ids.Contains(Guid.Empty) || accounts.Any(a => a.FundId != fund.FundId || !a.IsActive))
                return TreasuryUnavailable();
            if (!await HasTreasuryAccountAccessAsync(context, ids, ct).ConfigureAwait(false))
                return EndpointHelpers.Forbidden();
            var tradeAccess = await ResolveAccessibleBrokerageFundAccountsAsync(ids, context, ct).ConfigureAwait(false);
            return await action(new(fund, actor, query, accounts, tradeAccess, ResolveBrokerageSyncService(context)), ct)
                .ConfigureAwait(false);
        }
        catch (BankingException ex)
        {
            return Results.Problem(ex.Message, statusCode: ex is BankingConflictException ? 409 : 422);
        }
        catch (UnauthorizedAccessException)
        {
            return EndpointHelpers.Forbidden();
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or JsonException or IOException
            or TimeoutException or OverflowException or System.Data.Common.DbException)
        {
            return TreasuryUnavailable();
        }
    }

    private static RouteHandlerBuilder TreasuryRoute(RouteHandlerBuilder builder, string name) =>
        builder.WithTags("FundAccounts").WithName(name)
            .RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope()
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending)
            .Produces(400).Produces(403).Produces(409).Produces(422).Produces(503);

    private static void MapTreasuryOverview(WebApplication app, JsonSerializerOptions jsonOptions)
    {
        TreasuryRoute(app.MapGet(UiApiRoutes.FundAccountTreasuryOverview, Task<IResult> (HttpContext context) =>
            WithTreasuryAsync(context, async (scope, ct) =>
                Results.Json(await scope.OverviewAsync(ct).ConfigureAwait(false), jsonOptions))),
            "GetTreasuryOverview").Produces<TreasuryOverviewDto>();

        TreasuryRoute(app.MapGet(UiApiRoutes.FundAccountTreasuryLedger, (Guid observationId, Guid bookId,
            string account, string? financialAccountId, HttpContext context) =>
            WithTreasuryAsync(context, async (scope, ct) =>
            {
                var list = await scope.Fund.Service.ListAsync(scope.Fund.Scope, scope.Fund.ProfileId, ct).ConfigureAwait(false);
                var item = list.Facilities.SingleOrDefault(f => f.Current.ObservationId == observationId)?.Current;
                if (item is null)
                    return Results.Conflict(new { error = "Select the current facility observation." });
                return await LedgerEndpoints.CompareLiabilityAsync(context, item, bookId, account, financialAccountId,
                    jsonOptions, ct).ConfigureAwait(false);
            })), "CompareTreasuryLiabilityWithLedger").Produces<TreasuryLedgerComparison>();

        TreasuryRoute(app.MapGet(UiApiRoutes.FundAccountCashTrace, (Guid accountId, Guid snapshotId, HttpContext context) =>
            WithTreasuryAsync(context, async (scope, ct) =>
            {
                if (!scope.Contains(accountId))
                    return EndpointHelpers.Forbidden();
                var balances = await scope.Query.GetBalanceTimelineAsync(accountId, ct: ct).ConfigureAwait(false);
                if (balances.Any(b => b.AccountId != accountId || b.FundId != scope.Fund.FundId || b.SnapshotId == Guid.Empty)
                    || balances.Select(b => b.SnapshotId).Distinct().Count() != balances.Count)
                    return TreasuryUnavailable();
                if (balances.SingleOrDefault(b => b.SnapshotId == snapshotId) is not { } selected)
                    return Results.Conflict(new { error = "This cash observation is unavailable. Refresh the account." });
                return Results.Json(new TreasuryCashTrace(accountId, snapshotId, balances
                    .OrderByDescending(b => b.AsOfDate).ThenByDescending(b => b.RecordedAt).ThenBy(b => b.SnapshotId)
                    .Select(b => TreasuryOverview.CompareCash(selected, b)).ToArray()), jsonOptions);
            })), "GetTreasuryCashTrace").Produces<TreasuryCashTrace>();

        TreasuryRoute(app.MapPost(UiApiRoutes.FundAccountTreasuryInstitution, (ConfirmInstitutionRequest request, HttpContext context) =>
            WithTreasuryAsync(context, async (scope, ct) =>
            {
                var review = await scope.OverviewAsync(ct).ConfigureAwait(false);
                var version = request.AccountId is { } id
                    ? review.Accounts.SingleOrDefault(a => a.AccountId == id)?.SubjectVersion
                    : review.Facilities.SingleOrDefault(f => f.FacilityId == request.FacilityId)?.SubjectVersion;
                if (version is null || version != request.SubjectVersion)
                    return Results.Conflict(new { error = "Review the current account or lender before confirming the institution." });
                return Results.Json(await scope.Fund.Service.ConfirmInstitutionAsync(scope.Fund.Scope,
                    scope.Fund.ProfileId, request, scope.Actor, ct).ConfigureAwait(false), jsonOptions, statusCode: 201);
            })), "ConfirmTreasuryInstitution").RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<TreasuryEntry<ConfirmInstitutionRequest>>(201);

        TreasuryRoute(app.MapPost(UiApiRoutes.FundAccountTreasuryPledge, (RecordHoldingPledgeRequest request, HttpContext context) =>
            WithTreasuryAsync(context, async (scope, ct) =>
            {
                if (!scope.Contains(request.AccountId) || !scope.TradeAccess.Contains(request.AccountId))
                    return EndpointHelpers.Forbidden();
                // A release must remain possible after the holding disappears.
                if (request.Quantity != 0m)
                {
                    var review = await scope.OverviewAsync(ct).ConfigureAwait(false);
                    var account = review.Accounts.Single(a => a.AccountId == request.AccountId);
                    if (!account.Holdings.Any(h => h.LinkId == request.LinkId &&
                        h.HoldingId == request.HoldingId && h.Symbol == request.Symbol))
                        return Results.Conflict(new { error = "Refresh the current broker holding before recording a pledge." });
                }
                var saved = await scope.Fund.Service.RecordPledgeAsync(scope.Fund.Scope, scope.Fund.ProfileId, request,
                    scope.Actor, ct).ConfigureAwait(false);
                if (request.Quantity == 0m)
                    return Results.Json(new { saved, warning = (string?)null }, jsonOptions, statusCode: 201);
                var updated = await scope.OverviewAsync(ct).ConfigureAwait(false);
                var position = updated.Accounts.Single(a => a.AccountId == request.AccountId).Holdings
                    .SingleOrDefault(h => h.LinkId == request.LinkId && h.HoldingId == request.HoldingId);
                return Results.Json(new
                {
                    saved,
                    warning = position?.Warning ??
                    (position is null && request.Quantity > 0m ? "The holding changed. Check the recorded pledge." : null)
                },
                    jsonOptions, statusCode: 201);
            })), "RecordTreasuryPledge").RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy).Produces(201);

        TreasuryRoute(app.MapPost(UiApiRoutes.FundAccountTreasuryFunding, (RecordFundingDateRequest request, HttpContext context) =>
            WithTreasuryAsync(context, async (scope, ct) =>
            {
                if (!scope.Contains(request.AccountId))
                    return EndpointHelpers.Forbidden();
                // Closing preserves the original version. Never assign a future cash flow to a new link by accident.
                if (!request.Closed)
                {
                    var review = await scope.OverviewAsync(ct).ConfigureAwait(false);
                    if (!review.Accounts.Any(a => a.AccountId == request.AccountId && a.SubjectVersion == request.AccountVersion))
                        return Results.Conflict(new { error = "The account changed. Review the funding date again." });
                }
                return Results.Json(await scope.Fund.Service.RecordFundingDateAsync(scope.Fund.Scope,
                    scope.Fund.ProfileId, request, scope.Actor, ct).ConfigureAwait(false), jsonOptions, statusCode: 201);
            })), "RecordTreasuryFundingDate").RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces<TreasuryEntry<RecordFundingDateRequest>>(201);
    }
}
