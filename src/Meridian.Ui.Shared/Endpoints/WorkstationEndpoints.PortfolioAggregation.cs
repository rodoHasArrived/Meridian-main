using System.Globalization;
using System.Text.Json;
using Meridian.Application.EntityMaster;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Core.ReferenceData;
using Meridian.Identity.Auth;
using Meridian.Strategies.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class WorkstationEndpoints
{
    /// <summary>
    /// Cross-strategy aggregate portfolio routes: netted positions, gross/net exposure, and
    /// per-symbol exposure across all active runs — the same aggregation surface that feeds
    /// the portfolio-aware pre-trade risk rules. All routes require trade-read permission,
    /// and the per-run position breakdown additionally filters fund-account contributions
    /// to the caller's scoped authority.
    /// </summary>
    private static void MapCrossStrategyPortfolioRoutes(RouteGroupBuilder portfolioGroup, JsonSerializerOptions jsonOptions)
    {
        portfolioGroup.MapGet(PortfolioSubroute(UiApiRoutes.PortfolioAggregate), async (HttpContext context) =>
        {
            var aggregator = context.RequestServices.GetService<IAggregatePortfolioService>();
            if (aggregator is null)
                return Results.Problem("Aggregate portfolio service is not available.", statusCode: StatusCodes.Status503ServiceUnavailable);

            var positions = aggregator.GetAggregatedPositions();
            var scoped = await FilterToAuthorizedAccountsAsync(context, positions).ConfigureAwait(false);
            return Results.Json(scoped, jsonOptions);
        })
        .WithName("GetPortfolioAggregate")
        .Produces<IReadOnlyList<AggregatedPosition>>(200)
        .Produces(403)
        .Produces(503)
        .RequirePermission(UserPermission.ViewTrades);

        portfolioGroup.MapGet(PortfolioSubroute(UiApiRoutes.PortfolioExposure), async (
            HttpContext context, [FromQuery] bool? includePositions) =>
        {
            var aggregator = context.RequestServices.GetService<IAggregatePortfolioService>();
            if (aggregator is null)
                return Results.Problem("Aggregate portfolio service is not available.", statusCode: StatusCodes.Status503ServiceUnavailable);

            // Built from the caller's authorized contributions rather than
            // GetCrossStrategyExposure(): the summary must not span funds the caller
            // cannot see, and per-contribution valuation is the only correct basis when
            // runs hold opposing quantities of the same symbol (the netted signed
            // weighted-average cost can go negative and produce nonsensical gross).
            var scoped = await FilterToAuthorizedAccountsAsync(
                context, aggregator.GetAggregatedPositions()).ConfigureAwait(false);
            var report = BuildExposureReport(scoped, includePositions == true);
            if (context.RequestServices.GetService<IssuerConcentrationService>() is { } issuers)
            {
                report = report with
                {
                    IssuerConcentration = await issuers
                        .ComputeAsync(SymbolGrossExposure(scoped), report.GrossExposure, DateOnly.FromDateTime(report.AsOf.UtcDateTime), context.RequestAborted)
                        .ConfigureAwait(false)
                };
            }

            return Results.Json(report, jsonOptions);
        })
        .WithName("GetPortfolioExposure")
        .Produces<CrossStrategyExposureReport>(200)
        .Produces(400)
        .Produces(403)
        .Produces(503)
        .RequirePermission(UserPermission.ViewTrades);

        portfolioGroup.MapGet(PortfolioSubroute(UiApiRoutes.PortfolioSymbolExposure), async (string symbol, HttpContext context) =>
        {
            var aggregator = context.RequestServices.GetService<IAggregatePortfolioService>();
            if (aggregator is null)
                return Results.Problem("Aggregate portfolio service is not available.", statusCode: StatusCodes.Status503ServiceUnavailable);

            // Same scoping as the aggregate route: a per-symbol net/gross across every
            // registered account would otherwise leak other funds' holdings exactly.
            var scoped = await FilterToAuthorizedAccountsAsync(
                context, aggregator.GetAggregatedPositions()).ConfigureAwait(false);
            var contributions = scoped
                .Where(position => string.Equals(position.Symbol, symbol, StringComparison.OrdinalIgnoreCase))
                .SelectMany(static position => position.Contributions)
                .ToArray();

            return Results.Json(
                new NetSymbolPosition(
                    Symbol: symbol,
                    NetQuantity: contributions.Sum(static c => c.Quantity),
                    GrossQuantity: contributions.Sum(static c => Math.Abs(c.Quantity))),
                jsonOptions);
        })
        .WithName("GetPortfolioSymbolExposure")
        .Produces<NetSymbolPosition>(200)
        .Produces(403)
        .Produces(503)
        .RequirePermission(UserPermission.ViewTrades);
    }

    /// <summary>
    /// One contribution's absolute exposure. Same multiplier the risk snapshot applies: an
    /// operator-facing exposure figure that contradicts enforcement is worse than no figure at all.
    /// </summary>
    private static decimal ContributionGross(RunPositionContribution contribution)
        => Math.Abs(contribution.Quantity)
           * Math.Abs(contribution.CostBasis)
           * Meridian.Execution.Sdk.ContractSizing.MultiplierOrOne(contribution.ContractMultiplier);

    /// <summary>Gross exposure per symbol, on the same basis as <see cref="BuildExposureReport"/>.</summary>
    internal static IReadOnlyList<(string Symbol, decimal Gross)> SymbolGrossExposure(IReadOnlyList<AggregatedPosition> positions)
        => positions
            .Select(static position => (position.Symbol, position.Contributions.Sum(ContributionGross)))
            .ToArray();

    /// <summary>
    /// Calculate each authorized contribution before netting. Opposing quantities can produce
    /// a negative signed weighted-average cost even when both lots have positive costs.
    /// Keep the legacy risk inputs unchanged. Publish comparable monetary amounts only when
    /// the whole population carries a usable multiplier and one recognized cost currency.
    /// </summary>
    internal static CrossStrategyExposureReport BuildExposureReport(
        IReadOnlyList<AggregatedPosition> positions, bool includePositions = false)
    {
        var longExposure = 0m;
        var shortExposure = 0m;
        var total = 0;
        var covered = 0;
        string? currency = null;
        var mixedCurrencies = false;
        var missingContributions = false;
        var symbolGross = new List<(string Symbol, decimal Gross)>(positions.Count);

        foreach (var position in positions)
        {
            missingContributions |= position.Contributions.Count == 0;
            var gross = 0m;
            foreach (var contribution in position.Contributions)
            {
                total++;
                if (contribution.ContractMultiplier > 0m &&
                    CurrencyCodeCatalog.TryNormalizeRecognized(contribution.CostBasisCurrency, out var code))
                {
                    covered++;
                    currency ??= code;
                    mixedCurrencies |= currency != code;
                }

                var value = ContributionGross(contribution);
                gross += value;
                if (contribution.Quantity >= 0m)
                {
                    longExposure += value;
                }
                else
                {
                    shortExposure += value;
                }
            }

            symbolGross.Add((position.Symbol, gross));
        }

        var reason = missingContributions ? "Some positions have no contribution detail."
            : total == 0 ? "No contributions in the authorized scope."
            : covered != total ? "Some cost currencies or contract multipliers are missing or invalid."
            : mixedCurrencies ? "Cost currencies differ. No FX conversion was applied."
            : null;

        WorkstationFinancialValueDto CostEvidence(decimal amount, string basis) => new(
            ExactValue: reason is null ? amount.ToString(CultureInfo.InvariantCulture) : null,
            Currency: reason is null ? currency : null,
            Basis: basis,
            ObservedAtUtc: null,
            Availability: reason is null ? WorkstationFinancialAvailability.Complete : WorkstationFinancialAvailability.Unavailable,
            CoveredCount: covered,
            TotalCount: total,
            UnavailableReason: reason);

        var grossCost = longExposure + shortExposure;
        var netCost = longExposure - shortExposure;
        return new CrossStrategyExposureReport(
            GrossExposure: grossCost,
            NetExposure: netCost,
            Top5Concentrations: symbolGross
                .OrderByDescending(static entry => entry.Gross)
                .Take(5)
                .Select(static entry => entry.Symbol)
                .ToArray(),
            AsOf: DateTimeOffset.UtcNow)
        {
            GrossCostExposure = CostEvidence(grossCost, nameof(CrossStrategyExposureReport.GrossCostExposure)),
            NetCostExposure = CostEvidence(netCost, nameof(CrossStrategyExposureReport.NetCostExposure)),
            Positions = includePositions ? positions : null
        };
    }

    /// <summary>
    /// Filters per-run contributions to the caller's scoped account authority: fund-account
    /// contributions (Guid account ids) outside the caller's scoped trade-read grants are
    /// removed and the position aggregates recomputed from what survives, so one fund's
    /// operator cannot read another fund's holdings or trade intentions.
    /// <para>
    /// Fund-scoped fills carry their owning fund onto the contribution, so a fund-keyed
    /// contribution is checked against the caller's grants directly. What is left under a
    /// non-Guid account id is genuinely unattributed — paper runs, and anything placed with
    /// no fund scope — and cannot be shown to belong to this caller, so a scoped read does
    /// not include it. <see cref="UserPermission.AdminMaintenance"/> sees the full
    /// aggregation. One scope check per distinct account, not per contribution.
    /// </para>
    /// </summary>
    internal static async Task<IReadOnlyList<AggregatedPosition>> FilterToAuthorizedAccountsAsync(
        HttpContext context,
        IReadOnlyList<AggregatedPosition> positions)
    {
        if (EndpointAuthorization.HasPermission(context, UserPermission.AdminMaintenance))
        {
            return positions;
        }

        var scopeCache = new Dictionary<Guid, bool>();
        foreach (var position in positions)
        {
            foreach (var contribution in position.Contributions)
            {
                if (!Guid.TryParse(contribution.AccountId, out var fundAccountId) ||
                    scopeCache.ContainsKey(fundAccountId))
                {
                    continue;
                }

                scopeCache[fundAccountId] = await EndpointAuthorization.HasScopedPermissionAsync(
                    context,
                    UserPermission.ViewTrades,
                    AccessScopeKindDto.Account,
                    fundAccountId,
                    context.RequestAborted).ConfigureAwait(false);
            }
        }

        // Fund-scoped fills now carry their owning fund onto the contribution, so a
        // fund-keyed contribution is checked against the caller's grants directly. What
        // remains under a non-Guid account id is genuinely unattributed — paper runs, and
        // fills placed with no fund scope — and cannot be shown to belong to this caller,
        // so it stays hidden from a scoped read. Admin authority (returned above) sees all.
        const bool sharedBookVisible = false;

        var filtered = new List<AggregatedPosition>(positions.Count);
        foreach (var position in positions)
        {
            List<RunPositionContribution>? surviving = null;
            var removedAny = false;
            foreach (var contribution in position.Contributions)
            {
                var authorized = Guid.TryParse(contribution.AccountId, out var fundAccountId)
                    ? scopeCache[fundAccountId]
                    : sharedBookVisible;

                if (authorized)
                {
                    (surviving ??= []).Add(contribution);
                }
                else
                {
                    removedAny = true;
                }
            }

            if (!removedAny)
            {
                filtered.Add(position);
                continue;
            }

            if (surviving is not { Count: > 0 })
            {
                continue;
            }

            // Rebuild the aggregates from the surviving contributions with the same math
            // the aggregation service uses, so totals never leak filtered funds' sizes.
            var totalQuantity = surviving.Sum(static c => c.Quantity);
            filtered.Add(new AggregatedPosition(
                Symbol: position.Symbol,
                TotalQuantity: totalQuantity,
                LongQuantity: surviving.Where(static c => c.Quantity > 0).Sum(static c => c.Quantity),
                ShortQuantity: surviving.Where(static c => c.Quantity < 0).Sum(static c => Math.Abs(c.Quantity)),
                WeightedAverageCost: totalQuantity != 0m
                    ? surviving.Sum(static c => c.Quantity * c.CostBasis) / totalQuantity
                    : 0m,
                TotalUnrealisedPnl: surviving.Sum(static c => c.UnrealisedPnl),
                Contributions: surviving));
        }

        return filtered;
    }
}
