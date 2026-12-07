using System.Text.Json;
using Meridian.Application.SecurityMaster.CorporateActions;
using Meridian.Contracts.Api;
using Meridian.Contracts.SecurityMaster;
using Meridian.Identity.Auth;
using Meridian.Storage.AssetOperations;
using Meridian.Storage.Ledger;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class SecurityMasterEndpoints
{
    /// <summary>
    /// Generates a lot successor plan for an accepted split, reverse split, stock merger or spin-off
    /// case and attaches it to the case as unreviewed evidence. It never drafts, approves or posts.
    /// </summary>
    private static void MapCorporateActionLotPlanEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapPost(UiApiRoutes.SecurityMasterCorporateActionCaseLotPlanProposal, async (
            Guid caseId,
            ProposeCorporateActionLotPlanRequestDto request,
            HttpContext context,
            [FromServices] ICorporateActionOperationsService operations,
            CancellationToken ct) =>
        {
            var services = context.RequestServices;
            var corporateActions = services.GetService<ISecurityCorporateActionsQueryService>();
            var positions = services.GetService<IInstrumentPositionProjectionStore>();
            var lots = services.GetService<ILedgerJournalStore>();
            if (corporateActions is null || positions is null || lots is null)
            {
                return Results.Problem(
                    "Lot plan proposals need the Security Master, book positions and the durable ledger.",
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            var proposer = new CorporateActionLotPlanProposer(operations, corporateActions, positions, lots);
            return await ExecuteScopedCaseCommandAsync(
                caseId, request.CaseId, request.TenantId, request.CompanyId, context,
                async trusted =>
                {
                    var processingCase = await operations.GetCaseAsync(caseId, trusted.TenantId, trusted.CompanyId, ct).ConfigureAwait(false)
                        ?? throw new CorporateActionNotFoundException("Corporate-action case", caseId);
                    return await proposer.ProposeAsync(processingCase, trusted.Actor, ct).ConfigureAwait(false);
                }, jsonOptions).ConfigureAwait(false);
        })
        .WithName("ProposeCorporateActionCaseLotPlan")
        .RequirePermission(UserPermission.PrepareCorporateActionAccounting)
        .RequireWorkstationTenantCompanyScope()
        .Produces<CorporateActionLotPlanProposalResultDto>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status404NotFound)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);
    }
}
