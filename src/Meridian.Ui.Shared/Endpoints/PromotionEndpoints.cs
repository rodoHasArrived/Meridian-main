using System.Text.Json;
using Meridian.Identity.Auth;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// REST endpoints for the Backtest → Paper → Live promotion workflow.
/// Enables operators to evaluate, approve, or reject strategy promotions
/// through the web dashboard.
/// </summary>
public static class PromotionEndpoints
{
    public static void MapPromotionEndpoints(this WebApplication app, JsonSerializerOptions jsonOptions)
    {
        var group = app.MapGroup("/api/promotion").WithTags("Promotion");

        group.MapGet("/evaluate/{runId}", async (string runId, HttpContext context) =>
        {
            if (TryAuthorizePromotionRead(context) is { } authorizationFailure)
                return authorizationFailure;

            var service = context.RequestServices.GetService<PromotionService>();
            if (service is null)
                return Results.Problem("Promotion service is not registered.", statusCode: StatusCodes.Status501NotImplemented);

            var result = await service.EvaluateAsync(
                    runId,
                    ResolveStrategyRunScope(context),
                    ct: context.RequestAborted)
                .ConfigureAwait(false);

            if (!result.Found)
                return Results.NotFound(result);

            return Results.Json(result, jsonOptions);
        })
        .WithName("EvaluatePromotion").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<PromotionEvaluationResult>(200)
        .Produces(401)
        .Produces(403)
        .Produces(404)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope();

        group.MapPost("/readiness", async (PromotionApprovalRequest request, HttpContext context) =>
        {
            if (TryAuthorizePromotionRead(context) is { } authorizationFailure)
                return authorizationFailure;

            var service = context.RequestServices.GetService<PromotionService>();
            if (service is null)
                return Results.Problem("Promotion service is not registered.", statusCode: StatusCodes.Status501NotImplemented);

            if (string.IsNullOrWhiteSpace(request.RunId))
                return Results.BadRequest(new { error = "Enter the run to check." });

            // A live target's checks disclose facts about the run's fund account (its broker
            // connection, its overrides, its paper review). Only someone who could make the
            // approval may read them, and nobody else is told that nothing would refuse it.
            var scope = ResolveStrategyRunScope(context);
            var authorityScope = await service.GetPromotionAuthorityScopeAsync(request.RunId, scope, context.RequestAborted)
                .ConfigureAwait(false);
            if (authorityScope.TargetsLive &&
                (!HasPromotionMutationPermission(context) || !IsHumanReviewer(context) ||
                 authorityScope.FundAccountId is not { } account ||
                 !await CanAuthorizeAccountAsync(context, account).ConfigureAwait(false)))
                return EndpointHelpers.Forbidden();

            // The approval records the authenticated actor, whatever the body says; check the same.
            var draft = EndpointAuthorization.TryResolveActor(context, out var actor)
                ? request with { ApprovedBy = actor }
                : request;
            var readiness = await service.PreviewApprovalAsync(
                    draft,
                    scope,
                    context.RequestAborted)
                .ConfigureAwait(false);

            return readiness.Found
                ? Results.Json(readiness, jsonOptions)
                : Results.Json(readiness, jsonOptions, statusCode: StatusCodes.Status404NotFound);
        })
        .WithName("PreviewPromotionApprovalReadiness")
        .DeclareNonMutating("Runs the approval checks over a draft and reports them; PreviewApprovalAsync reserves no decision, writes no audit entry and creates no run.")
        .RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<PromotionApprovalReadiness>(200)
        .Produces(400)
        .Produces(401)
        .Produces(403)
        .Produces<PromotionApprovalReadiness>(404)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapPost("/approve", async (PromotionApprovalRequest request, HttpContext context) =>
        {
            if (TryAuthorizePromotionMutation(context, jsonOptions) is { } authorizationFailure)
                return authorizationFailure;

            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                return Results.Unauthorized();

            var service = context.RequestServices.GetService<PromotionService>();
            if (service is null)
                return Results.Problem("Promotion service is not registered.", statusCode: StatusCodes.Status501NotImplemented);

            var normalizedRequest = request with { ApprovedBy = actor };
            var scope = ResolveStrategyRunScope(context);
            var authorityScope = await service.GetPromotionAuthorityScopeAsync(request.RunId, scope, context.RequestAborted)
                .ConfigureAwait(false);
            if (authorityScope.TargetsLive &&
                (!IsHumanReviewer(context) || authorityScope.FundAccountId is not { } account ||
                 !await CanAuthorizeAccountAsync(context, account).ConfigureAwait(false)))
                return EndpointHelpers.Forbidden();

            var result = await service.ApproveAsync(
                    normalizedRequest,
                    scope,
                    context.RequestAborted)
                .ConfigureAwait(false);

            return result.Success
                ? Results.Json(result, jsonOptions, statusCode: StatusCodes.Status201Created)
                : Results.Json(result, jsonOptions, statusCode: StatusCodes.Status400BadRequest);
        })
        .WithName("ApprovePromotion").RequirePermission(UserPermission.ManageStrategies)
        .Produces<PromotionDecisionResult>(201)
        .Produces<PromotionDecisionResult>(400)
        .Produces(401)
        .Produces<PromotionDecisionResult>(403)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapPost("/live-authorizations/{id}/revoke", async (
            string id, RevokeStrategyLiveAuthorizationRequest request, HttpContext context) =>
        {
            if (TryAuthorizePromotionMutation(context, jsonOptions) is { } failure)
                return failure;
            if (!IsHumanReviewer(context) || !EndpointAuthorization.TryResolveActor(context, out var actor))
                return EndpointHelpers.Forbidden();
            if (string.IsNullOrWhiteSpace(request.Reason))
                return Results.BadRequest(new { error = "Enter the reason for revocation." });

            var service = context.RequestServices.GetService<PromotionService>();
            if (service is null)
                return Results.Problem("Promotion service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            var scope = ResolveStrategyRunScope(context);
            var promotion = await service.FindLiveAuthorizationAsync(id, scope, context.RequestAborted).ConfigureAwait(false);
            if (promotion?.LiveAuthorization is not { } authorization)
                return Results.NotFound();
            if (!await CanAuthorizeAccountAsync(context, authorization.FundAccountId).ConfigureAwait(false))
                return EndpointHelpers.Forbidden();

            var receipt = await service.RevokeLiveAuthorizationAsync(promotion, actor, request.Reason, context.RequestAborted)
                .ConfigureAwait(false);
            return Results.Json(receipt, jsonOptions);
        })
        .WithName("RevokeStrategyLiveAuthorization").RequirePermission(UserPermission.ManageStrategies)
        .RequireWorkstationTenantCompanyScope()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<StrategyLiveAuthorizationRevocation>(200)
        .Produces(400)
        .Produces(403)
        .Produces(404);

        group.MapPost("/reject", async (PromotionRejectionRequest request, HttpContext context) =>
        {
            if (TryAuthorizePromotionMutation(context, jsonOptions) is { } authorizationFailure)
                return authorizationFailure;

            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                return Results.Unauthorized();

            var service = context.RequestServices.GetService<PromotionService>();
            if (service is null)
                return Results.Problem("Promotion service is not registered.", statusCode: StatusCodes.Status501NotImplemented);

            var normalizedRequest = request with { RejectedBy = actor };

            var result = await service.RejectAsync(
                    normalizedRequest,
                    ResolveStrategyRunScope(context),
                    context.RequestAborted)
                .ConfigureAwait(false);
            return Results.Json(result, jsonOptions);
        })
        .WithName("RejectPromotion").RequirePermission(UserPermission.ManageStrategies)
        .Produces<PromotionDecisionResult>(200)
        .Produces(401)
        .Produces<PromotionDecisionResult>(403)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapGet("/history", async (HttpContext context) =>
        {
            if (TryAuthorizePromotionRead(context) is { } authorizationFailure)
                return authorizationFailure;

            var service = context.RequestServices.GetService<PromotionService>();
            if (service is null)
                return Results.Problem("Promotion service is not registered.", statusCode: StatusCodes.Status501NotImplemented);

            var history = await service.GetPromotionHistoryAsync(
                    ResolveStrategyRunScope(context),
                    context.RequestAborted)
                .ConfigureAwait(false);
            return Results.Json(history, jsonOptions);
        })
        .WithName("GetPromotionHistory").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<IReadOnlyList<StrategyPromotionRecord>>(200)
        .Produces(401)
        .Produces(403)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope();

        group.MapGet("/runs/{runId}/walk-forward-reports", async (string runId, HttpContext context) =>
        {
            var reports = context.RequestServices.GetService<WalkForwardReportService>();
            if (reports is null)
                return Results.Problem("Walk-forward reports are not registered.", statusCode: StatusCodes.Status501NotImplemented);

            var list = await reports.ListAsync(runId, ResolveStrategyRunScope(context), context.RequestAborted).ConfigureAwait(false);
            return list is null
                ? Results.NotFound(new { error = $"Run '{runId}' was not found." })
                : Results.Json(list, jsonOptions);
        })
        .WithName("GetWalkForwardReports").RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .Produces<WalkForwardReportList>(200)
        .Produces(401)
        .Produces(403)
        .Produces(404)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope();

        group.MapPost("/runs/{runId}/walk-forward-reports", async (
            string runId,
            CreateWalkForwardReportRequest request,
            HttpContext context) =>
        {
            if (TryAuthorizePromotionMutation(context, jsonOptions) is { } authorizationFailure)
                return authorizationFailure;
            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                return Results.Unauthorized();

            var reports = context.RequestServices.GetService<WalkForwardReportService>();
            if (reports is null)
                return Results.Problem("Walk-forward reports are not registered.", statusCode: StatusCodes.Status501NotImplemented);

            var result = await reports.CreateAsync(
                    runId, request?.Windows, actor, ResolveStrategyRunScope(context), context.RequestAborted)
                .ConfigureAwait(false);
            return result switch
            {
                { Report: { } report } => Results.Json(report, jsonOptions, statusCode: StatusCodes.Status201Created),
                { Refusal: { } refusal } => Results.BadRequest(new { error = refusal }),
                _ => Results.NotFound(new { error = $"Run '{runId}' was not found." })
            };
        })
        .WithName("CreateWalkForwardReport").RequirePermission(UserPermission.ManageStrategies)
        .Produces<RetainedWalkForwardReport>(201)
        .Produces(400)
        .Produces(401)
        .Produces(403)
        .Produces(404)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);
        group.MapPost("/runs/{runId}/walk-forward-evidence", async (
            string runId,
            RecordWalkForwardEvidenceRequest request,
            HttpContext context) =>
        {
            if (TryAuthorizePromotionMutation(context, jsonOptions) is { } authorizationFailure)
                return authorizationFailure;

            var service = context.RequestServices.GetService<PromotionService>();
            if (service is null)
                return Results.Problem("Promotion service is not registered.", statusCode: StatusCodes.Status501NotImplemented);

            // The report was derived here from retained runs. Typed figures or a free-text pointer
            // to a report prove nothing about this run, so neither is accepted.
            if (string.IsNullOrWhiteSpace(request?.ReportId))
                return Results.BadRequest(new { error = "Walk-forward evidence requires the id of a retained walk-forward report." });

            var result = await service.RecordWalkForwardEvidenceAsync(
                    runId,
                    request.ReportId.Trim(),
                    ResolveStrategyRunScope(context),
                    context.RequestAborted)
                .ConfigureAwait(false);
            return result switch
            {
                { Evidence: { } evidence } => Results.Json(evidence, jsonOptions, statusCode: StatusCodes.Status201Created),
                { Refusal: { } refusal } => Results.BadRequest(new { error = refusal }),
                _ => Results.NotFound(new { error = $"Run '{runId}' was not found." })
            };
        })
        .WithName("RecordWalkForwardEvidence").RequirePermission(UserPermission.ManageStrategies)
        .Produces<StrategyRunWalkForwardEvidence>(201)
        .Produces(400)
        .Produces(401)
        .Produces(403)
        .Produces(404)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);
    }

    private static StrategyRunReadScope ResolveStrategyRunScope(HttpContext context)
    {
        var tenantContext = HttpContextWorkstationTenantContextAccessor.Resolve(context);
        return new StrategyRunReadScope(tenantContext.TenantId, tenantContext.CompanyId);
    }

    private static IResult? TryAuthorizePromotionRead(HttpContext context)
        => EndpointAuthorization.TryGetPermissions(context, out _)
            ? HasPromotionReadPermission(context)
                ? null
                : EndpointHelpers.Forbidden()
            : Results.Unauthorized();

    private static IResult? TryAuthorizePromotionMutation(HttpContext context, JsonSerializerOptions jsonOptions)
        => EndpointAuthorization.TryGetPermissions(context, out _)
            ? HasPromotionMutationPermission(context)
                ? null
                : Results.Json(new PromotionDecisionResult(false, null, null, "Forbidden."), jsonOptions, statusCode: StatusCodes.Status403Forbidden)
            : Results.Unauthorized();

    private static bool HasPromotionReadPermission(HttpContext context)
        => EndpointAuthorization.HasAnyPermission(
            context,
            UserPermission.ViewStrategies,
            UserPermission.ManageStrategies);

    private static bool HasPromotionMutationPermission(HttpContext context)
        => EndpointAuthorization.HasPermission(context, UserPermission.ManageStrategies);

    private static bool IsHumanReviewer(HttpContext context) =>
        EndpointAuthorization.DeriveActionOriginFromPrincipal(context) == OperationsActionOriginDto.HumanOperator;

    private static Task<bool> CanAuthorizeAccountAsync(HttpContext context, Guid account) =>
        EndpointAuthorization.HasScopedPermissionAsync(context, UserPermission.ExecuteTrades,
            AccessScopeKindDto.Account, account, context.RequestAborted);
}

public sealed record RevokeStrategyLiveAuthorizationRequest(string Reason);
