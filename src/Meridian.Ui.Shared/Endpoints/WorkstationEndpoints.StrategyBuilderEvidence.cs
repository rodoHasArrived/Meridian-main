using System.Text.Json;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Api;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Strategy builder research endpoints: the thesis behind a saved definition, research retained
/// for a revision, re-runs of it, and the readiness review. They record research and grant no
/// authority to trade.
/// </summary>
public static partial class WorkstationEndpoints
{
    private static void MapStrategyBuilderEvidenceEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderResearch), async (string definitionId, int? maxEvidenceAgeDays, HttpContext context) =>
        {
            if (context.RequestServices.GetService<StrategyBuilderEvidenceService>() is not { } service)
                return StrategyBuilderUnavailable(jsonOptions);
            if (maxEvidenceAgeDays is < 1 or > StrategyBuilderEvidenceService.MaxEvidenceAgeDaysLimit)
            {
                return StrategyBuilderProblem(
                    StatusCodes.Status400BadRequest,
                    $"The evidence age must be between 1 and {StrategyBuilderEvidenceService.MaxEvidenceAgeDaysLimit} days.");
            }

            var scope = ResolveDesignerScope(context);
            var file = await service.GetFileAsync(scope.TenantId!, scope.CompanyId!, definitionId, maxEvidenceAgeDays, context.RequestAborted).ConfigureAwait(false);
            return file is null
                ? StrategyBuilderProblem(StatusCodes.Status404NotFound, "The strategy definition was not found.")
                : Results.Json(file, StrategyBuilderJsonContext.Default.StrategyBuilderResearchFile);
        })
        .WithName("GetStrategyBuilderResearch").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .Produces<StrategyBuilderResearchFile>(200)
        .Produces(400)
        .Produces(404)
        .Produces(501);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderEvidenceById), async (string definitionId, string evidenceId, HttpContext context) =>
        {
            if (context.RequestServices.GetService<StrategyBuilderEvidenceService>() is not { } service)
                return StrategyBuilderUnavailable(jsonOptions);

            var scope = ResolveDesignerScope(context);
            var record = await service.GetEvidenceAsync(scope.TenantId!, scope.CompanyId!, definitionId, evidenceId, context.RequestAborted).ConfigureAwait(false);
            return record is null
                ? StrategyBuilderProblem(StatusCodes.Status404NotFound, "The evidence was not found.")
                : Results.Json(record, StrategyBuilderJsonContext.Default.StrategyBuilderEvidenceRecord);
        })
        .WithName("GetStrategyBuilderEvidence").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .Produces<StrategyBuilderEvidenceRecord>(200)
        .Produces(404)
        .Produces(501);

        group.MapPut(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderThesis), async (string definitionId, HttpContext context) =>
        {
            if (!HasPermission(context, UserPermission.ManageStrategies))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            var (thesis, problem) = await ReadStrategyBuilderBodyAsync(context, StrategyBuilderJsonContext.Default.StrategyBuilderThesis).ConfigureAwait(false);
            if (thesis is null)
                return problem!;
            if (context.RequestServices.GetService<StrategyBuilderEvidenceService>() is not { } service)
                return StrategyBuilderUnavailable(jsonOptions);
            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                return Results.Unauthorized();

            var scope = ResolveDesignerScope(context);
            return StrategyBuilderEvidenceResponse(await service
                .SaveThesisAsync(scope.TenantId!, scope.CompanyId!, actor, definitionId, thesis, context.RequestAborted).ConfigureAwait(false));
        })
        .WithName("SaveStrategyBuilderThesis").RequirePermission(UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<StrategyBuilderEvidenceResult>(200)
        .Produces<StrategyBuilderEvidenceResult>(400)
        .Produces(403)
        .Produces<StrategyBuilderEvidenceResult>(404)
        .Produces(501);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderEvidence), async (string definitionId, HttpContext context, CancellationToken ct) =>
        {
            if (!HasPermission(context, UserPermission.ManageStrategies))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            var (request, problem) = await ReadStrategyBuilderBodyAsync(context, StrategyBuilderJsonContext.Default.StrategyBuilderRecordEvidenceRequest).ConfigureAwait(false);
            if (request is null)
                return problem!;
            if (context.RequestServices.GetService<StrategyBuilderEvidenceService>() is not { } service)
                return StrategyBuilderUnavailable(jsonOptions);
            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                return Results.Unauthorized();

            var scope = ResolveDesignerScope(context);
            return StrategyBuilderEvidenceResponse(await service
                .RecordAsync(scope.TenantId!, scope.CompanyId!, actor, definitionId, request, ct).ConfigureAwait(false));
        })
        .WithName("RecordStrategyBuilderEvidence").RequirePermission(UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<StrategyBuilderEvidenceResult>(200)
        .Produces<StrategyBuilderEvidenceResult>(400)
        .Produces(403)
        .Produces<StrategyBuilderEvidenceResult>(404)
        .Produces<StrategyBuilderEvidenceResult>(409)
        .Produces(501);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderEvidenceReproduce), async (string definitionId, string evidenceId, HttpContext context, CancellationToken ct) =>
        {
            if (!HasPermission(context, UserPermission.ManageStrategies))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (context.RequestServices.GetService<StrategyBuilderEvidenceService>() is not { } service)
                return StrategyBuilderUnavailable(jsonOptions);
            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                return Results.Unauthorized();

            var scope = ResolveDesignerScope(context);
            return StrategyBuilderEvidenceResponse(await service
                .ReproduceAsync(scope.TenantId!, scope.CompanyId!, actor, definitionId, evidenceId, ct).ConfigureAwait(false));
        })
        .WithName("ReproduceStrategyBuilderEvidence").RequirePermission(UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<StrategyBuilderEvidenceResult>(200)
        .Produces<StrategyBuilderEvidenceResult>(400)
        .Produces(403)
        .Produces<StrategyBuilderEvidenceResult>(404)
        .Produces(501);
    }

    private static IResult StrategyBuilderEvidenceResponse(StrategyBuilderEvidenceResult result) =>
        Results.Json(
            result,
            StrategyBuilderJsonContext.Default.StrategyBuilderEvidenceResult,
            statusCode: result.Status switch
            {
                StrategyBuilderEvidenceStatus.Recorded => StatusCodes.Status200OK,
                StrategyBuilderEvidenceStatus.NotFound => StatusCodes.Status404NotFound,
                StrategyBuilderEvidenceStatus.RevisionConflict or StrategyBuilderEvidenceStatus.LimitReached => StatusCodes.Status409Conflict,
                _ => StatusCodes.Status400BadRequest
            });
}
