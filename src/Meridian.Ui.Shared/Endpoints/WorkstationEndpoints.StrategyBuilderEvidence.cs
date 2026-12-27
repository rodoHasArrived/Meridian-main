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
/// for a revision, re-runs of it, the readiness review, and the parameter sweeps kept for it. They record research and grant no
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

            var scope = ResolveStrategyRunReadScope(context);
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

            var scope = ResolveStrategyRunReadScope(context);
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

            var scope = ResolveStrategyRunReadScope(context);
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

            var scope = ResolveStrategyRunReadScope(context);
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

            var scope = ResolveStrategyRunReadScope(context);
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

        MapStrategyBuilderHistoryEndpoints(group, jsonOptions);
    }

    /// <summary>
    /// Counted research: the same backtest and sweep as the uncounted study routes, run against a
    /// saved definition so the distinct variants tried are tallied. The tally is the only thing
    /// written; no result is stored and no authority to trade is granted.
    /// </summary>
    private static void MapStrategyBuilderTrialEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderTrials), async (string definitionId, HttpContext context) =>
        {
            if (context.RequestServices.GetService<StrategyBuilderTrialService>() is not { } service)
                return StrategyBuilderUnavailable(jsonOptions);

            var scope = ResolveStrategyRunReadScope(context);
            var summary = await service.GetAsync(scope.TenantId!, scope.CompanyId!, definitionId, context.RequestAborted).ConfigureAwait(false);
            return summary is null
                ? StrategyBuilderProblem(StatusCodes.Status404NotFound, "The strategy definition was not found.")
                : Results.Json(summary, StrategyBuilderJsonContext.Default.StrategyBuilderTrialSummary);
        })
        .WithName("GetStrategyBuilderTrials").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .Produces<StrategyBuilderTrialSummary>(200)
        .Produces(404)
        .Produces(501);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderTrialBacktest), async (string definitionId, HttpContext context, CancellationToken ct) =>
        {
            if (!HasPermission(context, UserPermission.ManageStrategies))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            var (request, problem) = await ReadStrategyBuilderBodyAsync(context, StrategyBuilderJsonContext.Default.StrategyBuilderBacktestRequest).ConfigureAwait(false);
            if (request is null)
                return problem!;
            if (context.RequestServices.GetService<StrategyBuilderTrialService>() is not { } service)
                return StrategyBuilderUnavailable(jsonOptions);

            var scope = ResolveStrategyRunReadScope(context);
            var response = await service.BacktestAsync(scope.TenantId!, scope.CompanyId!, definitionId, request, ct).ConfigureAwait(false);
            return response is null
                ? StrategyBuilderProblem(StatusCodes.Status404NotFound, "The strategy definition was not found. Save it before running counted research.")
                : Results.Json(
                    response,
                    StrategyBuilderJsonContext.Default.StrategyBuilderBacktestResponse,
                    statusCode: response.Summary is null ? StatusCodes.Status400BadRequest : StatusCodes.Status200OK);
        })
        .WithName("RunStrategyBuilderCountedBacktest").RequirePermission(UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<StrategyBuilderBacktestResponse>(200)
        .Produces<StrategyBuilderBacktestResponse>(400)
        .Produces(403)
        .Produces(404)
        .Produces(501);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderTrialSweep), async (string definitionId, HttpContext context, CancellationToken ct) =>
        {
            if (!HasPermission(context, UserPermission.ManageStrategies))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            var (request, problem) = await ReadStrategyBuilderBodyAsync(context, StrategyBuilderJsonContext.Default.StrategyBuilderSweepRequest).ConfigureAwait(false);
            if (request is null)
                return problem!;
            if (context.RequestServices.GetService<StrategyBuilderTrialService>() is not { } service)
                return StrategyBuilderUnavailable(jsonOptions);

            var scope = ResolveStrategyRunReadScope(context);
            var response = await service.SweepAsync(scope.TenantId!, scope.CompanyId!, definitionId, request, ct).ConfigureAwait(false);
            return response is null
                ? StrategyBuilderProblem(StatusCodes.Status404NotFound, "The strategy definition was not found. Save it before running counted research.")
                : Results.Json(
                    response,
                    StrategyBuilderJsonContext.Default.StrategyBuilderSweepResponse,
                    statusCode: response.Runs is null ? StatusCodes.Status400BadRequest : StatusCodes.Status200OK);
        })
        .WithName("RunStrategyBuilderCountedSweep").RequirePermission(UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<StrategyBuilderSweepResponse>(200)
        .Produces<StrategyBuilderSweepResponse>(400)
        .Produces(403)
        .Produces(404)
        .Produces(501);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderSweepExperiments), async (string definitionId, HttpContext context) =>
        {
            if (context.RequestServices.GetService<StrategyBuilderTrialService>() is not { RetainsExperiments: true } service)
                return StrategyBuilderUnavailable(jsonOptions);

            var scope = ResolveStrategyRunReadScope(context);
            var list = await service.ListExperimentsAsync(scope.TenantId!, scope.CompanyId!, definitionId, context.RequestAborted).ConfigureAwait(false);
            return list is null
                ? StrategyBuilderProblem(StatusCodes.Status404NotFound, "The strategy definition was not found.")
                : Results.Json(list, StrategyBuilderJsonContext.Default.StrategyBuilderSweepExperimentList);
        })
        .WithName("GetStrategyBuilderSweepExperiments").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .Produces<StrategyBuilderSweepExperimentList>(200)
        .Produces(404)
        .Produces(501);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderSweepExperimentById), async (string definitionId, string experimentId, HttpContext context) =>
        {
            if (context.RequestServices.GetService<StrategyBuilderTrialService>() is not { RetainsExperiments: true } service)
                return StrategyBuilderUnavailable(jsonOptions);

            var scope = ResolveStrategyRunReadScope(context);
            var experiment = await service.GetExperimentAsync(scope.TenantId!, scope.CompanyId!, definitionId, experimentId, context.RequestAborted).ConfigureAwait(false);
            return experiment is null
                ? StrategyBuilderProblem(StatusCodes.Status404NotFound, "The sweep experiment was not found.")
                : Results.Json(experiment, StrategyBuilderJsonContext.Default.StrategyBuilderSweepExperiment);
        })
        .WithName("GetStrategyBuilderSweepExperiment").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .Produces<StrategyBuilderSweepExperiment>(200)
        .Produces(404)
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
