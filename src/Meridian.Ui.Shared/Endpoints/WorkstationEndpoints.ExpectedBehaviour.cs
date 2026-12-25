using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Identity.Auth;
using Meridian.Strategies.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Expected-behaviour reads: a run read against the envelope recorded at its promotion. The read
/// writes nothing.
/// </summary>
public static partial class WorkstationEndpoints
{
    private static void MapRunExpectedBehaviourEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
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
    }
}
