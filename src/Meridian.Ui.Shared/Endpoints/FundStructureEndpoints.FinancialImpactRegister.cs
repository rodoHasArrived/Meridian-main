using Meridian.Identity.Auth;
using Meridian.Reporting;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class FundStructureEndpoints
{
    private static void MapFinancialImpactRegister(RouteGroupBuilder group)
    {
        var json = FinancialRestatementJsonContext.Default;
        group.MapGet("/register/{runId}", (string runId, HttpContext context) =>
            FinancialImpactResult(context, json.FinancialImpactRegisterDto, async (_, _, ct) =>
            {
                var (register, actor) = await ImpactAuthorityAsync(context, runId, ct).ConfigureAwait(false);
                return await register.ReadImpactsAsync(runId, actor, ct).ConfigureAwait(false);
            }))
            .WithName("GetFinancialImpactRegister")
            .RequireAnyPermission(UserPermission.ViewReporting, UserPermission.ManageReporting,
                UserPermission.ApproveReporting, UserPermission.DeliverReporting, UserPermission.AdminMaintenance);
        group.MapPost("/register", (FinancialImpactOpenDto request, HttpContext context) =>
            FinancialImpactResult(context, json.FinancialImpactRegisterDto, async (service, access, ct) =>
            {
                var preview = await service.GetSimulationAsync(request.SimulationId, access, ct).ConfigureAwait(false);
                var (register, actor) = await ImpactAuthorityAsync(context, preview.Proposal.RunId, ct).ConfigureAwait(false);
                var targets = await service.AffectedPublicationsAsync(preview, access, ct).ConfigureAwait(false);
                return await register.OpenImpactsAsync(request, preview, targets, actor, ct).ConfigureAwait(false);
            }, StatusCodes.Status201Created))
            .WithName("OpenFinancialImpactReviews")
            .RequireAnyPermission(UserPermission.ManageReporting, UserPermission.AdminMaintenance);
        group.MapPost("/register/decisions", (FinancialImpactDecisionDto request, HttpContext context) =>
            FinancialImpactResult(context, json.FinancialImpactRevisionDto, async (service, access, ct) =>
            {
                var (register, actor) = await ImpactAuthorityAsync(context, request.RunId, ct).ConfigureAwait(false);
                var history = await register.ReadImpactsAsync(request.RunId, actor, ct).ConfigureAwait(false);
                var prior = history.History.LastOrDefault(row => row.ImpactId == request.ImpactId && row.Publication.RunId == request.RunId)
                    ?? throw new ReportingGovernanceNotFoundException("Select an accessible impact revision.");
                var simulationId = request.Decision == "Reassess" ? request.SimulationId : prior.SimulationId;
                ArgumentException.ThrowIfNullOrWhiteSpace(simulationId);
                var preview = await service.GetSimulationAsync(simulationId, access, ct).ConfigureAwait(false);
                return await register.DecideImpactAsync(request, preview, actor, ct).ConfigureAwait(false);
            }))
            .WithName("DecideFinancialImpactReview")
            .RequireAnyPermission(UserPermission.ManageReporting, UserPermission.ApproveReporting, UserPermission.AdminMaintenance);
    }

    private static async Task<(ReportingGovernanceService, ReportingAuthorityScope)> ImpactAuthorityAsync(
        HttpContext context, string runId, CancellationToken ct)
    {
        if (!TryResolveReportingGovernanceCaller(context, out var caller, out _) || caller is null)
            throw new UnauthorizedAccessException();
        var coordinator = context.RequestServices.GetRequiredService<IReportingGovernanceEndpointCoordinator>();
        var run = await coordinator.GetAsync(runId, caller, ct).ConfigureAwait(false);
        return (context.RequestServices.GetRequiredService<ReportingGovernanceService>(),
            ReportingGovernanceCoordinatorService.ResolveAuthority(caller, run.Scope));
    }
}
