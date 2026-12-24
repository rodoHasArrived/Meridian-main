using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;
using Meridian.Ui.Shared.Workflows;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// The signed-in operator's saved worklists. Definitions are personal (only their owner can read or
/// change them). Applying one builds the same permission- and account-filtered inbox as
/// <c>GET /api/workstation/operator/inbox</c> and then narrows it, so a worklist can never show an
/// item the inbox would withhold, and it never changes the state of a work item.
/// </summary>
public static partial class WorkstationEndpoints
{
    private static readonly UserPermission[] OperatorWorklistInboxPermissions =
    [
        UserPermission.ViewTrades, UserPermission.ViewStrategies, UserPermission.ManageStrategies,
        UserPermission.ViewDirectLending, UserPermission.ManageDirectLending, UserPermission.ViewSecurityMaster,
        UserPermission.ModifySecurityMaster, UserPermission.AdminMaintenance
    ];

    private static void MapOperatorWorklistEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationOperatorWorklists), async (HttpContext context) =>
        {
            if (!TryResolveWorklistStore(context, out var store, out var operatorKey, out var refusal))
                return refusal;

            var own = await store.ListAsync(operatorKey, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(
                new OperatorWorklistCatalogDto([.. OperatorWorklistEvaluator.BuiltIns, .. own], OperatorWorklistEvaluator.Options),
                jsonOptions);
        })
        .WithName("GetWorkstationOperatorWorklists").RequireAuthenticatedSessionOrScopedLocalOperatorRead()
        .Produces<OperatorWorklistCatalogDto>(200)
        .Produces(401)
        .Produces(501);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationOperatorWorklists), async (OperatorWorklistSaveRequest request, HttpContext context) =>
        {
            if (!TryResolveWorklistStore(context, out var store, out var operatorKey, out var refusal))
                return refusal;

            return await RunWorklistCommandAsync(async () =>
            {
                var created = await store.CreateAsync(operatorKey, request, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(created, jsonOptions, statusCode: StatusCodes.Status201Created);
            }, jsonOptions).ConfigureAwait(false);
        })
        .WithName("CreateWorkstationOperatorWorklist").RequireAuthenticatedSession()
        .Produces<OperatorWorklistDto>(201)
        .Produces<OperatorWorklistProblemDto>(400)
        .Produces(401)
        .Produces<OperatorWorklistProblemDto>(409)
        .Produces(501);

        group.MapPut(WorkstationSubroute(UiApiRoutes.WorkstationOperatorWorklistById), async (string worklistId, OperatorWorklistSaveRequest request, HttpContext context) =>
        {
            if (!TryResolveWorklistStore(context, out var store, out var operatorKey, out var refusal))
                return refusal;

            return await RunWorklistCommandAsync(async () =>
            {
                var revised = await store.UpdateAsync(operatorKey, worklistId, request, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(revised, jsonOptions);
            }, jsonOptions).ConfigureAwait(false);
        })
        .WithName("UpdateWorkstationOperatorWorklist").RequireAuthenticatedSession()
        .Produces<OperatorWorklistDto>(200)
        .Produces<OperatorWorklistProblemDto>(400)
        .Produces(401)
        .Produces<OperatorWorklistProblemDto>(404)
        .Produces<OperatorWorklistProblemDto>(409)
        .Produces(501);

        group.MapDelete(WorkstationSubroute(UiApiRoutes.WorkstationOperatorWorklistById), async (string worklistId, long? expectedRevision, HttpContext context) =>
        {
            if (!TryResolveWorklistStore(context, out var store, out var operatorKey, out var refusal))
                return refusal;

            if (expectedRevision is not { } revision)
            {
                return Results.Json(new OperatorWorklistProblemDto("revision_required", "Name the revision you are deleting (expectedRevision)."),
                    jsonOptions, statusCode: StatusCodes.Status400BadRequest);
            }

            return await RunWorklistCommandAsync(async () =>
            {
                await store.DeleteAsync(operatorKey, worklistId, revision, context.RequestAborted).ConfigureAwait(false);
                return Results.NoContent();
            }, jsonOptions).ConfigureAwait(false);
        })
        .WithName("DeleteWorkstationOperatorWorklist").RequireAuthenticatedSession()
        .Produces(204)
        .Produces<OperatorWorklistProblemDto>(400)
        .Produces(401)
        .Produces<OperatorWorklistProblemDto>(404)
        .Produces<OperatorWorklistProblemDto>(409)
        .Produces(501);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationOperatorWorklistPreview), async (Guid? fundAccountId, OperatorWorklistPreviewRequest request, HttpContext context) =>
        {
            if (ResolveOperatorPreferenceKey(context) is null)
                return Results.Unauthorized();
            if (!await CanReadInboxAccountAsync(fundAccountId, context).ConfigureAwait(false))
                return EndpointHelpers.Forbidden();

            return await RunWorklistCommandAsync(async () =>
            {
                var criteria = OperatorWorklistEvaluator.Normalize(request?.Criteria);
                var inbox = await BuildOperatorInboxAsync(fundAccountId, context).ConfigureAwait(false);
                return Results.Json(OperatorWorklistEvaluator.Evaluate(inbox, criteria), jsonOptions);
            }, jsonOptions).ConfigureAwait(false);
        })
        .WithName("PreviewWorkstationOperatorWorklist").RequireAnyPermission(OperatorWorklistInboxPermissions)
        .Produces<OperatorWorklistResultDto>(200)
        .Produces<OperatorWorklistProblemDto>(400)
        .Produces(401)
        .Produces(403)
        .RequireWorkstationTenantCompanyScope();

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationOperatorWorklistItems), async (string worklistId, Guid? fundAccountId, HttpContext context) =>
        {
            if (!await CanReadInboxAccountAsync(fundAccountId, context).ConfigureAwait(false))
                return EndpointHelpers.Forbidden();

            var worklist = OperatorWorklistEvaluator.BuiltIns.FirstOrDefault(item => string.Equals(item.WorklistId, worklistId, StringComparison.Ordinal));
            if (worklist is null)
            {
                if (!TryResolveWorklistStore(context, out var store, out var operatorKey, out var refusal))
                    return refusal;

                worklist = await store.GetAsync(operatorKey, worklistId, context.RequestAborted).ConfigureAwait(false);
                if (worklist is null)
                {
                    return Results.Json(new OperatorWorklistProblemDto("not_found", "This worklist no longer exists."),
                        jsonOptions, statusCode: StatusCodes.Status404NotFound);
                }
            }

            var inbox = await BuildOperatorInboxAsync(fundAccountId, context).ConfigureAwait(false);
            return Results.Json(OperatorWorklistEvaluator.Evaluate(inbox, worklist.Criteria, worklist: worklist), jsonOptions);
        })
        .WithName("GetWorkstationOperatorWorklistItems").RequireAnyPermission(OperatorWorklistInboxPermissions)
        .Produces<OperatorWorklistResultDto>(200)
        .Produces(401)
        .Produces(403)
        .Produces<OperatorWorklistProblemDto>(404)
        .RequireWorkstationTenantCompanyScope();
    }

    private static bool TryResolveWorklistStore(
        HttpContext context,
        out IOperatorWorklistStore store,
        out string operatorKey,
        out IResult refusal)
    {
        store = null!;
        operatorKey = string.Empty;
        refusal = Results.Empty;

        var resolved = context.RequestServices.GetService<IOperatorWorklistStore>();
        if (resolved is null)
        {
            refusal = Results.Problem("Operator worklists are not registered.", statusCode: StatusCodes.Status501NotImplemented);
            return false;
        }

        var key = ResolveOperatorPreferenceKey(context);
        if (key is null)
        {
            refusal = Results.Unauthorized();
            return false;
        }

        store = resolved;
        operatorKey = key;
        return true;
    }

    private static async Task<IResult> RunWorklistCommandAsync(Func<Task<IResult>> command, JsonSerializerOptions jsonOptions)
    {
        try
        {
            return await command().ConfigureAwait(false);
        }
        catch (OperatorWorklistException ex)
        {
            return Results.Json(new OperatorWorklistProblemDto(ex.Code, ex.Message, ex.CurrentRevision), jsonOptions, statusCode: ex.StatusCode);
        }
    }
}
