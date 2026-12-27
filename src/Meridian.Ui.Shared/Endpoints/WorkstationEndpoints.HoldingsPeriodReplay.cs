using System.Text.Json;
using Meridian.Backtesting.HoldingsRisk;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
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
    /// Carries the holdings the portfolio page shows through a past period's stored price moves. It
    /// copies the same authorized book as the scenario, and has no way to write back to it.
    /// </summary>
    private static void MapHoldingsPeriodReplayRoute(RouteGroupBuilder portfolioGroup, JsonSerializerOptions jsonOptions)
    {
        portfolioGroup.MapPost(PortfolioSubroute(UiApiRoutes.PortfolioPeriodReplay), async (
            HoldingsPeriodReplayRequest request, HttpContext context, CancellationToken ct) =>
        {
            if (!TryPortfolioScope(context.Request.Query, out var accountId))
                return Results.Problem("This portfolio scope is not supported. Choose the whole book or one account.", statusCode: StatusCodes.Status400BadRequest);
            if (HoldingsPeriodReplayService.Validate(request) is { } invalid)
                return Results.Problem(invalid, statusCode: StatusCodes.Status400BadRequest);
            if (context.RequestServices.GetService<HoldingsPeriodReplayService>() is not { } replays)
                return WorkstationServiceUnavailable("Stored market data is not available on this host, so past periods cannot be replayed.");

            var book = await ReadPortfolioBookAsync(context, accountId, context.RequestServices.GetService<IOrderManager>()).ConfigureAwait(false);
            if (book is null)
                return Results.Problem("The portfolio is not available for this scope, so there are no holdings to replay.", statusCode: StatusCodes.Status409Conflict);

            var result = await replays.ReplayAsync(HypotheticalBook(book, context), request, ct).ConfigureAwait(false);
            return Results.Json(result, jsonOptions);
        })
        .WithName("ReplayPortfolioPeriod")
        .WithDescription("Carries the caller's authorized current holdings, options included, through the stored price moves of a past period, or finds the stretch of stored history that would have cost them the most, optionally with stand-ins for missing history and trades to try.")
        .DeclareNonMutating("Reads the caller's authorized current holdings, observed marks, stored daily bars and the Security Master through read-only paths and calculates in memory; nothing is stored, ordered, staged or reserved, and no risk limit reads the result.")
        .RequirePermission(UserPermission.ViewTrades)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<HoldingsPeriodReplayDto>(200)
        .ProducesProblem(400)
        .Produces(403)
        .ProducesProblem(409)
        .ProducesProblem(503);
    }
}
