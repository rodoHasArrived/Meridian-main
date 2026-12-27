using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class WorkstationEndpoints
{
    internal sealed record ReconciliationBreakBulkActionRequest(
        IReadOnlyList<string> BreakIds,
        string Action,
        string? Actor = null,
        string? Assignee = null,
        ReconciliationBreakQueueStatus? Status = null,
        string? CommentTemplate = null);

    internal static ReconciliationBreakQueueItem ApplyLegacyBulkBreakAction(
        ReconciliationBreakQueueItem item,
        ReconciliationBreakBulkActionRequest request,
        string actor,
        DateTimeOffset now)
    {
        if (string.Equals(request.Action, "assign", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(request.Assignee))
        {
            return item with
            {
                AssignedTo = request.Assignee,
                ReviewedBy = actor,
                ReviewedAt = now,
                LifecycleState = ReconciliationCaseLifecycleState.InReview,
                LastUpdatedAt = now,
                LifecycleRationale = request.CommentTemplate ?? "Bulk assigned"
            };
        }

        if (string.Equals(request.Action, "status", StringComparison.OrdinalIgnoreCase) && request.Status.HasValue)
        {
            var next = item with
            {
                Status = request.Status.Value,
                LastUpdatedAt = now,
                LifecycleRationale = request.CommentTemplate ?? "Bulk status update"
            };
            return request.Status.Value is ReconciliationBreakQueueStatus.Resolved or ReconciliationBreakQueueStatus.Dismissed
                ? next with { ResolvedBy = actor, ResolvedAt = now }
                : next with { ReviewedBy = actor, ReviewedAt = now };
        }

        if (string.Equals(request.Action, "comment", StringComparison.OrdinalIgnoreCase))
        {
            return item with
            {
                ResolutionNote = request.CommentTemplate,
                ReviewedBy = actor,
                ReviewedAt = now,
                LastUpdatedAt = now
            };
        }

        return item;
    }
}
