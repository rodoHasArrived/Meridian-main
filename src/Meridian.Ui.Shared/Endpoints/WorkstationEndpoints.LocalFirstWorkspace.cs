using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Shared.Workflows;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Local-first workstation seams: which installation answered (so a client can bind its personal
/// workspace to one host and notice a different one), and the operator's personal workspace items,
/// exchanged by host-assigned revision with conflicts refused rather than overwritten. Personal
/// workspace items are presentation context only; nothing here reads or writes financial state.
/// </summary>
public static partial class WorkstationEndpoints
{
    private static void MapLocalFirstWorkspaceEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationHostIdentity), async (HttpContext context) =>
        {
            var identity = context.RequestServices.GetService<IInstallationIdentityProvider>();
            if (identity is null)
            {
                return Results.Problem("Installation identity is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            try
            {
                var host = await identity.GetAsync(context.RequestAborted).ConfigureAwait(false);
                var operatorKey = ResolveOperatorPreferenceKey(context);
                return Results.Json(
                    operatorKey is null
                        ? host
                        : host with { OperatorWorkspaceFingerprint = IPersonalWorkspaceStore.OperatorWorkspaceFingerprint(host.InstallationId, operatorKey) },
                    jsonOptions);
            }
            catch (InvalidOperationException ex)
            {
                // A corrupt identity fails closed: clients must not bind to an installation that cannot say who it is.
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        })
        .WithName("GetWorkstationHostIdentity").RequireAuthenticatedSession()
        .Produces<HostIdentityDto>(200)
        .Produces(401)
        .Produces(501)
        .Produces(503);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationOperatorWorkspace), async (long? since, HttpContext context) =>
        {
            var store = context.RequestServices.GetService<IPersonalWorkspaceStore>();
            if (store is null)
            {
                return Results.Problem("Personal workspace is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            var operatorKey = ResolveOperatorPreferenceKey(context);
            if (operatorKey is null)
            {
                return Results.Unauthorized();
            }

            try
            {
                var snapshot = await store.ListAsync(operatorKey, since ?? 0, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(snapshot, jsonOptions);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        })
        .WithName("GetWorkstationOperatorWorkspace").RequireAuthenticatedSession()
        .Produces<PersonalWorkspaceSnapshotDto>(200)
        .Produces(401)
        .Produces(501)
        .Produces(503);

        group.MapPut(WorkstationSubroute(UiApiRoutes.WorkstationOperatorWorkspaceItem), async (string itemId, PersonalWorkspaceChangeRequest request, HttpContext context) =>
        {
            var store = context.RequestServices.GetService<IPersonalWorkspaceStore>();
            if (store is null)
            {
                return Results.Problem("Personal workspace is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            var operatorKey = ResolveOperatorPreferenceKey(context);
            if (operatorKey is null)
            {
                return Results.Unauthorized();
            }

            try
            {
                // Conflict and wrong-installation are expected sync outcomes carried in the body, not errors.
                var result = await store.ApplyAsync(operatorKey, itemId, request, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(result, jsonOptions);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        })
        .WithName("SaveWorkstationOperatorWorkspaceItem").RequireAuthenticatedSession()
        .Produces<PersonalWorkspaceChangeResultDto>(200)
        .Produces(400)
        .Produces(401)
        .Produces(501)
        .Produces(503);
    }
}
