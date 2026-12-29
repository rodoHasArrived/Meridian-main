using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Shared.Endpoints;

namespace Meridian.Ui.Shared.Services;

/// <summary>Resolves the shared reader lazily because that reader also consumes workflow state.</summary>
public sealed class ClosePublicationReadinessGuard(
    Func<IFinancialOperationsCommandCenterReadService?> authorityFactory,
    IWorkstationTenantContextAccessor? tenantAccessor = null,
    Func<IOperationsReportPackAuthority?>? reportAuthorityFactory = null,
    Func<IBookOfRecordGuard?>? bookOfRecordGuardFactory = null) : IClosePublicationReadinessGuard, IFinancialCloseEvidenceVerifier
{
    public Task<IReadOnlyList<OperationsWorkflowBlockerDto>> ValidateAsync(
        Guid workflowId, long expectedVersion, CloseReadinessScopeDto? scope,
        string? tenantId = null, string? companyId = null, CancellationToken ct = default)
        => ValidateWithEvidenceAsync(workflowId, expectedVersion, scope, _ => { }, tenantId, companyId, ct);

    public async Task<IReadOnlyList<OperationsWorkflowBlockerDto>> ValidateWithEvidenceAsync(
        Guid workflowId, long expectedVersion, CloseReadinessScopeDto? scope, Action<IReadOnlyList<string>> capture,
        string? tenantId = null, string? companyId = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (scope is null || string.IsNullOrWhiteSpace(scope.FundProfileId) ||
            scope.LedgerBookId is null || scope.LedgerBookId == Guid.Empty)
            return Block("CLOSE_SCOPE_REQUIRED", "Select the complete fund, book, account, entity, and period before closing.");
        if (scope.FundAccountId is null || scope.FundAccountId == Guid.Empty ||
            string.IsNullOrWhiteSpace(scope.EntityId) || string.IsNullOrWhiteSpace(scope.PeriodId))
            return Block("CLOSE_SCOPE_REQUIRED", "Select the complete fund, book, account, entity, and period before closing.");
        if (tenantAccessor is not null)
        {
            if (!tenantAccessor.TryGetCurrent(out var current) ||
                !current.HasTenantScope || !TenantReadPredicate.IsResolvedTenant(current.CompanyId))
                return Block("CLOSE_TENANT_SCOPE_REQUIRED", "An authenticated tenant and company scope is required to evaluate close evidence.");
            if ((!string.IsNullOrWhiteSpace(tenantId) && tenantId != current.TenantId) ||
                (!string.IsNullOrWhiteSpace(companyId) && companyId != current.CompanyId))
                return Block("CLOSE_TENANT_SCOPE_MISMATCH", "Close authority does not match the current authenticated tenant and company.");
            tenantId = current.TenantId;
            companyId = current.CompanyId;
        }
        else
        {
            var retainedTenant = FundScopeTenantAuthority.CurrentTenantId;
            if (string.IsNullOrWhiteSpace(retainedTenant))
                return Block("CLOSE_TENANT_SCOPE_REQUIRED", "Explicit retained worker authority is required to evaluate close evidence outside an authenticated workstation.");
            if (!string.IsNullOrWhiteSpace(tenantId) &&
                !string.Equals(tenantId.Trim(), retainedTenant, StringComparison.OrdinalIgnoreCase))
                return Block("CLOSE_TENANT_SCOPE_MISMATCH", "Close authority does not match the retained worker tenant.");
            tenantId = retainedTenant;
        }
        if (!TenantReadPredicate.IsResolvedTenant(tenantId) || !TenantReadPredicate.IsResolvedTenant(companyId))
            return Block("CLOSE_TENANT_SCOPE_REQUIRED", "An authenticated tenant and company scope is required to evaluate close evidence.");
        // Resolved lazily, like the other authorities, so composing the guard never builds onboarding storage.
        if (bookOfRecordGuardFactory?.Invoke() is { } bookOfRecordGuard)
        {
            // A shadow book may compute and reconcile periods but never hard-closes as the book of record.
            var bookStatus = await bookOfRecordGuard.GetStatusAsync(tenantId!, companyId, scope.LedgerBookId.Value, ct).ConfigureAwait(false);
            if (!bookStatus.IsBookOfRecord)
                return Block("CLOSE_SHADOW_BOOK", bookStatus.Reason);
        }

        try
        {
            var authority = authorityFactory();
            if (authority is null)
                return Block("CLOSE_READINESS_UNAVAILABLE", "The shared close evidence authority is unavailable.");
            var decision = await authority.GetCommandCenterAsync(scope.FundProfileId, scope.LedgerBookId,
                scope.FundAccountId, scope.PeriodId, scope.EntityId, ct, tenantId, companyId).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            var readiness = decision.CloseReadiness;
            if (readiness is null || readiness.Scope != scope ||
                readiness.EvaluatedAtUtc < now.AddMinutes(-5) || readiness.EvaluatedAtUtc > now.AddMinutes(1) ||
                decision.ActiveWorkflow is not { } workflow || workflow.WorkflowId != workflowId ||
                workflow.Version != expectedVersion || workflow.LedgerBookId != scope.LedgerBookId ||
                workflow.FundAccountId != scope.FundAccountId || workflow.PeriodId != scope.PeriodId)
                return Block("CLOSE_READINESS_STALE_OR_MISMATCHED", "Refresh close evidence for the exact workflow version and selected subject.");
            if (readiness is { IsComplete: true, IsReadyToClose: true } && readiness.Blockers.Count == 0)
            {
                var reportAuthority = reportAuthorityFactory?.Invoke();
                if (reportAuthority is null)
                    return Block("CLOSE_REPORT_AUTHORITY_UNAVAILABLE", "Retained accounting report support must be revalidated before closing.");
                var report = await reportAuthority.ResolveAsync(workflow, workflow.ReportPackReadiness.ReportPackId,
                    tenantId, companyId, ct).ConfigureAwait(false);
                if (!report.IsReady || report.ReportPackId != workflow.ReportPackReadiness.ReportPackId)
                    return Block("CLOSE_REPORT_SUPPORT_NOT_READY", report.BlockingReason ?? "Refresh retained report support for the exact close scope.");
                if (!OperationsReportPackAuthority.MatchesRetainedRevision(workflow.ReportPackReadiness, report))
                    return Block("CLOSE_REPORT_SUPPORT_CHANGED", "Retained report support changed after review. Refresh report posture and repeat the affected approvals.");
                var coverage = readiness.Contributors.SingleOrDefault(c => c.ContributorId == "source-coverage");
                if (coverage is not { Status: "Ready" or "AcceptedExceptions" } || !coverage.RecordIds.Any(id => id.StartsWith("coverage:", StringComparison.Ordinal)))
                    return Block("SOURCE_COVERAGE_REQUIRED", "A retained source coverage decision is required.");
                capture(readiness.FinancialEvidenceVersion is { } revision
                    ? [.. coverage.RecordIds, $"close-controls:{revision}"]
                    : coverage.RecordIds);
                return [];
            }
            var blockers = readiness.Blockers.Select(static blocker => new OperationsWorkflowBlockerDto(
                blocker.Code, blocker.Message, null, blocker.Severity, [])).ToArray();
            return blockers.Length > 0 ? blockers : Block("CLOSE_READINESS_REQUIRED", "Resolve missing or incomplete shared close evidence before closing.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            return Block("CLOSE_READINESS_UNAVAILABLE", "The shared close evidence authority could not be evaluated. Refresh and retry after resolving its availability.");
        }
    }

    private static IReadOnlyList<OperationsWorkflowBlockerDto> Block(string code, string message)
        => [new(code, message, OperationsGateKeyDto.Approval, "Critical", [])];

    public Task<bool> MatchesFinancialEvidenceAsync(CloseReadinessScopeDto scope, string expectedVersion,
        string? tenantId, string? companyId, CancellationToken ct)
        => authorityFactory() is IFinancialCloseEvidenceVerifier verifier
            ? verifier.MatchesFinancialEvidenceAsync(scope, expectedVersion, tenantId, companyId, ct)
            : Task.FromResult(false);
}
