using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.FinancialOperations.Reconciliation.Financing;
using Meridian.Identity.Auth;
using Meridian.Infrastructure.Adapters.NewYorkFed;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class FundAccountEndpoints
{
    private static void MapMarginRateComparison(WebApplication app, JsonSerializerOptions jsonOptions)
    {
        static RouteHandlerBuilder Read(RouteHandlerBuilder route) => route.WithTags("FundAccounts")
            .RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope()
            .RequirePermission(UserPermission.ViewTrades)
            .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .Produces(400).Produces(403).Produces(409).Produces(422).Produces(503);

        Read(app.MapGet(UiApiRoutes.PortfolioMarginInterestEvents,
            (Guid fundAccountId, Guid linkId, DateOnly chargedOn, HttpContext context) =>
                ReviewMarginChargeAsync(context, jsonOptions, fundAccountId, linkId, chargedOn, null)))
            .WithName("GetMarginInterestCharges").Produces<MarginChargeSelectionDto>();

        Read(app.MapPost(UiApiRoutes.PortfolioMarginRateComparison,
            (MarginRateComparisonRequest request, HttpContext context) =>
                ReviewMarginChargeAsync(context, jsonOptions, request.FundAccountId, request.LinkId, request.ChargedOn, request)))
            .WithName("CompareMarginInterestToSofr").Produces<MarginRateComparisonDto>();
    }

    private static async Task<IResult> ReviewMarginChargeAsync(HttpContext context, JsonSerializerOptions json,
        Guid fundAccountId, Guid linkId, DateOnly chargedOn, MarginRateComparisonRequest? request)
    {
        context.Response.Headers.CacheControl = "no-store";
        var services = context.RequestServices;
        var ct = context.RequestAborted;
        var now = (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        if (!HasBrokerageSyncAccess(context) ||
            (!EndpointAuthorization.HasPermission(context, UserPermission.ViewSecurityMaster) &&
             !EndpointAuthorization.HasPermission(context, UserPermission.ModifySecurityMaster)))
            return EndpointHelpers.Forbidden();
        if (fundAccountId == Guid.Empty || linkId == Guid.Empty || chargedOn == default || chargedOn > today ||
            request is not null && (request.FirstDay == default || request.FirstDay > request.LastDay ||
                request.LastDay > chargedOn || request.LastDay >= today ||
                request.LastDay.DayNumber - request.FirstDay.DayNumber >= MarginLoanHistoryMaximumDays ||
                !request.ConfirmPeriodAndAct360 || !request.ConfirmLiveStatementAccount || string.IsNullOrWhiteSpace(request.ChargeVersion)))
            return Results.Problem("Choose a charge and confirm its completed ACT/360 dates, up to 366 days.", statusCode: 400);

        static IResult Unavailable() => Results.Problem("The loan, statement or index evidence could not be verified. Try again later.", statusCode: 503);
        static IResult Changed() => Results.Problem("The link or charge changed. Reload the history and select a charge again.", statusCode: 409);

        if (ResolveBrokerageSyncService(context) is not { } sync || services.GetService<FinancingCostReadService>() is not { } costs ||
            services.GetService<IStatementRunWorkflowService>() is not { } workflow)
            return Unavailable();
        try
        {
            async Task<MarginLoanAccountHistoryDto?> AccountAsync()
            {
                var history = await sync.GetMarginLoanHistoryAsync(
                    (ids, token) => ResolveAccessibleBrokerageFundAccountsAsync(ids, context, token, fundAccountId),
                    request?.FirstDay ?? chargedOn, request?.LastDay ?? chargedOn, now, ct).ConfigureAwait(false);
                return history.Accounts.SingleOrDefault(a => a.FundAccountId == fundAccountId);
            }

            async Task<bool> CanReadAccountAsync() =>
                (await ResolveAccessibleBrokerageFundAccountsAsync([fundAccountId], context, ct, fundAccountId)
                    .ConfigureAwait(false)).Contains(fundAccountId);

            // A relink invalidates the prior report. Check the account grant separately before
            // distinguishing a missing current report from an inaccessible account.
            async Task<IResult> ChangedOrForbiddenAsync() =>
                await CanReadAccountAsync().ConfigureAwait(false) ? Changed() : EndpointHelpers.Forbidden();

            if (await AccountAsync().ConfigureAwait(false) is not { } account)
                return await ChangedOrForbiddenAsync().ConfigureAwait(false);
            if (account.LinkId != linkId || !string.Equals(account.Environment, "live", StringComparison.OrdinalIgnoreCase))
                return Changed();
            async Task<BrokerageAccountLinkRecordDto?> LinkAsync()
            {
                var history = await sync.GetLinkHistoryAsync(fundAccountId, ct).ConfigureAwait(false);
                var link = history?.Links.SingleOrDefault(p => p.IsCurrent && p.EffectiveTo is null)?.Record;
                return link is not null && link.FundAccountId == fundAccountId && link.LinkId == linkId &&
                    link.ExternalAccountId == account.ExternalAccountId && link.ProviderId == account.ProviderId &&
                    link.EffectiveFrom != default && string.Equals(link.Environment, "live", StringComparison.OrdinalIgnoreCase)
                    ? link : null;
            }

            if (await LinkAsync().ConfigureAwait(false) is not { } link)
                return Changed();

            async Task<MarginChargeSelectionDto?> SelectAsync()
            {
                var owned = await ReconciliationWorkstationEndpoints.ResolveTenantMarginAccountIdsAsync(context).ConfigureAwait(false);
                if (owned is null)
                    return null;
                var events = await costs.GetLinkedMarginChargesAsync(workflow, link, chargedOn,
                    owner => MarginInterestEvidence.Visible(account, owned, owner), ct).ConfigureAwait(false);
                return MarginInterestEvidence.Select(account, events, chargedOn);
            }

            var selection = await SelectAsync().ConfigureAwait(false);
            if (selection is null)
                return Results.Problem("Charge evidence is incomplete or ambiguous. Review the underlying statement.", statusCode: 422);
            if (!await CanReadAccountAsync().ConfigureAwait(false))
                return EndpointHelpers.Forbidden();
            if (await LinkAsync().ConfigureAwait(false) != link)
                return Changed();
            if (request is null)
                return Results.Json(selection, json);
            if (selection.Charges.SingleOrDefault(e => e.Version == request.ChargeVersion) is not { } charge)
                return Changed();
            if (MarginRateComparison.Refusal(request, account, charge, today) is { } refusal)
                return Results.Problem(refusal, statusCode: 422);
            if (services.GetService<NewYorkFedReferenceRateProvider>() is not { } provider)
                return Unavailable();

            // Only the two public index dates leave the host. No provider or account identity is sent.
            var levels = await provider.GetSofrIndexLevelsAsync(request.FirstDay, request.LastDay.AddDays(1), ct).ConfigureAwait(false);
            // The fund may have changed hands while the index request was in flight.
            if (!await CanReadAccountAsync().ConfigureAwait(false))
                return EndpointHelpers.Forbidden();
            if (await SelectAsync().ConfigureAwait(false) is not { } refreshed ||
                !refreshed.Charges.Contains(charge))
                return await ChangedOrForbiddenAsync().ConfigureAwait(false);
            if (await AccountAsync().ConfigureAwait(false) is not { } current)
                return await ChangedOrForbiddenAsync().ConfigureAwait(false);
            if (await LinkAsync().ConfigureAwait(false) != link || current.LinkId != linkId || current.ExternalAccountId != account.ExternalAccountId ||
                current.ProviderId != account.ProviderId || current.Environment != account.Environment ||
                current.Days.Count != account.Days.Count ||
                current.Days.Zip(account.Days).Any(pair => pair.First != (pair.Second with { Notes = pair.First.Notes })))
                return Changed();

            var comparison = MarginRateComparison.Compare(request, current, charge, today, levels);
            return comparison is null
                ? Results.Problem("Both exact SOFR Index dates and complete daily loan evidence are required. No missing date was filled.", statusCode: 422)
                : Results.Json(comparison, json);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Unavailable();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or HttpRequestException or JsonException
            or InvalidOperationException or TimeoutException or OverflowException or System.Data.Common.DbException
            or Meridian.Core.Exceptions.DataProviderException)
        {
            return Unavailable();
        }
    }
}
