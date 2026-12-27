using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Identity.Auth;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using static Meridian.Ui.Shared.Endpoints.WorkstationEndpoints;

namespace Meridian.Ui.Shared.Endpoints;

internal static partial class ReconciliationWorkstationEndpoints
{
    /// <summary>
    /// Evidence-link scheme for one repeated comparison. The link holds the result itself, and its text
    /// matches none of the prefixes that resolution codes accept as proof.
    /// </summary>
    internal const string MatchCheckLinkScheme = "match-check://";

    private static void MapReconciliationMatchCheckEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapPost(WorkstationSubroute(UiApiRoutes.ReconciliationBreakMatchCheck),
            (string breakId, ReconciliationMatchCheckRequest request, HttpContext context) =>
                CheckReconciliationMatchAsync(breakId, request, context, jsonOptions))
            .WithName("CheckReconciliationBreakMatch")
            .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy)
            .RequireAnyPermission(UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ModifySecurityMaster)
            .Produces<ReconciliationMatchCheckResultDto>(200)
            .Produces(401).Produces(403).Produces(404).ProducesProblem(409).Produces(501)
            .RequireWorkstationTenantCompanyScope();
    }

    /// <summary>
    /// After a case's linked journal is posted, runs the statement run's existing match preview against the
    /// current books and keeps the counts on the case as evidence. The case itself stays as it is.
    /// </summary>
    private static async Task<IResult> CheckReconciliationMatchAsync(
        string breakId, ReconciliationMatchCheckRequest request, HttpContext context, JsonSerializerOptions jsonOptions)
    {
        if (!CanMutateReconciliationBreakQueue(context) || !HasAdjustmentAccess(context)
            || !TryResolveReconciliationBreakQueueScope(context, out var scope))
            return EndpointHelpers.Forbidden();
        if (!TryResolveCurrentUser(context, out var actor))
            return Results.Unauthorized();

        var ct = context.RequestAborted;
        var services = context.RequestServices;
        if (services.GetService<IReconciliationBreakQueueRepository>() is not { } cases
            || services.GetService<IStatementReconciliationCaseworkHandoffService>() is not { } casework
            || services.GetService<ReconciliationBreakAdjustmentService>() is not { } adjustments
            || services.GetService<IReconciliationApiService>() is not { } reconciliation)
            return Results.Problem("Checking a match again is unavailable on this host.", statusCode: StatusCodes.Status501NotImplemented);

        var item = await cases.GetByIdAsync(scope, breakId, ct).ConfigureAwait(false);
        if (item is null)
            return Results.NotFound();
        if (item.Version != request.ExpectedVersion)
            return ApiProblemDetails.Conflict(context, "The case changed since you loaded it. Reload it and check the match again.");
        if (item.Status is not (ReconciliationBreakQueueStatus.Open or ReconciliationBreakQueueStatus.InReview))
            return ApiProblemDetails.Conflict(context, "Only an open case can keep another match check.");
        if (item.SourceType is not ("statement" or BrokerStatementCashCaseFactory.SourceType) || string.IsNullOrWhiteSpace(item.SourceImportId))
            return ApiProblemDetails.Conflict(context, "This case did not come from a statement, so there is no match to check again.");
        var review = await adjustments.ReviewAsync(item, ct).ConfigureAwait(false);
        if (review is not { BlockedReason: null, Status: nameof(ManualJournalEntryStatusDto.Posted) or nameof(ManualJournalEntryStatusDto.CloseLocked) })
            return ApiProblemDetails.Conflict(context, "Post the journal linked to this case before checking the match again.");

        var run = await reconciliation.ReconcileStatementRunAsync(item.SourceImportId,
            new StatementRunReconcileRequestDto(actor, "Checked again after the case's journal was posted."), scope, ct).ConfigureAwait(false);
        if (run is null)
            return Results.NotFound();
        if (run.MatchingPreview is not { } preview)
            return ApiProblemDetails.Conflict(context,
                "The statement could not be compared again. It needs a completed run, its verified rows and current ledger entries. Nothing was recorded.");

        var checkedAt = (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
        var link = string.Create(CultureInfo.InvariantCulture,
            $"{MatchCheckLinkScheme}{Uri.EscapeDataString(item.SourceImportId)}?journal={review.JournalEntryId:D}&at={checkedAt:yyyyMMdd'T'HHmmss'Z'}&matched={preview.MatchCount}&unmatched={preview.BreakCount}&same={(preview.AgreesWithRetainedRun ? "yes" : "no")}");
        var transition = await casework.ApplyAsync(scope, new ReconciliationCaseworkCommand(
            item.BreakId,
            ReconciliationCaseworkAction.LinkEvidence,
            actor,
            CommandId: $"match-check:{item.BreakId}:{item.Version}",
            CorrelationId: $"match-check:{item.BreakId}",
            Source: "workstation-match-check",
            ExpectedVersion: item.Version,
            Reason: "Match checked again after the linked journal was posted.",
            Note: string.Create(CultureInfo.InvariantCulture,
                $"Statement compared again with the current books: {preview.MatchCount} matched, {preview.BreakCount} not matched across the run. The case was not closed."),
            EvidenceLinks: [link],
            ActionOrigin: EndpointAuthorization.DeriveActionOriginFromPrincipal(context)), ct).ConfigureAwait(false);
        if (transition.Status != ReconciliationBreakQueueTransitionStatus.Success || transition.Item is null)
            return ApiProblemDetails.Conflict(context,
                "The match was checked, but the result could not be kept on the case. Reload the case and check again.");

        var detail = await WithAdjustmentReviewAsync(ProjectCaseCommandAvailability(transition.Item, context), context).ConfigureAwait(false);
        return Results.Json(new ReconciliationMatchCheckResultDto(detail, preview.MatchCount, preview.BreakCount,
            preview.AgreesWithRetainedRun, checkedAt), jsonOptions);
    }
}
