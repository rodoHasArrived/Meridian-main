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
/// Deployment draft routes: a proposed deployment of one retained run and how it reads against
/// that run. No route here approves, promotes, authorizes, reserves or sends anything.
/// </summary>
public static partial class WorkstationEndpoints
{
    private static void MapDeploymentDraftEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapGet(WorkstationSubroute(UiApiRoutes.DeploymentDrafts), async (HttpContext context) =>
        {
            if (context.RequestServices.GetService<StrategyDeploymentDraftService>() is not { } service)
                return DeploymentDraftUnavailable();
            var list = await service.ListAsync(ResolveStrategyRunReadScope(context), context.RequestAborted).ConfigureAwait(false);
            return Results.Json(list, jsonOptions);
        })
        .WithName("ListDeploymentDrafts")
        .Produces<StrategyDeploymentDraftListDto>(200)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope()
        .RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies);

        group.MapGet(WorkstationSubroute(UiApiRoutes.DeploymentDraftById), async (string draftId, HttpContext context) =>
        {
            if (context.RequestServices.GetService<StrategyDeploymentDraftService>() is not { } service)
                return DeploymentDraftUnavailable();
            var draft = await service.GetAsync(draftId, ResolveStrategyRunReadScope(context), context.RequestAborted).ConfigureAwait(false);
            return draft is null ? Results.NotFound() : Results.Json(draft, jsonOptions);
        })
        .WithName("GetDeploymentDraft")
        .Produces<StrategyDeploymentDraftDto>(200)
        .Produces(404)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope()
        .RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies);

        // The wording a run's promotion cited, and the drafts written from the run. Read-only.
        group.MapGet(WorkstationSubroute(UiApiRoutes.RunsDeploymentDrafts), async (string runId, HttpContext context) =>
        {
            if (context.RequestServices.GetService<StrategyDeploymentDraftService>() is not { } service)
                return DeploymentDraftUnavailable();
            var drafts = await service.GetForRunAsync(runId, ResolveStrategyRunReadScope(context), context.RequestAborted).ConfigureAwait(false);
            return drafts is null ? Results.NotFound() : Results.Json(drafts, jsonOptions);
        })
        .WithName("GetRunDeploymentDrafts")
        .Produces<StrategyRunDeploymentDraftsDto>(200)
        .Produces(404)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope()
        .RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies);

        MapDeploymentDraftCommand<CreateStrategyDeploymentDraftRequest>(
            group, jsonOptions, UiApiRoutes.DeploymentDrafts, "CreateDeploymentDraft",
            static (service, _, request, scope, actor, ct) => service.CreateAsync(request, scope, actor, ct));

        MapDeploymentDraftCommand<ReviseStrategyDeploymentDraftRequest>(
            group, jsonOptions, UiApiRoutes.DeploymentDraftRevisions, "ReviseDeploymentDraft",
            static (service, draftId, request, scope, actor, ct) => service.ReviseAsync(draftId!, request, scope, actor, ct));

        MapDeploymentDraftCommand<WithdrawStrategyDeploymentDraftRequest>(
            group, jsonOptions, UiApiRoutes.DeploymentDraftWithdrawals, "WithdrawDeploymentDraft",
            static (service, draftId, request, scope, actor, ct) => service.WithdrawAsync(draftId!, request, scope, actor, ct));
    }

    private static void MapDeploymentDraftCommand<TRequest>(
        RouteGroupBuilder group,
        JsonSerializerOptions jsonOptions,
        string route,
        string name,
        Func<StrategyDeploymentDraftService, string?, TRequest, StrategyRunReadScope, string, CancellationToken, Task<StrategyDeploymentDraftResult>> command)
        where TRequest : class
    {
        group.MapPost(WorkstationSubroute(route), async (TRequest? request, HttpContext context) =>
        {
            if (context.RequestServices.GetService<StrategyDeploymentDraftService>() is not { } service)
                return DeploymentDraftUnavailable();
            if (request is null)
                return Results.BadRequest(new { error = "A request body is required." });
            // The record names who wrote it, so an unnamed caller records nothing.
            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                return Results.Unauthorized();

            var draftId = context.Request.RouteValues["draftId"]?.ToString();
            var result = await command(service, draftId, request, ResolveStrategyRunReadScope(context), actor, context.RequestAborted)
                .ConfigureAwait(false);
            return result.Outcome switch
            {
                StrategyDeploymentDraftOutcome.Ok => Results.Json(result.Draft, jsonOptions),
                StrategyDeploymentDraftOutcome.NotFound => Results.NotFound(),
                StrategyDeploymentDraftOutcome.Conflict => Results.Json(
                    new { error = result.Errors.FirstOrDefault(), errors = result.Errors }, jsonOptions, statusCode: StatusCodes.Status409Conflict),
                _ => Results.Json(
                    new { error = result.Errors.FirstOrDefault(), errors = result.Errors }, jsonOptions, statusCode: StatusCodes.Status400BadRequest)
            };
        })
        .WithName(name)
        .Produces<StrategyDeploymentDraftDto>(200)
        .Produces(400)
        .Produces(401)
        .Produces(404)
        .Produces(409)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope()
        .RequirePermission(UserPermission.ManageStrategies)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);
    }

    private static IResult DeploymentDraftUnavailable() =>
        Results.Problem("Deployment draft services are not registered.", statusCode: StatusCodes.Status501NotImplemented);
}
