using System.Text.Json;
using Meridian.Application.FundStructure;
using Meridian.Contracts.Api;
using Meridian.Contracts.FundStructure;
using Meridian.Identity.Auth;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class LedgerEndpoints
{
    /// <summary>
    /// ADR-033 stage 2 routes: a legal entity's entity-master link, merger-derived link proposals and the
    /// ownership-tree versus legal-parent-tree divergence report. Each entity route uses the same tenant and
    /// company scope check as the entity lifecycle routes.
    /// </summary>
    private static void MapEntityMasterLinkEndpoints(WebApplication app, JsonSerializerOptions options)
    {
        app.MapGet(UiApiRoutes.FundStructureEntityMasterLink, async (Guid entityId, HttpContext context) =>
        {
            if (!await HasLifecycleEntityAccessAsync(context, [entityId]))
                return EndpointHelpers.Forbidden();
            var service = context.RequestServices.GetService<EntityMasterLinkService>();
            return service is null ? ServiceUnavailable() : Results.Json(await service.GetLinkAsync(entityId, context.RequestAborted), options);
        }).RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope()
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageFundStructure, UserPermission.ManageCompliance);

        app.MapPost(UiApiRoutes.FundStructureEntityMasterLink, async (Guid entityId, LinkFundStructureEntityToMasterRequestDto request, HttpContext context) =>
        {
            if (!TryResolveActor(context, out var actor) || !await HasLifecycleEntityAccessAsync(context, [entityId]))
                return EndpointHelpers.Forbidden();
            return await RunEntityMasterLinkAsync(context, options, service => service.LinkAsync(entityId, request, actor, context.RequestAborted));
        }).RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope().RequireFundScopedWriteTenant()
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageFundStructure)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapPost(UiApiRoutes.FundStructureEntityMasterMergerProposal, async (Guid entityId, HttpContext context) =>
        {
            if (!TryResolveActor(context, out var actor) || !await HasLifecycleEntityAccessAsync(context, [entityId]))
                return EndpointHelpers.Forbidden();
            return await RunEntityMasterLinkAsync(context, options, service => service.ProposeFromMergerAsync(entityId, actor, context.RequestAborted));
        }).RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope().RequireFundScopedWriteTenant()
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageFundStructure)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapGet(UiApiRoutes.FundStructureEntityMasterLinkProposals, async (HttpContext context) =>
        {
            var service = context.RequestServices.GetService<EntityMasterLinkService>();
            if (service is null)
                return ServiceUnavailable();
            var proposals = await service.ListProposalsAsync(context.RequestAborted);
            var visible = new List<EntityMasterLinkProposalDto>(proposals.Count);
            foreach (var proposal in proposals)
            {
                if (await HasLifecycleEntityAccessAsync(context, [proposal.FundStructureEntityId, proposal.SuccessorFundStructureEntityId]))
                    visible.Add(proposal);
            }

            return Results.Json(visible, options);
        }).RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope()
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageFundStructure, UserPermission.ManageCompliance);

        app.MapPost(UiApiRoutes.FundStructureEntityMasterLinkProposalConfirm, async (Guid proposalId, DecideEntityMasterLinkProposalRequestDto request, HttpContext context) =>
            await DecideEntityMasterLinkProposalAsync(context, options, proposalId, (service, actor) => service.ConfirmAsync(proposalId, request, actor, context.RequestAborted)))
            .RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope().RequireFundScopedWriteTenant()
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageFundStructure)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        app.MapPost(UiApiRoutes.FundStructureEntityMasterLinkProposalReject, async (Guid proposalId, DecideEntityMasterLinkProposalRequestDto request, HttpContext context) =>
            await DecideEntityMasterLinkProposalAsync(context, options, proposalId, (service, actor) => service.RejectAsync(proposalId, request, actor, context.RequestAborted)))
            .RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope().RequireFundScopedWriteTenant()
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageFundStructure)
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);

        // The report compares every entity and fund of the tenant, so per-entity grants cannot admit it; administrators only.
        app.MapGet(UiApiRoutes.FundStructureEntityMasterDivergence, async (DateOnly? asOf, HttpContext context) =>
        {
            if (asOf is not { } date)
                return Results.BadRequest(new { error = "asOf (yyyy-MM-dd) is required." });
            return await RunEntityMasterLinkAsync(context, options, service => service.GetDivergenceReportAsync(date, context.RequestAborted));
        }).RequireAuthenticatedSession().RequireWorkstationTenantCompanyScope()
            .RequireAnyPermission(UserPermission.AdminMaintenance);
    }

    private static async Task<IResult> DecideEntityMasterLinkProposalAsync(HttpContext context, JsonSerializerOptions options, Guid proposalId,
        Func<EntityMasterLinkService, string, Task<EntityMasterLinkProposalDto>> decide)
    {
        if (!TryResolveActor(context, out var actor))
            return EndpointHelpers.Forbidden();
        var service = context.RequestServices.GetService<EntityMasterLinkService>();
        if (service is null)
            return ServiceUnavailable();
        var proposal = (await service.ListProposalsAsync(context.RequestAborted)).FirstOrDefault(item => item.ProposalId == proposalId);
        if (proposal is null)
            return Results.NotFound();
        if (!await HasLifecycleEntityAccessAsync(context, [proposal.FundStructureEntityId, proposal.SuccessorFundStructureEntityId]))
            return EndpointHelpers.Forbidden();
        return await RunEntityMasterLinkAsync(context, options, current => decide(current, actor));
    }

    private static async Task<IResult> RunEntityMasterLinkAsync<T>(HttpContext context, JsonSerializerOptions options, Func<EntityMasterLinkService, Task<T>> action)
    {
        var service = context.RequestServices.GetService<EntityMasterLinkService>();
        if (service is null)
            return ServiceUnavailable();
        try
        {
            return Results.Json(await action(service), options);
        }
        catch (ArgumentException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return Results.Conflict(new { error = ex.Message });
        }
        catch (FundStructureTenantScopeException)
        {
            return EndpointHelpers.Forbidden();
        }
        catch (UnauthorizedAccessException)
        {
            return EndpointHelpers.Forbidden();
        }
    }
}
