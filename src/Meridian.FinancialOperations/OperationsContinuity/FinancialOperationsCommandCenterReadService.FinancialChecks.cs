using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;

namespace Meridian.FinancialOperations.OperationsContinuity;

public sealed partial class FinancialOperationsCommandCenterReadService
{
    private async Task<Dictionary<IFinancialCloseContributor, FinancialCloseCheckDto?>> ReadFinancialChecksAsync(
        ControlPopulation population, string? tenantId, string? companyId, CancellationToken ct)
    {
        var results = new Dictionary<IFinancialCloseContributor, FinancialCloseCheckDto?>(ReferenceEqualityComparer.Instance);
        foreach (var check in _financialChecks)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var result = await EvaluateMembersAsync(check, population, tenantId, companyId, ct).ConfigureAwait(false);
                if (result is null)
                {
                    results.Add(check, null);
                    continue;
                }

                // Copy the population. A contributor may reuse a mutable cache between evaluations.
                var records = result.RecordIds.Order(StringComparer.Ordinal).ToArray();
                if (records.Any(string.IsNullOrWhiteSpace) || result.Status == "Ready" && records.Length == 0
                    || result.Status is not ("Ready" or "Blocked" or "Incomplete" or "Unavailable" or "Stale"))
                    throw new InvalidOperationException("Incomplete financial control result.");
                results.Add(check, result with { RecordIds = records });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                // A failed lookup cannot be interpreted as a non-applicable control.
                results.Add(check, new("Unavailable", DateTimeOffset.UtcNow, [],
                    $"Could not verify {check.Owner} evidence. Restore the source and refresh close."));
            }
        }
        return results;
    }

    private static void ContributeVerifiedCheck(CloseReadinessProjection projection,
        IFinancialCloseContributor control, FinancialCloseCheckDto? first, FinancialCloseCheckDto? current)
    {
        if (first is null && current is null)
            return;
        if (first is null || current is null || first.Status != current.Status
            || !first.RecordIds.SequenceEqual(current.RecordIds, StringComparer.Ordinal))
        {
            projection.Contribute(control.ContributorId, control.Owner, "Stale", null, current?.RecordIds ?? [],
                $"{control.Owner} evidence changed during review. Refresh close for the selected account and period.");
            return;
        }

        projection.RecordFinancialCheck(control.ContributorId, control.Owner, current);
    }

    public async Task<bool> MatchesFinancialEvidenceAsync(CloseReadinessScopeDto scope, string expectedVersion,
        string? tenantId, string? companyId, CancellationToken ct)
    {
        var projection = new CloseReadinessProjection(scope, DateTimeOffset.UtcNow);
        if (!projection.HasCompleteScope || string.IsNullOrWhiteSpace(expectedVersion))
            return false;
        var book = await ReadAsync(() => _ledgerBookService?.GetBookAsync(scope.LedgerBookId!.Value, ct), ct).ConfigureAwait(false);
        if (book is null || book.LedgerBookId != scope.LedgerBookId || book.FundProfileId != scope.FundProfileId)
            return false;
        var population = await ReadControlPopulationAsync(scope, book, tenantId, companyId, ct).ConfigureAwait(false);
        if (population.Membership is { } membership)
            projection.RecordFinancialCheck("book-membership", "Accounting", membership);
        var results = await ReadFinancialChecksAsync(population, tenantId, companyId, ct).ConfigureAwait(false);
        foreach (var control in _financialChecks)
        {
            if (results[control] is { } check)
                projection.RecordFinancialCheck(control.ContributorId, control.Owner, check);
        }
        var decision = projection.Build([]);
        return decision.IsReadyToClose && decision.FinancialEvidenceVersion == expectedVersion;
    }
}
