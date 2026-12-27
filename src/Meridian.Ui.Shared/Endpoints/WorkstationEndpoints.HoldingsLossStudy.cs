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
    /// Replays stored daily moves on the holdings the portfolio page shows. It reads the same
    /// authorized book, at the same marks, so its figures describe what the operator is looking at.
    /// </summary>
    private static void MapHoldingsLossStudyRoute(RouteGroupBuilder portfolioGroup, JsonSerializerOptions jsonOptions)
    {
        portfolioGroup.MapPost(PortfolioSubroute(UiApiRoutes.PortfolioLossStudy), async (
            HoldingsLossStudyRequest request, HttpContext context, CancellationToken ct) =>
        {
            if (!TryPortfolioScope(context.Request.Query, out var accountId))
                return Results.Problem("This portfolio scope is not supported. Choose the whole book or one account.", statusCode: StatusCodes.Status400BadRequest);
            if (HoldingsLossStudyService.Validate(request) is { } invalid)
                return Results.Problem(invalid, statusCode: StatusCodes.Status400BadRequest);
            if (context.RequestServices.GetService<HoldingsLossStudyService>() is not { } study)
                return WorkstationServiceUnavailable("Stored market data is not available on this host, so past moves cannot be replayed.");

            var book = await ReadPortfolioBookAsync(context, accountId, context.RequestServices.GetService<IOrderManager>()).ConfigureAwait(false);
            if (book is null)
                return Results.Problem("The portfolio is not available for this scope, so there are no holdings to study.", statusCode: StatusCodes.Status409Conflict);

            var (holdings, _, _) = ValuePortfolioBook(book, context);
            var quotes = context.RequestServices.GetService<QuoteCollector>();
            var trades = context.RequestServices.GetService<TradeDataCollector>();
            var positions = book.Positions.Zip(holdings, static (position, valued) => new HoldingsLossPosition(
                position.Symbol,
                position.ExactQuantity,
                position.ContractMultiplier * PositionPriceQuotations.ToUnitPrice(1m, position.MarkQuotation),
                valued.MarketValue)).ToArray();
            var result = await study.StudyAsync(
                new HoldingsLossBook(positions, book.Currency, book.Value, symbol => ResolveObservedMark(symbol, quotes, trades).Price),
                request, ct).ConfigureAwait(false);
            return Results.Json(result, jsonOptions);
        })
        .WithName("StudyPortfolioLosses")
        .WithDescription("Replays stored daily moves on the caller's authorized current holdings, optionally with trades to try, and reports the losses, what drove them and whether they depend on the provider read.")
        .DeclareNonMutating("Reads the caller's authorized current holdings, stored daily bars and the Security Master through read-only paths and calculates in memory; nothing is stored, ordered, staged or reserved, and no risk limit reads the result.")
        .RequirePermission(UserPermission.ViewTrades)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<HoldingsLossStudyDto>(200)
        .ProducesProblem(400)
        .Produces(403)
        .ProducesProblem(409)
        .ProducesProblem(503);
    }
}
