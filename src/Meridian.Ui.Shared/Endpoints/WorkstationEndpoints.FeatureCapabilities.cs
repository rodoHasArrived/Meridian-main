using Meridian.Identity.Auth;
using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class WorkstationEndpoints
{
    private static void MapFeatureCapabilityEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationFeatureCapabilities), (HttpContext context) =>
        {
            var service = context.RequestServices.GetService<FeatureCapabilitySettingsService>();
            if (service is null)
            {
                return Results.Problem("Feature capability settings service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            return Results.Json(service.Get(), jsonOptions);
        })
        .WithName("GetWorkstationFeatureCapabilities").RequireAuthenticatedSessionOrScopedLocalOperatorRead()
        .Produces<FeatureCapabilitySettingsResponse>(200)
        .Produces(501);

        group.MapPut(WorkstationSubroute(UiApiRoutes.WorkstationFeatureCapabilityByKey), async (
            string capabilityKey,
            FeatureCapabilityToggleRequest request,
            HttpContext context) =>
        {
            if (!HasReconciliationMutationPermission(context))
            {
                return EndpointHelpers.Forbidden();
            }

            var service = context.RequestServices.GetService<FeatureCapabilitySettingsService>();
            if (service is null)
            {
                return Results.Problem("Feature capability settings service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            // A permanent capability cannot be switched off. Saying so is better than answering
            // 200 with the capability still on, which reads as a toggle that silently failed.
            var descriptor = service.Find(capabilityKey);
            if (descriptor is { IsPermanent: true } && !request.IsEnabled)
            {
                return Results.Problem(
                    $"Feature capability '{descriptor.CapabilityKey}' is permanent and cannot be disabled. {FeatureCapabilitySettingsService.PermanentCapabilityReason}",
                    statusCode: StatusCodes.Status409Conflict,
                    title: "Capability cannot be disabled");
            }

            var response = await service
                .SetAsync(capabilityKey, request.IsEnabled, context.RequestAborted)
                .ConfigureAwait(false);
            return response is null
                ? Results.NotFound(new { error = $"Feature capability '{capabilityKey}' was not found." })
                : Results.Json(response, jsonOptions);
        })
        .WithName("SetWorkstationFeatureCapability").RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster)
        .Produces<FeatureCapabilitySettingsResponse>(200)
        .Produces(403)
        .Produces(404)
        .Produces(409)
        .Produces(501);
    }
}
