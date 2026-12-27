using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Reconciliation;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Identity.Auth;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using static Meridian.Ui.Shared.Endpoints.WorkstationEndpoints;

namespace Meridian.Ui.Shared.Endpoints;

internal static partial class ReconciliationWorkstationEndpoints
{
    private static bool HasAdjustmentAccess(HttpContext context) =>
        EndpointAuthorization.HasAnyPermission(context, UserPermission.AdminMaintenance, UserPermission.ManageDirectLending, UserPermission.ManageLedgerReports);

    // The capital-call and loan routes require one of these; reaching the same journal from a case must not need less.
    private static bool HasSettlementAccess(HttpContext context) =>
        EndpointAuthorization.HasAnyPermission(context, UserPermission.AdminMaintenance, UserPermission.ManageDirectLending);

    private static async Task<ReconciliationBreakQueueItem> WithAdjustmentReviewAsync(
        ReconciliationBreakQueueItem detail, HttpContext context)
    {
        var linked = ReconciliationBreakAdjustmentService.HasJournalLink(detail);
        var service = context.RequestServices.GetService<ReconciliationBreakAdjustmentService>();
        var canRead = HasAdjustmentAccess(context);
        var review = !linked || service is null || !canRead ? null :
            await service.ReviewAsync(detail, context.RequestAborted).ConfigureAwait(false);
        var blocked = linked && review is null ? "The linked adjustment is unavailable. Review journal permissions and service availability." : review?.BlockedReason;
        var commands = (detail.PermittedCommands ?? []).Select(command =>
            blocked is not null && command.Enabled && command.Action is ("Resolve" or "SignOff" or "Waive")
                ? command with { Enabled = false, DisabledReason = blocked } : command).ToList();
        BankJournalReview? bank = null;
        // A rejected journal frees its deposit or payment to be linked to the right open item.
        var relink = review?.Status == nameof(ManualJournalEntryStatusDto.Rejected) &&
            (BankJournalProposalPolicy.IsDeposit(detail) || BankJournalProposalPolicy.IsPayment(detail));
        if ((!linked || relink) && detail.Status is ReconciliationBreakQueueStatus.Open or ReconciliationBreakQueueStatus.InReview)
        {
            var permitted = canRead && CanMutateReconciliationBreakQueue(context) && TryResolveCurrentUser(context, out _);
            if (permitted && service is not null && detail.StatementEvidence?.Match.BankActivity is not null &&
                context.RequestServices.GetService<BankJournalReviewAdapter>() is { } proposals)
            {
                bank = await proposals.ReviewAsync(ReconciliationBreakAdjustmentService.WithoutJournalLink(detail), context.RequestAborted).ConfigureAwait(false);
                if (bank.Proposal is { Settlements: { } options } proposal && !HasSettlementAccess(context))
                {
                    // Accruals stay available. The fingerprint still covers every option, so saving compares the same proposal.
                    var allowed = options.Where(option => BankSettlementOption.IsPayable(option.Id)).ToArray();
                    bank = allowed.Length > 0
                        ? bank with { Proposal = proposal with { Settlements = allowed, OffsetAccountPaths = allowed.Select(option => option.OffsetAccountPath).Distinct().ToArray() } }
                        : BankJournalReview.Block(options.All(option => BankSettlementOption.IsLoan(option.Id))
                            ? "Loan access is required to link this bank movement." : "Capital-call access is required to link this deposit.");
                }
            }
            var reason = !permitted
                ? "Journal and reconciliation access are required."
                : service is null ? "The journal workbench is unavailable."
                // A reviewed proposal is the supported way to journal a bank case; the free-form rule does not apply to it.
                : bank?.Proposal is not null ? bank.BlockedReason
                : bank?.BlockedReason ?? ReconciliationBreakAdjustmentService.AdjustmentUnavailableReason(detail);
            commands.Add(new("PrepareAdjustment", reason is null, reason));
        }
        return detail with { AdjustmentReview = review, BankProposal = bank?.Proposal, PermittedCommands = commands };
    }

    private static void MapReconciliationBreakAdjustmentEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapPost(WorkstationSubroute(UiApiRoutes.ReconciliationBreakAdjustingJournal), async (
            string breakId,
            PrepareReconciliationBreakAdjustmentRequest request,
            HttpContext context,
            [FromServices] ReconciliationBreakAdjustmentService? adjustments) =>
        {
            if (!CanMutateReconciliationBreakQueue(context) || !HasAdjustmentAccess(context))
                return EndpointHelpers.Forbidden();
            if (!string.IsNullOrWhiteSpace(request.SettlementId) && !BankSettlementOption.IsPayable(request.SettlementId) && !HasSettlementAccess(context))
                return EndpointHelpers.Forbidden();
            if (!TryResolveReconciliationBreakQueueScope(context, out var queueScope))
                return EndpointHelpers.Forbidden();
            if (!string.Equals(request.BreakId, breakId, StringComparison.OrdinalIgnoreCase))
                return Results.BadRequest(new { error = "BreakId in body must match route parameter." });
            if (!TryResolveCurrentUser(context, out var currentUser))
                return Results.Unauthorized();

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
                var detail = await WithAdjustmentReviewAsync(ProjectCaseCommandAvailability(result.Break, context), context).ConfigureAwait(false);
                return Results.Json(result with { Break = detail }, jsonOptions);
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
    /// blocks. A linked journal must be readable even if the adjustment service is unavailable.
    /// </summary>
    internal static async Task<string?> FindAdjustmentResolutionBlockerAsync(
        HttpContext context,
        ReconciliationBreakQueueScope scope,
        IEnumerable<string> breakIds,
        CancellationToken ct,
        string? resolutionCode = null,
        bool checkPostingEvidence = false)
    {
        var adjustments = context.RequestServices.GetService<ReconciliationBreakAdjustmentService>();
        var repository = context.RequestServices.GetService<IReconciliationBreakQueueRepository>();
        if (repository is null)
            return null;

        foreach (var breakId in breakIds.Where(static id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var item = await repository.GetByIdAsync(scope, breakId, ct).ConfigureAwait(false);
            if (item is null)
                continue;
            var claimsPosting = checkPostingEvidence && ReconciliationBreakAdjustmentService.IsLedgerAdjustment(resolutionCode ?? item.ResolutionCode);
            if (!ReconciliationBreakAdjustmentService.HasJournalLink(item))
            {
                if (claimsPosting && item.LifecycleState != ReconciliationCaseLifecycleState.Open
                    && !await HasRetainedLedgerEventAsync(context, scope, item, ct).ConfigureAwait(false))
                    return "A posted journal or verified ledger event linked to this case is required.";
                continue;
            }
            if (adjustments is null)
                return "Review of the linked adjusting journal is unavailable.";
            var review = await adjustments.ReviewAsync(item, ct, requirePosting: claimsPosting).ConfigureAwait(false);
            if (review?.BlockedReason is { } blocker)
                return blocker;
        }

        return null;
    }

    // Legacy ledger events remain admissible only when the retained event resolves to a
    // posting in this case's own period, book and tenant. A bulk note cannot supply that proof.
    private static async Task<bool> HasRetainedLedgerEventAsync(HttpContext context, ReconciliationBreakQueueScope scope,
        ReconciliationBreakQueueItem item, CancellationToken ct)
    {
        if (item.LedgerBookId is not { } book || !Guid.TryParse(item.AccountingPeriodId, out var period)
            || context.RequestServices.GetService<ILedgerJournalStore>() is not { } store)
            return false;
        const string prefix = "ledger-event:";
        foreach (var link in item.EvidenceLinks ?? [])
        {
            if (!link.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !Guid.TryParse(link[prefix.Length..], out var source))
                continue;
            IReadOnlyList<LedgerJournalEntryRecord> rows;
            try
            {
                rows = await store.QueryAsync(new LedgerJournalEntryQuery(book, period, SourceEventId: source), ct).ConfigureAwait(false);
            }
            catch (NotSupportedException)
            {
                return false;
            }
            if (rows.Any(row => row.SourceEventId == source && row.PeriodId == period && row.Entry.Metadata?.Tags is { } tags
                && tags.GetValueOrDefault("tenantId") == scope.TenantId && tags.GetValueOrDefault("companyId") == scope.CompanyId))
                return true;
        }
        return false;
    }

    // test-gap-Q001 (decided): a waiver is held too. Waiving while a correcting journal is still in
    // flight would close the break and leave that journal to post, or not, with nothing tracking it.
    // Supersede is not held: the replacement case carries the correction forward.
    private static bool ClaimsCorrection(ReconciliationCaseworkAction action)
        => action is ReconciliationCaseworkAction.Resolve
            or ReconciliationCaseworkAction.SignOff
            or ReconciliationCaseworkAction.Waive;
}
