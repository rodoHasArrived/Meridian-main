using Meridian.Contracts.AccountingSystem;

namespace Meridian.FinancialOperations.AccountingSystem;

public sealed partial class ExternalGlReviewService
{
    public async Task<ExternalGlReviewWorkspaceDto> WorkspaceAsync(ExternalGlReviewScope scope, bool canCertify,
        int offset, int limit, CancellationToken ct)
    {
        var periods = await SelectablePeriodsAsync(scope, ct).ConfigureAwait(false);
        var history = integration.ReviewHistory(scope, offset: offset, limit: limit);
        var runs = ListRuns(scope, 50).Select(run => new ExternalGlReviewRunSummaryDto(run.RunId, run.RequestId, run.Status,
            run.RequestedBy, run.CreatedAtUtc, run.Periods.Count, run.Periods.Count(p => p.Status == "Completed"),
            run.Periods.Count(p => p.Comparison is { IsReconciled: false }))).ToArray();
        var transfers = ListTransfers(scope);
        return new(history, periods, ListPolicies(scope), runs, transfers, canCertify);
    }

    public async Task<ExternalGlReviewRevisionDto> CaptureAsync(ExternalGlReviewScope scope, Guid periodId, CancellationToken ct)
    {
        await BookAsync(scope, ct).ConfigureAwait(false);
        if (string.Equals(scope.ProviderId, TrialBalanceFileSchema.ProviderId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Select an accepted trial balance file.");
        var periods = await PeriodsAsync(scope, ct).ConfigureAwait(false);
        var period = RequirePeriod(periods, periodId);
        var operation = Guid.NewGuid().ToString("N");
        await integration.ImportForReviewAsync(new(scope.ProviderId, scope.FundProfileId, scope.LedgerBookId,
            period.StartDate, period.EndDate, true, scope.TenantId, scope.CompanyId), operation, ct).ConfigureAwait(false);
        return integration.ImportEvidence(scope).Single(r => r.Import!.Summary.ReviewOperationId == operation).Revision;
    }

    public ExternalGlReviewEvidenceDto? Revision(ExternalGlReviewScope scope, string revisionId)
        => integration.ReviewRevision(scope, revisionId);

    public async Task VerifyBookAsync(ExternalGlReviewScope scope, CancellationToken ct)
        => _ = await BookAsync(scope, ct).ConfigureAwait(false);
}
