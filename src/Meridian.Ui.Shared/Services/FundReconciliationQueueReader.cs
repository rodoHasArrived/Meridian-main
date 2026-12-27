using Meridian.Contracts.Workstation;
using Meridian.Strategies.Services;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Projects current casework for one authorized fund. Historical accounting totals never certify
/// live close readiness. Only the scoped command center can issue that decision.
/// </summary>
internal sealed class FundReconciliationQueueReader(IReconciliationBreakQueueRepository? repository)
{
    public void RequireScope(WorkspaceReadContext context)
    {
        if (repository is not null && (string.IsNullOrWhiteSpace(context.TenantId)
            || string.IsNullOrWhiteSpace(context.CompanyId) || string.IsNullOrWhiteSpace(context.FundProfileId)))
            throw new InvalidOperationException(
                "A tenant- and company-scoped request context is required to read reconciliation casework.");
    }

    public async Task<ReconciliationBreakQueueProjectionDto?> ReadAsync(WorkspaceReadContext context, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (repository is null)
            return null;

        RequireScope(context);
        var scope = new ReconciliationBreakQueueScope(context.TenantId!, context.CompanyId!);
        var rows = await repository.GetAllAsync(scope, status: null, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (rows.Any(item => !scope.Owns(item)))
            throw new InvalidOperationException("Reconciliation casework does not match the selected tenant and company.");

        var items = rows.Where(item => string.Equals(
            item.FundProfileId, context.FundProfileId, StringComparison.OrdinalIgnoreCase)).ToArray();
        var projected = items
            .OrderByDescending(static item => item.LastUpdatedAt)
            .Select(item => new ReconciliationBreakQueueProjectionItemDto(
                BreakId: item.BreakId,
                WorkflowId: item.RunId,
                Severity: item.Severity,
                Status: item.Status,
                Owner: item.AssignedTo,
                RequiredSignoffRole: item.RequiredSignoffRole,
                SignoffStatus: item.SignoffStatus,
                RoutingTarget: item.RoutingTarget,
                RoutingDetail: item.RoutingDetail,
                EvidenceReference: item.UpstreamSyncCursor ?? item.ExternalAccountId,
                LastUpdatedAt: item.LastUpdatedAt,
                Priority: item.Priority,
                SlaState: item.SlaState,
                AgeBand: item.AgeBand,
                RootCauseCode: item.RootCauseCode,
                ResolutionCode: item.ResolutionCode,
                CommentCount: item.CommentCount,
                EvidenceCount: item.EvidenceCount,
                LastActivityAt: item.LastActivityAt,
                LastCommentExcerpt: BuildLastCommentExcerpt(item),
                RelatedCaseCount: items.Count(candidate =>
                    !string.Equals(candidate.BreakId, item.BreakId, StringComparison.OrdinalIgnoreCase) &&
                    (string.Equals(candidate.ExternalAccountId, item.ExternalAccountId, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(candidate.Counterparty, item.Counterparty, StringComparison.OrdinalIgnoreCase) ||
                     candidate.Category == item.Category)),
                SlaBadgeLabel: BuildSlaBadgeLabel(item),
                SlaBadgeTone: BuildSlaBadgeTone(item.SlaState)))
            .ToArray();

        return new ReconciliationBreakQueueProjectionDto(
            TotalCount: projected.Length,
            OpenCount: projected.Count(static item => item.Status == ReconciliationBreakQueueStatus.Open),
            InReviewCount: projected.Count(static item => item.Status == ReconciliationBreakQueueStatus.InReview),
            ResolvedCount: projected.Count(static item => item.Status == ReconciliationBreakQueueStatus.Resolved),
            DismissedCount: projected.Count(static item => item.Status == ReconciliationBreakQueueStatus.Dismissed),
            CriticalOpenCount: projected.Count(static item => item.Status == ReconciliationBreakQueueStatus.Open && item.Severity == ReconciliationBreakSeverity.Critical),
            Items: projected,
            BreachedCount: projected.Count(static item => item.SlaState == ReconciliationCaseSlaState.Breached),
            AwaitingEvidenceCount: projected.Count(static item => item.Status == ReconciliationBreakQueueStatus.InReview && string.Equals(item.SignoffStatus, "awaiting-evidence", StringComparison.OrdinalIgnoreCase)),
            SignedOffEvidenceCount: projected.Where(static item => item.Status == ReconciliationBreakQueueStatus.SignedOff).Sum(static item => item.EvidenceCount));
    }


    private static string? BuildLastCommentExcerpt(ReconciliationBreakQueueItem item)
    {
        var body = item.Comments?
            .Where(static comment => comment.DeletedAt is null && !string.IsNullOrWhiteSpace(comment.Body))
            .OrderByDescending(static comment => comment.EditedAt ?? comment.CreatedAt)
            .Select(static comment => comment.Body.Trim())
            .FirstOrDefault();
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        return body.Length <= 120 ? body : string.Concat(body.AsSpan(0, 117), "...");
    }

    private static string BuildSlaBadgeLabel(ReconciliationBreakQueueItem item)
        => item.SlaDueAt.HasValue
            ? $"SLA {item.SlaState}; due {item.SlaDueAt.Value:O}"
            : $"SLA {item.SlaState}";

    private static string BuildSlaBadgeTone(ReconciliationCaseSlaState state)
        => state switch
        {
            ReconciliationCaseSlaState.Breached => "danger",
            ReconciliationCaseSlaState.Warning => "warning",
            ReconciliationCaseSlaState.Paused => "neutral",
            ReconciliationCaseSlaState.Stopped => "success",
            _ => "info"
        };
}
