using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Services;
using Meridian.Identity.Auth;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class WorkstationEndpoints
{
    /// <summary>
    /// A run's decision-to-fill timeline: each recorded decision, then the order, risk verdicts,
    /// broker records, fills and postings retained for it. Reading it changes nothing.
    /// </summary>
    private static void MapDecisionTimelineEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapGet(WorkstationSubroute(UiApiRoutes.RunsDecisionTimeline), async (
            string runId,
            Guid? signalId,
            string? clientOrderId,
            int? offset,
            int? limit,
            HttpContext context) =>
        {
            var runs = context.RequestServices.GetService<StrategyRunReadService>();
            var traces = context.RequestServices.GetService<IStrategyDecisionTraceStore>();
            if (runs is null || traces is null)
            {
                return Results.Problem("The decision timeline is not available on this host.",
                    statusCode: StatusCodes.Status501NotImplemented);
            }

            // Audit records are read only for a caller who could read the execution audit search,
            // under the same per-source authorization; otherwise those steps say the source is
            // unavailable instead of reporting them as not retained.
            Func<string, CancellationToken, Task<AuditTrailExplorerResultDto>>? readOrderAudit = null;
            if (await AuditTrailHttpAuthority.CanReadExecutionFeedAsync(context).ConfigureAwait(false))
            {
                var explorer = context.RequestServices.GetService<AuditTrailExplorerService>();
                if (explorer is null && context.RequestServices.GetService<ExecutionAuditTrailService>() is { } auditTrail)
                    explorer = new AuditTrailExplorerService(auditTrail);
                if (explorer is not null)
                {
                    readOrderAudit = (clientOrderId, token) => explorer.SearchAuthorizedAsync(
                        new AuditTrailExplorerQueryDto(Limit: 1_000, OrderId: clientOrderId),
                        (workflow, innerToken) => AuditTrailHttpAuthority.CanReadWorkflowAsync(context, workflow, innerToken),
                        token,
                        account => FundAccountEndpoints.CanAccessFundAccountBrokerageSyncAsync(account, context));
                }
            }

            var timeline = await new StrategyDecisionTimelineService(runs, traces).GetAsync(
                    runId,
                    ResolveStrategyRunReadScope(context),
                    signalId,
                    offset,
                    limit,
                    readOrderAudit,
                    context.RequestAborted,
                    clientOrderId)
                .ConfigureAwait(false);
            return timeline is null ? Results.NotFound() : Results.Json(timeline, jsonOptions);
        })
        .WithName("GetRunDecisionTimeline")
        .Produces<StrategyDecisionTimelineDto>(200)
        .Produces(404)
        .Produces(501)
        .RequireWorkstationTenantCompanyScope()
        .RequireAnyPermission(UserPermission.ViewStrategies, UserPermission.ManageStrategies)
        .AddEndpointFilter(RequireStrategyRunReadAccessAsync);
    }
}
