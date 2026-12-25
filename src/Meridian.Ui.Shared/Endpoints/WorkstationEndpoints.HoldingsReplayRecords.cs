using System.Text.Json;
using Meridian.Backtesting.HoldingsRisk;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class WorkstationEndpoints
{
    /// <summary>Keeps period replays and compares them, under the same rules as kept scenarios.</summary>
    private static void MapHoldingsReplayRecordRoutes(RouteGroupBuilder portfolioGroup, JsonSerializerOptions jsonOptions)
    {
        portfolioGroup.MapPost(PortfolioSubroute(UiApiRoutes.PortfolioReplayRecords), (
            HoldingsReplayKeepRequest request, HttpContext context, CancellationToken ct) => WithReplayRecordsAsync(context, async (records, scope, oms) =>
        {
            if (HoldingsReplayRecordService.Validate(request) is { } invalid)
                return Results.Problem(invalid, statusCode: StatusCodes.Status400BadRequest);
            if (await ReadPortfolioBookAsync(context, scope.FundAccountId, oms).ConfigureAwait(false) is not { } book)
                return Results.Problem(NoPortfolioForScope, statusCode: StatusCodes.Status409Conflict);
            return Results.Json(await records.KeepAsync(scope, HypotheticalBook(book, context), request, ResolveCurrentActor(context), ct).ConfigureAwait(false), jsonOptions);
        }))
        .WithName("KeepPortfolioReplay")
        .WithDescription("Replays a past period on the caller's authorized current holdings and keeps the result with the holdings, prices, reference facts and closes it used. The record is analysis only and is never rewritten; no order, position, balance or risk limit is changed.")
        .RequirePermission(UserPermission.ViewTrades)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<HoldingsReplayRecordDto>(200)
        .ProducesProblem(400)
        .Produces(403)
        .ProducesProblem(409)
        .ProducesProblem(503);

        portfolioGroup.MapGet(PortfolioSubroute(UiApiRoutes.PortfolioReplayRecords), (
            HttpContext context, CancellationToken ct) => WithReplayRecordsAsync(context, async (records, scope, _) =>
            Results.Json(await records.ListAsync(scope.FundAccountId, ct).ConfigureAwait(false), jsonOptions)))
        .WithName("ListPortfolioReplayRecords")
        .RequirePermission(UserPermission.ViewTrades)
        .Produces<HoldingsReplayRecordListDto>(200)
        .ProducesProblem(400)
        .Produces(403)
        .ProducesProblem(409)
        .ProducesProblem(503);

        portfolioGroup.MapGet(PortfolioSubroute(UiApiRoutes.PortfolioReplayRecordById), (
            string recordId, HttpContext context, CancellationToken ct) => WithReplayRecordsAsync(context, async (records, scope, _) =>
            await records.GetAsync(scope.FundAccountId, recordId, ct).ConfigureAwait(false) is { } record ? Results.Json(record, jsonOptions) : NoReplayRecord()))
        .WithName("GetPortfolioReplayRecord")
        .RequirePermission(UserPermission.ViewTrades)
        .Produces<HoldingsReplayRecordDto>(200)
        .ProducesProblem(400)
        .Produces(403)
        .ProducesProblem(404)
        .ProducesProblem(409)
        .ProducesProblem(422)
        .ProducesProblem(503);

        portfolioGroup.MapDelete(PortfolioSubroute(UiApiRoutes.PortfolioReplayRecordById), (
            string recordId, HttpContext context, CancellationToken ct) => WithReplayRecordsAsync(context, async (records, scope, _) =>
        {
            if (!await records.DeleteAsync(scope.FundAccountId, recordId, ct).ConfigureAwait(false))
                return NoReplayRecord();
            LogKeptStudyDeleted(context, "replay", recordId);
            return Results.NoContent();
        }))
        .WithName("DeletePortfolioReplayRecord")
        .WithDescription("Deletes one kept replay for good. It removes analysis only; no stored price, order, position, balance or risk limit is changed.")
        .RequirePermission(UserPermission.ViewTrades)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces(204)
        .ProducesProblem(400)
        .Produces(403)
        .ProducesProblem(404)
        .ProducesProblem(409)
        .ProducesProblem(503);

        portfolioGroup.MapPost(PortfolioSubroute(UiApiRoutes.PortfolioReplayRecordSince), (
            string recordId, HttpContext context, CancellationToken ct) => WithReplayRecordsAsync(context, async (records, scope, oms) =>
        {
            if (await ReadPortfolioBookAsync(context, scope.FundAccountId, oms).ConfigureAwait(false) is not { } book)
                return Results.Problem(NoPortfolioForScope, statusCode: StatusCodes.Status409Conflict);
            return await records.CompareSinceAsync(scope, HypotheticalBook(book, context), recordId, ct).ConfigureAwait(false) is { } since
                ? Results.Json(since, jsonOptions) : NoReplayRecord();
        }))
        .WithName("ComparePortfolioReplayRecordSince")
        .WithDescription("Works a kept replay out again from its own inputs, carries the caller's current holdings through the same period and closes, splits the difference into changes in holdings, changes in the market, both together and coverage, and says when stored history has been corrected since.")
        .DeclareNonMutating("Reads one kept record, the caller's authorized current holdings and stored bars and calculates in memory; the record is not rewritten and nothing is stored, ordered, staged or reserved.")
        .RequirePermission(UserPermission.ViewTrades)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<HoldingsReplaySinceDto>(200)
        .ProducesProblem(400)
        .Produces(403)
        .ProducesProblem(404)
        .ProducesProblem(409)
        .ProducesProblem(422)
        .ProducesProblem(503);
    }

    private static IResult NoReplayRecord() =>
        Results.Problem("No kept replay with this id belongs to this portfolio scope.", statusCode: StatusCodes.Status404NotFound);

    private static Task<IResult> WithReplayRecordsAsync(HttpContext context, Func<HoldingsReplayRecordService, HoldingsScenarioScope, IOrderManager?, Task<IResult>> read) =>
        WithKeptStudiesAsync(context, "Kept replays are not available on this host.", read);
}
