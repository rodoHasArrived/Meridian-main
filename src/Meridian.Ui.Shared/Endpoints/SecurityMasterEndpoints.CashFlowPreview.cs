using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.SecurityMaster;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class SecurityMasterEndpoints
{
    private static void MapContractualCashFlowPreview(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapContractualCashFlowRuns(UiApiRoutes.SecurityMasterCashFlowProjectionRuns, ContractualCashFlowSubjectKinds.Security,
            UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster, jsonOptions);
        group.MapGet(UiApiRoutes.SecurityMasterCashFlowProjectionRuns, (Guid subjectId, HttpContext context)
                => ContractualCashFlowRunEndpoints.ListRunsAsync(context, ContractualCashFlowSubjectKinds.Security, subjectId, jsonOptions))
            .WithContractualCashFlowRunListMetadata(ContractualCashFlowSubjectKinds.Security, UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster);
        group.MapPost(UiApiRoutes.SecurityMasterCashFlowProjectionPreview, async (
            Guid securityId, ContractualCashFlowRequest? request,
            [FromServices] IContractualCashFlowPreviewService service, CancellationToken ct) =>
        {
            if (request is null)
                return Results.BadRequest("A projection request is required.");
            try
            {
                var result = await service.PreviewSecurityAsync(securityId, request, ct).ConfigureAwait(false);
                return result is null ? Results.NotFound() : Results.Json(result, jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["projection"] = [ex.Message] });
            }
        })
        .WithName("PreviewContractualSecurityCashFlows")
        .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .Produces<ContractualCashFlowResult>().Produces(StatusCodes.Status400BadRequest).Produces(StatusCodes.Status404NotFound);

        // Governed exercise-notice evidence: record (write-once), decide (once, by another actor), list.
        group.MapGet(UiApiRoutes.SecurityMasterExerciseNotices, async (Guid securityId, HttpContext context, CancellationToken ct) =>
        {
            var store = context.RequestServices.GetService<IBondExerciseNoticeStore>();
            if (store is null)
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            if (await context.RequestServices.GetRequiredService<ISecurityMasterQueryService>().GetByIdAsync(securityId, ct).ConfigureAwait(false) is null)
                return Results.NotFound();
            try
            { return Results.Json(await store.ListAsync(securityId, ct).ConfigureAwait(false), jsonOptions); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
            {
                // A partial list could hide the notice that decides an exercise, so the read is refused whole.
                return Results.Problem("A retained exercise notice for this security could not be read. Repair or restore the notice records before relying on this list.", statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        })
        .WithName("ListBondExerciseNotices")
        .RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster)
        .Produces<IReadOnlyList<BondExerciseNoticeDto>>().Produces(StatusCodes.Status404NotFound).Produces(StatusCodes.Status503ServiceUnavailable);

        group.MapPost(UiApiRoutes.SecurityMasterExerciseNotices, async (Guid securityId, RecordBondExerciseNoticeRequest? request, HttpContext context, CancellationToken ct) =>
        {
            if (request is null)
                return Results.BadRequest("An exercise notice is required.");
            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                return Results.Unauthorized();
            var store = context.RequestServices.GetService<IBondExerciseNoticeStore>();
            if (store is null)
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            if (await context.RequestServices.GetRequiredService<ISecurityMasterQueryService>().GetByIdAsync(securityId, ct).ConfigureAwait(false) is null)
                return Results.NotFound();
            var notice = new BondExerciseNoticeDto(request.NoticeId, securityId, request.StreamId, request.Side, request.NoticeDate, request.ExerciseDate,
                request.Price, request.Amount, request.SourceDocumentSha256, request.ReceivedDate, request.SourceReference, actor,
                context.RequestServices.GetService<TimeProvider>()?.GetUtcNow() ?? DateTimeOffset.UtcNow);
            try
            { return Results.Json(await store.RecordAsync(notice, ct).ConfigureAwait(false), jsonOptions); }
            catch (ArgumentException ex) { return Results.ValidationProblem(new Dictionary<string, string[]> { ["notice"] = [EndpointHelpers.RefusalDetail(ex)] }); }
            catch (InvalidOperationException) { return Results.Conflict(new { code = "ExerciseNoticeIdentityConflict", error = "Notice identity is already bound to different evidence." }); }
        })
        .WithName("RecordBondExerciseNotice")
        .RequirePermission(UserPermission.ModifySecurityMaster)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        group.MapPost(UiApiRoutes.SecurityMasterExerciseNoticeDecision, async (Guid securityId, Guid noticeId, ExerciseNoticeDecisionRequest? request, HttpContext context, CancellationToken ct) =>
        {
            if (request is null)
                return Results.BadRequest("A decision is required.");
            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                return Results.Unauthorized();
            var store = context.RequestServices.GetService<IBondExerciseNoticeStore>();
            if (store is null)
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            try
            { return Results.Json(await store.DecideAsync(securityId, noticeId, request.Approve, actor, request.Reason, ct).ConfigureAwait(false), jsonOptions); }
            catch (ArgumentException ex) { return Results.ValidationProblem(new Dictionary<string, string[]> { ["decision"] = [EndpointHelpers.RefusalDetail(ex)] }); }
            catch (InvalidOperationException ex) { return Results.Conflict(new { code = "ExerciseNoticeDecisionRefused", error = EndpointHelpers.RefusalDetail(ex) }); }
        })
        .WithName("DecideBondExerciseNotice")
        .RequirePermission(UserPermission.ModifySecurityMaster)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);
    }
    // ── Cash Flow Source Assignments ─────────────────────────────────────────

    private static void MapCashFlowEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapGet(UiApiRoutes.SecurityMasterCashFlowSource, async (
            Guid securityId,
            [FromServices] ISecurityMasterCashFlowService cashFlowService,
            CancellationToken ct) =>
        {
            var source = await cashFlowService
                .GetCashFlowSourceAsync(securityId, ct).ConfigureAwait(false);
            return source is null ? Results.NotFound() : Results.Json(source, jsonOptions);
        })
        .WithName("GetSecurityMasterCashFlowSource")
        .Produces<SecurityCashFlowSourceDto>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status404NotFound);

        group.MapPut(UiApiRoutes.SecurityMasterCashFlowSource, async (
            Guid securityId,
            UpsertCashFlowSourceRequest? request,
            HttpContext context,
            [FromServices] ISecurityMasterCashFlowService cashFlowService,
            CancellationToken ct) =>
        {
            if (request is null || request.SecurityId != securityId)
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["securityId"] = ["Request SecurityId must match the route parameter."]
                });

            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
                return Results.Unauthorized();

            // The stored recorder is the session's identity; the confirmer stays the one the caller names.
            var stored = await cashFlowService.UpsertCashFlowSourceAsync(request with { Actor = actor }, ct).ConfigureAwait(false);
            return stored
                ? Results.NoContent()
                : Results.Problem(
                    statusCode: StatusCodes.Status409Conflict,
                    title: "ClientCashFlowSourceInForce",
                    detail: "A client-provided cash flow source is in force for this security, so nothing was changed. "
                        + "Confirm the client source is no longer valid, then repeat the request with force set to true.");
        })
        .WithName("UpsertSecurityMasterCashFlowSource")
        .Accepts<UpsertCashFlowSourceRequest>("application/json")
        .Produces(StatusCodes.Status204NoContent)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status429TooManyRequests)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
        .AddEndpointFilter(RequireModifySecurityMasterPermission);

        group.MapGet(UiApiRoutes.SecurityMasterCashFlowProjections, async (
            Guid securityId,
            string? scenario,
            [FromServices] ISecurityMasterCashFlowService cashFlowService,
            CancellationToken ct) =>
        {
            var parsed = StructuredCashFlowScenario.Base;
            // Minimal API scalar binding joins repeated query values with a comma.
            if (scenario is not null && !StructuredCashFlowScenarios.TryParse(scenario, out parsed))
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["scenario"] = [$"Supply one supported scenario: {string.Join(", ", Enum.GetNames<StructuredCashFlowScenario>())}."]
                });
            }

            var projection = await cashFlowService
                .GetProjectionAsync(securityId, parsed, ct).ConfigureAwait(false);
            return projection is null ? Results.NotFound() : Results.Json(projection, jsonOptions);
        })
        .WithName("GetSecurityMasterCashFlowProjections")
        .Produces<StructuredCashFlowProjectionDto>(StatusCodes.Status200OK)
        .ProducesValidationProblem()
        .Produces(StatusCodes.Status404NotFound);
    }

}
