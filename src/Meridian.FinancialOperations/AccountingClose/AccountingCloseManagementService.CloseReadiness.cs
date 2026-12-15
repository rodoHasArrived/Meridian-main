using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;

namespace Meridian.FinancialOperations.AccountingClose;

public sealed partial class AccountingCloseManagementService
{
    private static bool IsCoverageReference(string id) =>
        id.StartsWith("coverage:", StringComparison.OrdinalIgnoreCase)
        || id.StartsWith("coverage-disposition:", StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<string> BindCoverage(IEnumerable<string>? supplied, IEnumerable<string> retained)
        => NormalizeEvidenceLinks(NormalizeEvidenceLinks(supplied ?? []).Where(id => !IsCoverageReference(id))
            .Concat(retained.Where(IsCoverageReference)));

    private async Task<IReadOnlyList<AccountingConfigurationValidationIssueDto>> ValidateSharedCloseReadinessAsync(
        LockClosePeriodRequestDto request,
        ClosePeriodPlanDto plan,
        string? tenantId,
        string? companyId,
        Action<IReadOnlyList<string>> capture, CancellationToken ct)
    {
        var blockers = _closeReadinessGuard is null
            ? new OperationsWorkflowBlockerDto[]
            {
                new("CLOSE_READINESS_REQUIRED", "Shared close-readiness authority is unavailable.", null, "Critical", [])
            }
            : await _closeReadinessGuard.ValidateWithEvidenceAsync(request.WorkflowId, request.ExpectedWorkflowVersion,
                request.CloseScope, capture, tenantId, companyId, ct).ConfigureAwait(false);
        return blockers.Select(blocker => new AccountingConfigurationValidationIssueDto(
            blocker.Code,
            AccountingConfigurationValidationSeverityDto.Critical,
            blocker.Message,
            plan.ClosePlanId,
            "Resolve shared close evidence and refresh the selected scope before period lock.")).ToArray();
    }
}
