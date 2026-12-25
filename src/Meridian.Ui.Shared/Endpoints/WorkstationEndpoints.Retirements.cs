using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Identity.Auth;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Expected-behaviour reads and run retirement. The expected-behaviour read writes nothing; the
/// retirement stops an open run through the lifecycle manager and retains one post-mortem per run.
/// </summary>
public static partial class WorkstationEndpoints
{
    private static void MapRunRetirementEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        // Read-only: the run read against the envelope recorded at its promotion.
        group.MapGet(WorkstationSubroute(UiApiRoutes.RunsExpectedBehaviour), async (string runId, HttpContext context) =>
        {
            if (context.RequestServices.GetService<StrategyRunReadService>() is not { } reads)
                return Results.Problem("Strategy run read services are not registered.", statusCode: StatusCodes.Status501NotImplemented);
            var reading = await reads.GetExpectedBehaviourAsync(runId, ResolveStrategyRunReadScope(context), context.RequestAborted)
                .ConfigureAwait(false);
            return reading is null ? Results.NotFound() : Results.Json(reading, jsonOptions);
        })
        .WithName("GetRunExpectedBehaviour")
        .Produces<StrategyRunExpectedBehaviourDto>(200)
        .Produces(404)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope()
        .RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .AddEndpointFilter(RequireStrategyRunReadAccessAsync);

        group.MapGet(WorkstationSubroute(UiApiRoutes.RunsRetirement), async (string runId, HttpContext context) =>
        {
            if (context.RequestServices.GetService<StrategyRetirementService>() is not { } service)
                return RetirementUnavailable();
            var postMortem = await service.GetAsync(runId, ResolveStrategyRunReadScope(context), context.RequestAborted)
                .ConfigureAwait(false);
            return postMortem is null ? Results.NotFound() : Results.Json(postMortem, jsonOptions);
        })
        .WithName("GetRunRetirement")
        .Produces<StrategyRunPostMortem>(200)
        .Produces(404)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope()
        .RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .AddEndpointFilter(RequireStrategyRunReadAccessAsync);

        group.MapGet(WorkstationSubroute(UiApiRoutes.RunRetirements), async (HttpContext context) =>
        {
            if (context.RequestServices.GetService<StrategyRetirementService>() is not { } service)
                return RetirementUnavailable();
            var list = await service.ListAsync(ResolveStrategyRunReadScope(context), context.RequestAborted).ConfigureAwait(false);
            return Results.Json(list, jsonOptions);
        })
        .WithName("ListRunRetirements")
        .Produces<StrategyRunPostMortemListDto>(200)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope()
        .RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies);

        group.MapPost(WorkstationSubroute(UiApiRoutes.RunsRetirement), async (string runId, RetireStrategyRunRequest? request, HttpContext context) =>
        {
            if (context.RequestServices.GetService<StrategyRetirementService>() is not { } service)
                return RetirementUnavailable();
            if (request is null)
                return Results.BadRequest(new { error = "A request body is required." });
            // The post-mortem names who retired the run, so an unnamed caller retires nothing.
            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                return Results.Unauthorized();

            var result = await service.RetireAsync(runId, request, ResolveStrategyRunReadScope(context), actor, context.RequestAborted)
                .ConfigureAwait(false);
            return result.Outcome switch
            {
                StrategyRetirementOutcome.Ok => Results.Json(result.PostMortem, jsonOptions),
                StrategyRetirementOutcome.NotFound => Results.NotFound(),
                StrategyRetirementOutcome.Conflict or StrategyRetirementOutcome.StopFailed or StrategyRetirementOutcome.RevocationFailed => Results.Json(
                    new { error = result.Errors.FirstOrDefault(), errors = result.Errors, postMortem = result.PostMortem },
                    jsonOptions, statusCode: StatusCodes.Status409Conflict),
                _ => Results.Json(
                    new { error = result.Errors.FirstOrDefault(), errors = result.Errors }, jsonOptions, statusCode: StatusCodes.Status400BadRequest)
            };
        })
        .WithName("RetireRun")
        .Produces<StrategyRunPostMortem>(200)
        .Produces(400)
        .Produces(401)
        .Produces(404)
        .Produces(409)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope()
        .RequirePermission(UserPermission.ManageStrategies)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .AddEndpointFilter(RequireStrategyRunReadAccessAsync);
    }

    private static IResult RetirementUnavailable() =>
        Results.Problem("Run retirement services are not registered.", statusCode: StatusCodes.Status501NotImplemented);
}
