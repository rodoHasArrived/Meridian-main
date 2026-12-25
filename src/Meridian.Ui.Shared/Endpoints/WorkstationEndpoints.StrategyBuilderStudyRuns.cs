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
/// Background walk-forward studies: start one, leave, return to its progress or result, cancel it.
/// Every route answers for the caller's own tenant and company; anyone else's study is not found.
/// </summary>
public static partial class WorkstationEndpoints
{
    private const string StudyRunNotFound = "The background study was not found.";

    private static void MapStrategyBuilderStudyRunEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderStudyRuns), async (HttpContext context) =>
        {
            if (context.RequestServices.GetService<StrategyBuilderStudyRunService>() is not { } service)
                return StrategyBuilderUnavailable(jsonOptions);
            var scope = ResolveStrategyRunReadScope(context);
            return Results.Json(
                await service.ListAsync(scope.TenantId!, scope.CompanyId!, context.RequestAborted).ConfigureAwait(false),
                StrategyBuilderJsonContext.Default.StrategyBuilderStudyRunList);
        })
        .WithName("GetStrategyBuilderStudyRuns").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .Produces<StrategyBuilderStudyRunList>(200)
        .Produces(501);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderStudyRuns), async (HttpContext context, CancellationToken ct) =>
        {
            if (!HasPermission(context, UserPermission.ManageStrategies))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            var (start, problem) = await ReadStrategyBuilderBodyAsync(context, StrategyBuilderJsonContext.Default.StrategyBuilderStudyRunStart).ConfigureAwait(false);
            if (start is null)
                return problem!;
            if (start.SubmissionId == Guid.Empty || start.Request is null)
                return StrategyBuilderProblem(StatusCodes.Status400BadRequest, "A submission identifier and a walk-forward study are required.");
            if (context.RequestServices.GetService<StrategyBuilderStudyRunService>() is not { } service)
                return StrategyBuilderUnavailable(jsonOptions);
            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                return Results.Unauthorized();

            var scope = ResolveStrategyRunReadScope(context);
            var submission = await service
                .SubmitAsync(scope.TenantId!, scope.CompanyId!, actor, start.SubmissionId, start.Request, ct).ConfigureAwait(false);
            return submission.Status switch
            {
                StrategyBuilderStudyRunSubmitStatus.Accepted => Results.Json(
                    submission.Run!, StrategyBuilderJsonContext.Default.StrategyBuilderStudyRunSummary, statusCode: StatusCodes.Status202Accepted),
                StrategyBuilderStudyRunSubmitStatus.Refused => Results.Json(
                    submission.Refusal!, StrategyBuilderJsonContext.Default.StrategyBuilderWalkForwardResponse, statusCode: StatusCodes.Status400BadRequest),
                StrategyBuilderStudyRunSubmitStatus.QueueFull => StrategyBuilderProblem(
                    StatusCodes.Status409Conflict,
                    $"Your company already has {StrategyBuilderStudyRunService.MaxOutstanding} background studies waiting or running. Wait for one to finish, or cancel one."),
                StrategyBuilderStudyRunSubmitStatus.Conflict => StrategyBuilderProblem(
                    StatusCodes.Status409Conflict, "This submission identifier already belongs to a different study. Start the study again."),
                _ => StudyRunsNotAccepted()
            };
        })
        .WithName("StartStrategyBuilderStudyRun").RequirePermission(UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<StrategyBuilderStudyRunSummary>(202)
        .Produces<StrategyBuilderWalkForwardResponse>(400)
        .Produces(403)
        .Produces(409)
        .Produces(501)
        .Produces(503);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderStudyRunById), async (string runId, HttpContext context) =>
        {
            if (context.RequestServices.GetService<StrategyBuilderStudyRunService>() is not { } service)
                return StrategyBuilderUnavailable(jsonOptions);
            var scope = ResolveStrategyRunReadScope(context);
            var (detail, unreadable) = await service.GetAsync(scope.TenantId!, scope.CompanyId!, runId, context.RequestAborted).ConfigureAwait(false);
            return detail is null
                ? StudyRunMissing(unreadable)
                : Results.Json(detail, StrategyBuilderJsonContext.Default.StrategyBuilderStudyRunDetail);
        })
        .WithName("GetStrategyBuilderStudyRun").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .Produces<StrategyBuilderStudyRunDetail>(200)
        .Produces(404)
        .Produces(500)
        .Produces(501);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderStudyRunResult), async (string runId, HttpContext context) =>
        {
            if (context.RequestServices.GetService<StrategyBuilderStudyRunService>() is not { } service)
                return StrategyBuilderUnavailable(jsonOptions);
            var scope = ResolveStrategyRunReadScope(context);
            var (status, result, unreadable) = await service
                .ReadResultAsync(scope.TenantId!, scope.CompanyId!, runId, context.RequestAborted).ConfigureAwait(false);
            return (status, result) switch
            {
                (null, _) => StudyRunMissing(unreadable),
                (_, not null) => Results.Bytes(result, "application/json"),
                (StrategyBuilderStudyRunStatus.Completed, _) => StrategyBuilderProblem(
                    StatusCodes.Status500InternalServerError, "The stored result is missing or does not match what was saved, so it is not shown. Run the study again."),
                _ => StrategyBuilderProblem(StatusCodes.Status409Conflict, $"This study has no result. Its state is {status}.")
            };
        })
        .WithName("GetStrategyBuilderStudyRunResult").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .Produces<StrategyBuilderWalkForwardResponse>(200)
        .Produces(404)
        .Produces(409)
        .Produces(500)
        .Produces(501);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationStrategyBuilderStudyRunCancel), async (string runId, HttpContext context, CancellationToken ct) =>
        {
            if (!HasPermission(context, UserPermission.ManageStrategies))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (context.RequestServices.GetService<StrategyBuilderStudyRunService>() is not { } service)
                return StrategyBuilderUnavailable(jsonOptions);
            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                return Results.Unauthorized();

            var scope = ResolveStrategyRunReadScope(context);
            var (accepting, run) = await service.CancelAsync(scope.TenantId!, scope.CompanyId!, actor, runId, ct).ConfigureAwait(false);
            if (!accepting)
                return StudyRunsNotAccepted();
            return run is null
                ? StudyRunMissing(unreadable: false)
                : Results.Json(run, StrategyBuilderJsonContext.Default.StrategyBuilderStudyRunSummary);
        })
        .WithName("CancelStrategyBuilderStudyRun").RequirePermission(UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<StrategyBuilderStudyRunSummary>(200)
        .Produces(403)
        .Produces(404)
        .Produces(501)
        .Produces(503);
    }

    private static IResult StudyRunMissing(bool unreadable) => unreadable
        ? StrategyBuilderProblem(StatusCodes.Status500InternalServerError, "The record of this background study could not be read.")
        : StrategyBuilderProblem(StatusCodes.Status404NotFound, StudyRunNotFound);

    private static IResult StudyRunsNotAccepted() => StrategyBuilderProblem(
        StatusCodes.Status503ServiceUnavailable,
        "This host is not running background studies right now. It may still be starting, or another Meridian host that uses the same data is running them.");
}
