using System.Text.Json;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Api;
using Meridian.Identity.Auth;
using Meridian.Strategies.Interfaces;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Adds one recorded Strategy Builder backtest to strategy history. The run it writes is research
/// only: it can be read and compared, and promotion always refuses it.
/// </summary>
public static partial class WorkstationEndpoints
{
    private static void MapStrategyBuilderHistoryEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderEvidenceHistory), async (string definitionId, string evidenceId, HttpContext context) =>
        {
            if (ResolveStrategyBuilderPublisher(context) is not { } publisher)
                return StrategyBuilderUnavailable(jsonOptions);

            var scope = ResolveStrategyRunReadScope(context);
            var publication = await publisher
                .GetAsync(scope.TenantId!, scope.CompanyId!, definitionId, evidenceId, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(publication, StrategyBuilderJsonContext.Default.StrategyBuilderPublication,
                statusCode: publication.Status == StrategyBuilderPublicationStatus.NotFound ? StatusCodes.Status404NotFound : StatusCodes.Status200OK);
        })
        .WithName("GetStrategyBuilderEvidenceHistory").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .Produces<StrategyBuilderPublication>(200)
        .Produces<StrategyBuilderPublication>(404)
        .Produces(501);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderEvidenceHistory), async (string definitionId, string evidenceId, HttpContext context, CancellationToken ct) =>
        {
            if (!HasPermission(context, UserPermission.ManageStrategies))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (ResolveStrategyBuilderPublisher(context) is not { } publisher)
                return StrategyBuilderUnavailable(jsonOptions);
            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                return Results.Unauthorized();

            var scope = ResolveStrategyRunReadScope(context);
            var publication = await publisher
                .PublishAsync(scope.TenantId!, scope.CompanyId!, actor, definitionId, evidenceId, ct).ConfigureAwait(false);
            return Results.Json(publication, StrategyBuilderJsonContext.Default.StrategyBuilderPublication,
                statusCode: publication.Status switch
                {
                    StrategyBuilderPublicationStatus.Published => StatusCodes.Status200OK,
                    StrategyBuilderPublicationStatus.NotFound => StatusCodes.Status404NotFound,
                    _ => StatusCodes.Status409Conflict
                });
        })
        .WithName("AddStrategyBuilderEvidenceToHistory").RequirePermission(UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<StrategyBuilderPublication>(200)
        .Produces(403)
        .Produces<StrategyBuilderPublication>(404)
        .Produces<StrategyBuilderPublication>(409)
        .Produces(501);
    }

    /// <summary>The publisher, or null on a host that keeps no strategy history or no builder research.</summary>
    private static StrategyBuilderRunPublisher? ResolveStrategyBuilderPublisher(HttpContext context) =>
        context.RequestServices.GetService<IStrategyRepository>() is null || context.RequestServices.GetService<StrategyBuilderEvidenceService>() is null
            ? null
            : context.RequestServices.GetService<StrategyBuilderRunPublisher>();
}
