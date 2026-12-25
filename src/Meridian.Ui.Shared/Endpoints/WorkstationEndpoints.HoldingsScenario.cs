using System.Text.Json;
using Meridian.Backtesting.HoldingsRisk;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Domain.Collectors;
using Meridian.Execution.Sdk;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class WorkstationEndpoints
{
    /// <summary>
    /// Reprices the holdings the portfolio page shows under hypothetical conditions. It copies the
    /// same authorized book, at the same marks, and has no way to write back to it.
    /// </summary>
    private static void MapHoldingsScenarioRoute(RouteGroupBuilder portfolioGroup, JsonSerializerOptions jsonOptions)
    {
        portfolioGroup.MapPost(PortfolioSubroute(UiApiRoutes.PortfolioScenario), async (
            HoldingsScenarioRequest request, HttpContext context, CancellationToken ct) =>
        {
            if (!TryPortfolioScope(context.Request.Query, out var accountId))
                return Results.Problem("This portfolio scope is not supported. Choose the whole book or one account.", statusCode: StatusCodes.Status400BadRequest);
            if (HoldingsScenarioService.Validate(request) is { } invalid)
                return Results.Problem(invalid, statusCode: StatusCodes.Status400BadRequest);
            if (context.RequestServices.GetService<HoldingsScenarioService>() is not { } scenarios)
                return WorkstationServiceUnavailable("Holdings scenarios are not available on this host.");

            var book = await ReadPortfolioBookAsync(context, accountId, context.RequestServices.GetService<IOrderManager>()).ConfigureAwait(false);
            if (book is null)
                return Results.Problem("The portfolio is not available for this scope, so there are no holdings to evaluate.", statusCode: StatusCodes.Status409Conflict);

            var result = await scenarios.EvaluateAsync(HypotheticalBook(book, context), request, ct).ConfigureAwait(false);
            return Results.Json(result, jsonOptions);
        })
        .WithName("EvaluatePortfolioScenario")
        .WithDescription("Reprices the caller's authorized current holdings, options included, under hypothetical prices, volatility, interest rates and time, optionally with trades to try, and reports the change, its causes, a price and volatility grid and the price move that reaches a chosen loss.")
        .DeclareNonMutating("Reads the caller's authorized current holdings, observed marks and the Security Master through read-only paths and calculates in memory; nothing is stored, ordered, staged or reserved, and no risk limit reads the result.")
        .RequirePermission(UserPermission.ViewTrades)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<HoldingsScenarioDto>(200)
        .ProducesProblem(400)
        .Produces(403)
        .ProducesProblem(409)
        .ProducesProblem(503);
    }

    /// <summary>A copy of the authorized book, at the marks the portfolio page shows, for a study to reprice.</summary>
    private static HoldingsScenarioBook HypotheticalBook(PortfolioBook book, HttpContext context)
    {
        var (holdings, _, _) = ValuePortfolioBook(book, context);
        var quotes = context.RequestServices.GetService<QuoteCollector>();
        var trades = context.RequestServices.GetService<TradeDataCollector>();
        var clock = context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
        var positions = book.Positions.Zip(holdings, static (position, valued) => new HoldingsScenarioPosition(
            position.Symbol,
            position.ExactQuantity,
            position.ContractMultiplier * PositionPriceQuotations.ToUnitPrice(1m, position.MarkQuotation),
            valued.MarketValue,
            valued.ObservedAtUtc)).ToArray();
        // A mark stamped in the future is refused, as it is for a held position. The time is read with
        // the mark, so a quote that arrives while this runs still counts.
        ScenarioMark? Mark(string symbol) =>
            ResolveObservedMark(symbol, quotes, trades) is ({ } price, var observed) && !(observed > clock.GetUtcNow()) ? new ScenarioMark(price, observed) : null;
        return new HoldingsScenarioBook(positions, book.Currency, book.Value, Mark, book.Cash);
    }
}
