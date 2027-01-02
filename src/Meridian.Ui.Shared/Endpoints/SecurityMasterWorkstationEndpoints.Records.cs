using System.Text.Json;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.Api;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using static Meridian.Ui.Shared.Endpoints.WorkstationEndpoints;
using ContractSecurityMasterQueryService = Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService;

namespace Meridian.Ui.Shared.Endpoints;

internal static partial class SecurityMasterWorkstationEndpoints
{
    // Domain registration keeps authorization, scope filters and registration order intact.
    internal static void Map(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        MapBondReadiness(group, jsonOptions);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationSecurityMasterSearch), async (
            string? query,
            string? assetClass,
            int? take,
            int? skip,
            bool? activeOnly,
            [FromServices] ContractSecurityMasterQueryService queryService,
            CancellationToken ct) =>
        {
            if (!SecurityMasterEndpoints.IsKnownAssetClassFilter(assetClass))
            {
                return Results.BadRequest(new { error = "Asset class is not a Security Master asset class." });
            }

            if (skip < 0)
            {
                return Results.BadRequest(new { error = "Skip must be non-negative." });
            }

            // A blank query browses every security that passes the filters, by display name.
            var request = new SecuritySearchRequest(
                Query: query?.Trim() ?? string.Empty,
                Take: Math.Clamp(take ?? 25, 1, 100),
                Skip: skip ?? 0,
                ActiveOnly: activeOnly ?? true)
            {
                AssetClass = assetClass
            };
            var results = await queryService.SearchAsync(request, ct).ConfigureAwait(false);
            return Results.Json(results.Select(MapToWorkstationSecurity).ToArray(), jsonOptions);
        })
        .WithName("SearchSecurityMasterWorkstation").RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster)
        .Produces<IReadOnlyList<SecurityMasterWorkstationDto>>(200)
        .Produces(400);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationSecurityMasterById), async (
            Guid securityId,
            [FromServices] ContractSecurityMasterQueryService queryService,
            CancellationToken ct) =>
        {
            var detail = await queryService.GetByIdAsync(securityId, ct).ConfigureAwait(false);
            return detail is null
                ? Results.NotFound()
                : Results.Json(MapToWorkstationSecurity(detail), jsonOptions);
        })
        .WithName("GetSecurityMasterWorkstationSecurity").RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster)
        .Produces<SecurityMasterWorkstationDto>(200)
        .Produces(404);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationSecurityMasterHistory), async (
            Guid securityId,
            int? take,
            [FromServices] ContractSecurityMasterQueryService queryService,
            CancellationToken ct) =>
        {
            var history = await queryService.GetHistoryAsync(
                    new SecurityHistoryRequest(
                        SecurityId: securityId,
                        Take: Math.Clamp(take ?? 50, 1, 500)),
                    ct)
                .ConfigureAwait(false);

            return history.Count == 0
                ? Results.NotFound()
                : Results.Json(history, jsonOptions);
        })
        .WithName("GetSecurityMasterWorkstationSecurityHistory").RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster)
        .Produces<IReadOnlyList<SecurityMasterEventEnvelope>>(200)
        .Produces(404);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationSecurityMasterIdentity), async (
            Guid securityId,
            [FromServices] ContractSecurityMasterQueryService queryService,
            CancellationToken ct) =>
        {
            var detail = await queryService.GetByIdAsync(securityId, ct).ConfigureAwait(false);
            return detail is null
                ? Results.NotFound()
                : Results.Json(MapToIdentityDrillIn(detail), jsonOptions);
        })
        .WithName("GetSecurityMasterWorkstationIdentityDrillIn").RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster)
        .Produces<SecurityIdentityDrillInDto>(200)
        .Produces(404);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationSecurityMasterEconomicDefinition), async (
            Guid securityId,
            [FromServices] ContractSecurityMasterQueryService queryService,
            CancellationToken ct) =>
        {
            var record = await queryService.GetEconomicDefinitionByIdAsync(securityId, ct).ConfigureAwait(false);
            return record is null
                ? Results.NotFound()
                : Results.Json(MapToEconomicDefinitionSummary(record), jsonOptions);
        })
        .WithName("GetSecurityMasterWorkstationEconomicDefinition").RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster)
        .Produces<SecurityEconomicDefinitionSummaryDto>(200)
        .Produces(404);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationSecurityMasterTrustSnapshot), async (
            Guid securityId,
            string? fundProfileId,
            HttpContext context,
            [FromServices] ISecurityMasterWorkbenchQueryService? workbenchService) =>
        {
            if (!EndpointAuthorization.HasAnyPermission(
                    context,
                    UserPermission.ViewSecurityMaster,
                    UserPermission.ModifySecurityMaster))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            if (workbenchService is null)
            {
                return Results.Problem("Security Master workbench service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            var snapshot = await workbenchService
                .GetTrustSnapshotAsync(securityId, fundProfileId, context.RequestAborted)
                .ConfigureAwait(false);

            return snapshot is null
                ? Results.NotFound()
                : Results.Json(snapshot, jsonOptions);
        })
        .WithName("GetSecurityMasterWorkstationTrustSnapshot").RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster)
        .Produces<SecurityMasterTrustSnapshotDto>(200)
        .Produces(403)
        .Produces(404)
        .Produces(501);

        group.MapGet(WorkstationSubroute(UiApiRoutes.WorkstationSecurityMasterInstrumentPassport), async (
            Guid securityId,
            string? fundProfileId,
            HttpContext context,
            [FromServices] ISecurityMasterWorkbenchQueryService? workbenchService) =>
        {
            if (!EndpointAuthorization.HasAnyPermission(
                    context,
                    UserPermission.ViewSecurityMaster,
                    UserPermission.ModifySecurityMaster))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            if (workbenchService is null)
            {
                return Results.Problem("Security Master workbench service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            var passport = await workbenchService
                .GetInstrumentPassportAsync(securityId, fundProfileId, context.RequestAborted)
                .ConfigureAwait(false);

            return passport is null
                ? Results.NotFound()
                : Results.Json(passport, jsonOptions);
        })
        .WithName("GetSecurityMasterWorkstationInstrumentPassport").RequireAnyPermission(UserPermission.ViewSecurityMaster, UserPermission.ModifySecurityMaster)
        .Produces<InstrumentPassportDto>(200)
        .Produces(403)
        .Produces(404)
        .Produces(501);

        group.MapPost(WorkstationSubroute(UiApiRoutes.WorkstationSecurityMasterBulkResolveConflicts), async (
            BulkResolveSecurityMasterConflictsRequest request,
            HttpContext context,
            [FromServices] ISecurityMasterBulkConflictCommand? command) =>
        {
            if (!HasPermission(context, UserPermission.ModifySecurityMaster))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            if (!EndpointAuthorization.TryResolveActor(context, out var actor))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            request = request with { ResolvedBy = actor };
            if (command is not null)
            {
                var resolved = await command.ExecuteAsync(request, context.RequestAborted).ConfigureAwait(false);
                return Results.Json(resolved, jsonOptions);
            }

            // Only a legacy host needs the forwarding workbench. Never construct it on the command path.
            var workbenchService = context.RequestServices.GetService<ISecurityMasterWorkbenchQueryService>();
            if (workbenchService is null)
            {
                return Results.Problem("Security Master workbench service is not registered.", statusCode: StatusCodes.Status501NotImplemented);
            }

            var result = await workbenchService
                .BulkResolveConflictsAsync(request, context.RequestAborted)
                .ConfigureAwait(false);

            return Results.Json(result, jsonOptions);
        })
        .WithName("BulkResolveSecurityMasterWorkstationConflicts").RequirePermission(UserPermission.ModifySecurityMaster)
        .Accepts<BulkResolveSecurityMasterConflictsRequest>("application/json")
        .Produces<BulkResolveSecurityMasterConflictsResult>(200)
        .Produces(403)
        .Produces(501);
    }
}
