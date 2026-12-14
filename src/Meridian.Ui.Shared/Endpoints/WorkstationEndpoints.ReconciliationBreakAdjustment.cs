using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Identity.Auth;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class WorkstationEndpoints
{
    private static void MapReconciliationBreakAdjustmentEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapPost(WorkstationSubroute(UiApiRoutes.ReconciliationBreakAdjustingJournal), async (
            string breakId,
            PrepareReconciliationBreakAdjustmentRequest request,
            HttpContext context) =>
        {
            if (!CanMutateReconciliationBreakQueue(context))
                return EndpointHelpers.Forbidden();
            if (!TryResolveReconciliationBreakQueueScope(context, out var queueScope))
                return EndpointHelpers.Forbidden();
            if (!string.Equals(request.BreakId, breakId, StringComparison.OrdinalIgnoreCase))
                return Results.BadRequest(new { error = "BreakId in body must match route parameter." });
            if (!TryResolveCurrentUser(context, out var currentUser))
                return Results.Unauthorized();

            var adjustments = context.RequestServices.GetService<ReconciliationBreakAdjustmentService>();
            if (adjustments is null)
            {
                return Results.Problem(
                    "Reconciliation break adjustments require the manual journal workbench, which is not registered.",
                    statusCode: StatusCodes.Status501NotImplemented);
            }

            try
            {
                // The actor and origin are the authenticated principal's, never the request body's.
                var result = await adjustments.PrepareAsync(
                    queueScope,
                    request,
                    currentUser,
                    EndpointAuthorization.DeriveActionOriginFromPrincipal(context),
                    context.RequestAborted).ConfigureAwait(false);
                return Results.Json(result with { Break = ProjectCaseCommandAvailability(result.Break, context) }, jsonOptions);
            }
            catch (KeyNotFoundException)
            {
                return Results.NotFound();
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return ApiProblemDetails.Conflict(context, ex.Message);
            }
        })
        .WithName("PrepareReconciliationBreakAdjustingJournal")
        .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster)
        .Produces<ReconciliationBreakAdjustmentResult>(200)
        .Produces(400)
        .Produces(401)
        .Produces(403)
        .Produces(404)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status501NotImplemented);
    }

    /// <summary>
    /// A break whose adjusting journal is still unposted cannot be resolved, signed off or waived: the
    /// books would not yet carry the correction, and a waiver would orphan the in-flight journal. Returns null when nothing
    /// blocks, and when the adjustment service is not composed.
    /// </summary>
    private static async Task<string?> FindAdjustmentResolutionBlockerAsync(
        HttpContext context,
        ReconciliationBreakQueueScope scope,
        IEnumerable<string> breakIds,
        CancellationToken ct)
    {
        var adjustments = context.RequestServices.GetService<ReconciliationBreakAdjustmentService>();
        var repository = context.RequestServices.GetService<IReconciliationBreakQueueRepository>();
        if (adjustments is null || repository is null)
            return null;

        foreach (var breakId in breakIds.Where(static id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var item = await repository.GetByIdAsync(scope, breakId, ct).ConfigureAwait(false);
            if (item is not null && await adjustments.GetResolutionBlockerAsync(item, ct).ConfigureAwait(false) is { } blocker)
                return blocker;
        }

        return null;
    }

    // test-gap-Q001 (decided): a waiver is held too. Waiving while a correcting journal is still in
    // flight would close the break and leave that journal to post, or not, with nothing tracking it.
    // Supersede is not held: the replacement case carries the correction forward.
    private static bool ClaimsCorrection(ReconciliationCaseworkAction action)
        => action is ReconciliationCaseworkAction.Resolve
            or ReconciliationCaseworkAction.SignOff
            or ReconciliationCaseworkAction.Waive;
}
