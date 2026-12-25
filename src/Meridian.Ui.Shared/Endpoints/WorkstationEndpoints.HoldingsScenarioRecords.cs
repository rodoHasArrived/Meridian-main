using System.Text.Json;
using Meridian.Backtesting.HoldingsRisk;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.Execution.Models;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class WorkstationEndpoints
{
    private const string NoPortfolioForScope = "The portfolio is not available for this scope, so there are no holdings to evaluate.";

    /// <summary>
    /// Keeps holdings scenarios and compares them. A record is found only under the account it was
    /// kept for, by someone who may read that account's portfolio.
    /// </summary>
    private static void MapHoldingsScenarioRecordRoutes(RouteGroupBuilder portfolioGroup, JsonSerializerOptions jsonOptions)
    {
        portfolioGroup.MapPost(PortfolioSubroute(UiApiRoutes.PortfolioScenarioRecords), (
            HoldingsScenarioKeepRequest request, HttpContext context, CancellationToken ct) => WithScenarioRecordsAsync(context, async (records, scope, oms) =>
        {
            if (HoldingsScenarioRecordService.Validate(request) is { } invalid)
                return Results.Problem(invalid, statusCode: StatusCodes.Status400BadRequest);
            if (await ReadPortfolioBookAsync(context, scope.FundAccountId, oms).ConfigureAwait(false) is not { } book)
                return Results.Problem(NoPortfolioForScope, statusCode: StatusCodes.Status409Conflict);
            var record = await records.KeepAsync(scope, HypotheticalBook(book, context), request, ResolveCurrentActor(context), ct).ConfigureAwait(false);
            return Results.Json(record, jsonOptions);
        }))
        .WithName("KeepPortfolioScenario")
        .WithDescription("Evaluates a scenario on the caller's authorized current holdings and keeps the result with the holdings, prices and reference facts it used. The record is analysis only and is never rewritten; no order, position, balance or risk limit is changed.")
        .RequirePermission(UserPermission.ViewTrades)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<HoldingsScenarioRecordDto>(200)
        .ProducesProblem(400)
        .Produces(403)
        .ProducesProblem(409)
        .ProducesProblem(503);

        portfolioGroup.MapGet(PortfolioSubroute(UiApiRoutes.PortfolioScenarioRecords), (
            HttpContext context, CancellationToken ct) => WithScenarioRecordsAsync(context, async (records, scope, _) =>
            Results.Json(await records.ListAsync(scope.FundAccountId, ct).ConfigureAwait(false), jsonOptions)))
        .WithName("ListPortfolioScenarioRecords")
        .RequirePermission(UserPermission.ViewTrades)
        .Produces<HoldingsScenarioRecordListDto>(200)
        .ProducesProblem(400)
        .Produces(403)
        .ProducesProblem(409)
        .ProducesProblem(503);

        portfolioGroup.MapGet(PortfolioSubroute(UiApiRoutes.PortfolioScenarioRecordById), (
            string recordId, HttpContext context, CancellationToken ct) => WithScenarioRecordsAsync(context, async (records, scope, _) =>
            await records.GetAsync(scope.FundAccountId, recordId, ct).ConfigureAwait(false) is { } record ? Results.Json(record, jsonOptions) : NoScenarioRecord()))
        .WithName("GetPortfolioScenarioRecord")
        .RequirePermission(UserPermission.ViewTrades)
        .Produces<HoldingsScenarioRecordDto>(200)
        .ProducesProblem(400)
        .Produces(403)
        .ProducesProblem(404)
        .ProducesProblem(409)
        .ProducesProblem(422)
        .ProducesProblem(503);

        portfolioGroup.MapDelete(PortfolioSubroute(UiApiRoutes.PortfolioScenarioRecordById), (
            string recordId, HttpContext context, CancellationToken ct) => WithScenarioRecordsAsync(context, async (records, scope, _) =>
        {
            if (!await records.DeleteAsync(scope.FundAccountId, recordId, ct).ConfigureAwait(false))
                return NoScenarioRecord();
            LogKeptStudyDeleted(context, "scenario", recordId);
            return Results.NoContent();
        }))
        .WithName("DeletePortfolioScenarioRecord")
        .WithDescription("Deletes one kept scenario for good. It removes analysis only; no order, position, balance or risk limit is changed.")
        .RequirePermission(UserPermission.ViewTrades)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces(204)
        .ProducesProblem(400)
        .Produces(403)
        .ProducesProblem(404)
        .ProducesProblem(409)
        .ProducesProblem(503);

        portfolioGroup.MapPost(PortfolioSubroute(UiApiRoutes.PortfolioScenarioRecordSince), (
            string recordId, HttpContext context, CancellationToken ct) => WithScenarioRecordsAsync(context, async (records, scope, oms) =>
        {
            if (await ReadPortfolioBookAsync(context, scope.FundAccountId, oms).ConfigureAwait(false) is not { } book)
                return Results.Problem(NoPortfolioForScope, statusCode: StatusCodes.Status409Conflict);
            return await records.CompareSinceAsync(scope, HypotheticalBook(book, context), recordId, ct).ConfigureAwait(false) is { } since
                ? Results.Json(since, jsonOptions) : NoScenarioRecord();
        }))
        .WithName("ComparePortfolioScenarioRecordSince")
        .WithDescription("Works a kept scenario out again from its own inputs, applies the same assumptions to the caller's current holdings, and splits the difference into changes in holdings, changes in the market, both together and coverage.")
        .DeclareNonMutating("Reads one kept record and the caller's authorized current holdings and calculates in memory; the record is not rewritten and nothing is stored, ordered, staged or reserved.")
        .RequirePermission(UserPermission.ViewTrades)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<HoldingsScenarioSinceDto>(200)
        .ProducesProblem(400)
        .Produces(403)
        .ProducesProblem(404)
        .ProducesProblem(409)
        .ProducesProblem(422)
        .ProducesProblem(503);

        portfolioGroup.MapPost(PortfolioSubroute(UiApiRoutes.PortfolioScenarioChoices), async (
            HoldingsChoicesRequest request, HttpContext context, CancellationToken ct) =>
        {
            if (HoldingsScenarioService.ValidateChoices(request) is { } invalid)
                return Results.Problem(invalid, statusCode: StatusCodes.Status400BadRequest);
            if (request.RecordId is not null)
                return await WithScenarioRecordsAsync(context, async (records, scope, _) =>
                    await records.CompareChoicesAsync(scope.FundAccountId, request, ct).ConfigureAwait(false) is { } kept
                        ? Results.Json(kept, jsonOptions) : NoScenarioRecord()).ConfigureAwait(false);

            if (!TryPortfolioScope(context.Request.Query, out var accountId))
                return Results.Problem("This portfolio scope is not supported. Choose the whole book or one account.", statusCode: StatusCodes.Status400BadRequest);
            if (context.RequestServices.GetService<HoldingsScenarioService>() is not { } scenarios)
                return WorkstationServiceUnavailable("Holdings scenarios are not available on this host.");
            if (await ReadPortfolioBookAsync(context, accountId, context.RequestServices.GetService<IOrderManager>()).ConfigureAwait(false) is not { } book)
                return Results.Problem(NoPortfolioForScope, statusCode: StatusCodes.Status409Conflict);
            return Results.Json(await scenarios.CompareChoicesAsync(HypotheticalBook(book, context), request, ct).ConfigureAwait(false), jsonOptions);
        })
        .WithName("ComparePortfolioChoices")
        .WithDescription("Applies the same hypothetical conditions to the caller's authorized holdings as they are and after each of up to five sets of trades, and reports each outcome with the cash the trades would use. It starts from today's holdings or from a kept scenario's.")
        .DeclareNonMutating("Reads the caller's authorized holdings, observed marks, the Security Master and at most one kept record and calculates in memory; nothing is stored, ordered, staged or reserved, and no risk limit reads the result.")
        .RequirePermission(UserPermission.ViewTrades)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<HoldingsChoicesDto>(200)
        .ProducesProblem(400)
        .Produces(403)
        .ProducesProblem(404)
        .ProducesProblem(409)
        .ProducesProblem(422)
        .ProducesProblem(503);
    }

    private static IResult NoScenarioRecord() =>
        Results.Problem("No kept scenario with this id belongs to this portfolio scope.", statusCode: StatusCodes.Status404NotFound);

    private static Task<IResult> WithScenarioRecordsAsync(
        HttpContext context, Func<HoldingsScenarioRecordService, HoldingsScenarioScope, IOrderManager?, Task<IResult>> read) =>
        WithKeptStudiesAsync(context, "Kept scenarios are not available on this host.", read);

    /// <summary>Records who deleted a kept study.</summary>
    /// <param name="recordId">Id of a study that was found, so 32 hexadecimal characters. Logged as a GUID it can carry no other text; the account is left out.</param>
    private static void LogKeptStudyDeleted(HttpContext context, string study, string recordId) =>
        context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("Meridian.KeptHoldingsStudies")
            .LogInformation("Kept holdings {Study} {RecordId} deleted by {Actor}", study, Guid.ParseExact(recordId, "N"), ResolveCurrentActor(context));

    /// <summary>Checks the scope and the caller's right to read it before any record is touched.</summary>
    private static async Task<IResult> WithKeptStudiesAsync<TRecords>(
        HttpContext context, string unavailable, Func<TRecords, HoldingsScenarioScope, IOrderManager?, Task<IResult>> read) where TRecords : class
    {
        if (!TryPortfolioScope(context.Request.Query, out var accountId))
            return Results.Problem("This portfolio scope is not supported. Choose the whole book or one account.", statusCode: StatusCodes.Status400BadRequest);
        if (context.RequestServices.GetService<TRecords>() is not { } records)
            return WorkstationServiceUnavailable(unavailable);
        var oms = context.RequestServices.GetService<IOrderManager>();
        if (!await CanReadPortfolioScopeAsync(context, accountId, oms).ConfigureAwait(false))
            return Results.Problem(NoPortfolioForScope, statusCode: StatusCodes.Status409Conflict);

        var source = context.RequestServices.GetService<IPortfolioState>() is BrokeragePortfolioState
            ? HoldingsScenarioRecordTokens.SourceBroker : HoldingsScenarioRecordTokens.SourcePaper;
        try
        {
            return await read(records, new HoldingsScenarioScope(accountId, source), oms).ConfigureAwait(false);
        }
        catch (InvalidDataException ex)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity);
        }
        catch (HoldingsScenarioConflictException ex)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }
}
