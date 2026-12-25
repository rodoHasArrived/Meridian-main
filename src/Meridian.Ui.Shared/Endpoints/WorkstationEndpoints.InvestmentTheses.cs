using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Strategies.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Investment thesis routes: why a strategy is researched, the versions put forward to test it,
/// and the stated criteria read on their retained runs. These are research records. No route
/// here approves, promotes, authorizes or sends anything.
/// </summary>
public static partial class WorkstationEndpoints
{
    private static void MapInvestmentThesisEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapGet(WorkstationSubroute(UiApiRoutes.InvestmentTheses), async (HttpContext context) =>
        {
            if (context.RequestServices.GetService<InvestmentThesisService>() is not { } service)
                return InvestmentThesisUnavailable();
            var list = await service.ListAsync(ResolveStrategyRunReadScope(context), context.RequestAborted).ConfigureAwait(false);
            return Results.Json(list, jsonOptions);
        })
        .WithName("ListInvestmentTheses")
        .Produces<InvestmentThesisListDto>(200)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope()
        .RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies);

        group.MapGet(WorkstationSubroute(UiApiRoutes.InvestmentThesisById), async (string thesisId, HttpContext context) =>
        {
            if (context.RequestServices.GetService<InvestmentThesisService>() is not { } service)
                return InvestmentThesisUnavailable();
            var thesis = await service.GetAsync(thesisId, ResolveStrategyRunReadScope(context), context.RequestAborted).ConfigureAwait(false);
            return thesis is null ? Results.NotFound() : Results.Json(thesis, jsonOptions);
        })
        .WithName("GetInvestmentThesis")
        .Produces<InvestmentThesisDto>(200)
        .Produces(404)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope()
        .RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies);

        // The theses a run was researched under, found through its strategy version. Read-only.
        group.MapGet(WorkstationSubroute(UiApiRoutes.RunsTheses), async (string runId, HttpContext context) =>
        {
            if (context.RequestServices.GetService<InvestmentThesisService>() is not { } service)
                return InvestmentThesisUnavailable();
            var theses = await service.GetForRunAsync(runId, ResolveStrategyRunReadScope(context), context.RequestAborted).ConfigureAwait(false);
            return theses is null ? Results.NotFound() : Results.Json(theses, jsonOptions);
        })
        .WithName("GetRunInvestmentTheses")
        .Produces<StrategyRunThesesDto>(200)
        .Produces(404)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope()
        .RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies);

        MapInvestmentThesisCommand<StateInvestmentThesisRequest>(
            group, jsonOptions, UiApiRoutes.InvestmentTheses, "StateInvestmentThesis",
            static (service, _, request, scope, actor, ct) => service.StateAsync(request, scope, actor, ct));

        MapInvestmentThesisCommand<ReviseInvestmentThesisRequest>(
            group, jsonOptions, UiApiRoutes.InvestmentThesisRevisions, "ReviseInvestmentThesis",
            static (service, thesisId, request, scope, actor, ct) => service.ReviseAsync(thesisId!, request, scope, actor, ct));

        MapInvestmentThesisCommand<LinkInvestmentThesisCandidateRequest>(
            group, jsonOptions, UiApiRoutes.InvestmentThesisCandidates, "LinkInvestmentThesisCandidate",
            static (service, thesisId, request, scope, actor, ct) => service.LinkCandidateAsync(thesisId!, request, scope, actor, ct));

        MapInvestmentThesisCommand<WithdrawInvestmentThesisCandidateRequest>(
            group, jsonOptions, UiApiRoutes.InvestmentThesisCandidateWithdrawals, "WithdrawInvestmentThesisCandidate",
            static (service, thesisId, request, scope, actor, ct) => service.WithdrawCandidateAsync(thesisId!, request, scope, actor, ct));

        MapInvestmentThesisCommand<ConcludeInvestmentThesisRequest>(
            group, jsonOptions, UiApiRoutes.InvestmentThesisConclusions, "ConcludeInvestmentThesis",
            static (service, thesisId, request, scope, actor, ct) => service.ConcludeAsync(thesisId!, request, scope, actor, ct));

        MapInvestmentThesisCommand<RetireStrategyVersionRequest>(
            group, jsonOptions, UiApiRoutes.InvestmentThesisRetirements, "RetireStrategyVersion",
            static (service, thesisId, request, scope, actor, ct) => service.RetireAsync(thesisId!, request, scope, actor, ct));
    }

    private static void MapInvestmentThesisCommand<TRequest>(
        RouteGroupBuilder group,
        JsonSerializerOptions jsonOptions,
        string route,
        string name,
        Func<InvestmentThesisService, string?, TRequest, StrategyRunReadScope, string, CancellationToken, Task<InvestmentThesisResult>> command)
        where TRequest : class
    {
        group.MapPost(WorkstationSubroute(route), async (TRequest? request, HttpContext context) =>
        {
            if (context.RequestServices.GetService<InvestmentThesisService>() is not { } service)
                return InvestmentThesisUnavailable();
            if (request is null)
                return Results.BadRequest(new { error = "A request body is required." });
            // The record names who wrote it, so an unnamed caller records nothing.
            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                return Results.Unauthorized();

            var thesisId = context.Request.RouteValues["thesisId"]?.ToString();
            var result = await command(service, thesisId, request, ResolveStrategyRunReadScope(context), actor, context.RequestAborted)
                .ConfigureAwait(false);
            return result.Outcome switch
            {
                InvestmentThesisOutcome.Ok => Results.Json(result.Thesis, jsonOptions),
                InvestmentThesisOutcome.NotFound => Results.NotFound(),
                InvestmentThesisOutcome.Conflict => Results.Json(
                    new { error = result.Errors.FirstOrDefault(), errors = result.Errors }, jsonOptions, statusCode: StatusCodes.Status409Conflict),
                _ => Results.Json(
                    new { error = result.Errors.FirstOrDefault(), errors = result.Errors }, jsonOptions, statusCode: StatusCodes.Status400BadRequest)
            };
        })
        .WithName(name)
        .Produces<InvestmentThesisDto>(200)
        .Produces(400)
        .Produces(401)
        .Produces(404)
        .Produces(409)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope()
        .RequirePermission(UserPermission.ManageStrategies)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);
    }

    private static IResult InvestmentThesisUnavailable() =>
        Results.Problem("Investment thesis services are not registered.", statusCode: StatusCodes.Status501NotImplemented);
}
