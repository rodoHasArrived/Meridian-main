using Meridian.Contracts.AccountingSystem;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Storage.Ledger;

namespace Meridian.FinancialOperations.AccountingSystem;

public sealed partial class ExternalGlReviewService : IFinancialCloseContributor
{
    public string ContributorId => "external-gl";
    public string Owner => "External ledger reconciliation";

    public async Task<FinancialCloseCheckDto?> EvaluateAsync(CloseReadinessScopeDto scope, string? tenantId,
        string? companyId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var applicable = Read<ExternalGlPolicyDto[]>(Policies).Values.SelectMany(rows => rows)
            .Where(p => p.RequiredForClose && IsCertified(p)
                && p.Scope.LedgerBookId == scope.LedgerBookId
                && string.Equals(p.Scope.FundProfileId, scope.FundProfileId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(p.Scope.TenantId, tenantId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(p.Scope.CompanyId, companyId, StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p.PolicyId, StringComparer.Ordinal).ToArray();
        if (applicable.Length == 0)
            return null;

        var records = new List<string>();
        FinancialCloseCheckDto Result(string status, string? explanation = null) =>
            new(status, DateTimeOffset.UtcNow, records.ToArray(), explanation);
        if (!Guid.TryParse(scope.PeriodId, out var id))
            return Result("Unavailable", "Resolve the accounting period before checking external ledgers.");
        var period = RequirePeriod(await PeriodsAsync(applicable[0].Scope, ct).ConfigureAwait(false), id);
        var required = applicable.Where(p => p.EffectiveFrom <= period.EndDate && p.EffectiveThrough >= period.StartDate).ToArray();
        if (required.Length == 0)
            return null;
        var runs = Read<ExternalGlReviewRunDto>(Runs).Values;
        foreach (var policy in required)
        {
            var selected = policy.Scope;
            records.Add("external-gl-policy:" + Digest(policy));
            if (policy.EffectiveFrom > period.StartDate || policy.EffectiveThrough < period.EndDate)
                return Result("Blocked", "The required mapping does not cover the whole accounting period.");
            var run = runs.Where(r => ScopeKey(r.Scope) == ScopeKey(selected) && r.Periods.Any(p => p.Selection.PeriodId == id))
                .OrderByDescending(r => r.CreatedAtUtc).ThenBy(r => r.RunId, StringComparer.Ordinal).FirstOrDefault();
            var row = run?.Periods.SingleOrDefault(p => p.Selection.PeriodId == id);
            if (run is null || row is not { Status: "Completed", Comparison: not null, ComparisonHash: not null })
                return Result("Incomplete", "Complete or resume the required external ledger review for this period.");
            records.Add("external-gl-run:" + run.RunId);
            records.Add("external-gl-comparison:" + row.ComparisonHash);
            if (!row.Comparison.IsReconciled)
                return Result("Blocked", "Resolve external ledger differences and compare a fresh import.");
            CurrentReview verified;
            try
            {
                verified = await CurrentReviewAsync(selected, run.RunId, id, true, ct).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                return Result("Stale", "Recheck the provider company, mapping, opening balance and journal population before close.");
            }
            if (verified.Policy.PolicyId != policy.PolicyId || !Sha256Digest.IsCanonical(row.ComparisonHash))
                return Result("Stale", "Compare the current mapping before close.");
            records.Add("external-gl-import:" + row.ImportRevisionId);
            foreach (var transfer in ListTransfers(selected).Where(t => t.PeriodId == id && t.ApprovedAtUtc.HasValue))
            {
                records.Add("external-gl-transfer:" + Digest(transfer));
                if (transfer.Verification is not { Status: "Verified", TrialBalanceReconciled: true } verification ||
                    verification.ImportRevisionId != row.ImportRevisionId || verification.LedgerRevision != row.LedgerRevision
                    || verification.PolicyId != policy.PolicyId || verification.OpeningImportRevisionId != row.OpeningImportRevisionId ||
                    transfer.Documents.Any(d => VerifyDocument(d, transfer.Currency, verified.Import.JournalEntries).Status != "Verified"))
                    return Result("Blocked", "Verify every approved transfer against the same current provider import.");
            }
        }
        return Result("Ready");
    }

    public async Task<IReadOnlyList<ExternalGlReviewPeriodDto>> SelectablePeriodsAsync(ExternalGlReviewScope scope, CancellationToken ct)
    {
        await BookAsync(scope, ct).ConfigureAwait(false);
        var periods = await PeriodsAsync(scope, ct).ConfigureAwait(false);
        return periods.OrderByDescending(p => p.EndDate)
            .Select(p => new ExternalGlReviewPeriodDto(p.PeriodId, p.Label, p.StartDate, p.EndDate, p.Status)).ToArray();
    }

    private void VerifyOpening(ExternalGlReviewScope scope, LedgerAccountingPeriod period,
        ExternalGlPolicyDto policy, ExternalGlPeriodReviewDto row)
    {
        if (row.Comparison!.BalanceBasis != "Cumulative")
            return;
        var latest = integration.ImportEvidence(scope).FirstOrDefault(r => r.Revision.PeriodEnd == period.StartDate.AddDays(-1)
            && r.Revision.ConnectionId == policy.ConnectionId);
        if (latest is null || latest.Revision.RevisionId != row.OpeningImportRevisionId)
            throw new InvalidOperationException("Opening evidence changed. Import and compare the immediately preceding balance.");
    }
}
