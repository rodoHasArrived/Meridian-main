using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Storage.Reconciliation;

namespace Meridian.FinancialOperations.Reconciliation;

/// <summary>Both close and recognition read the same current, period-scoped selection.</summary>
public sealed class FinancialImportReader(IFinancialImportStore store)
    : IAcceptedFinancialPopulationReader, IFinancialCloseContributor
{
    public string ContributorId => "import-completeness";
    public string Owner => "Statement operations";

    public async Task<IReadOnlyList<AcceptedFinancialTransaction>> ReadAcceptedAsync(string tenantId, string companyId,
        CloseReadinessScopeDto scope, CancellationToken ct = default)
    {
        var (batches, _) = await ReadAsync(tenantId, companyId, scope, ct).ConfigureAwait(false);
        var results = new List<AcceptedFinancialTransaction>();
        foreach (var batch in batches.Where(b => b.Status == FinancialBatchStatus.Accepted))
        {
            var selection = await ReadAcceptedSelectionAsync(batch, ct).ConfigureAwait(false);
            foreach (var item in selection.Rows.Where(r => StatementTransactionLineage.IsActivity(r.Record.Kind)))
                results.Add(new(item.EconomicId, item.RevisionId, batch.Receipt!.RunId, batch.Subject.Institution, batch.BatchId, item.Record));
        }
        return results;
    }

    public async Task<FinancialCloseCheckDto?> EvaluateAsync(CloseReadinessScopeDto scope,
        string? tenantId, string? companyId, CancellationToken ct)
    {
        if (scope.FundAccountId is null)
            return null;
        if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(companyId))
            return new("Unavailable", DateTimeOffset.UtcNow, [], "Verify the company and account before checking statement completeness.");
        var (batches, journal) = await ReadAsync(tenantId, companyId, scope, ct).ConfigureAwait(false);
        if (batches.Length == 0)
            return null;
        var ids = new List<string>();
        var pending = 0;
        var continuityChanged = false;
        foreach (var batch in batches)
        {
            ids.Add($"batch/{batch.BatchId:D}/{batch.Version}/{batch.Status}");
            if (batch.Status != FinancialBatchStatus.Accepted)
            {
                pending++;
                continue;
            }
            await ReadAcceptedSelectionAsync(batch, ct).ConfigureAwait(false);
            ids.Add($"population/{batch.Assessment!.PopulationId}");
            ids.Add($"assessment/{batch.History.Last(h => h.Action == "Assess").Evidence}");
            ids.Add($"run/{batch.Receipt!.RunId}");
            if (FinancialImportBatchService.PreviousPeriod(journal, batch) is { } previous)
            {
                await FinancialImportBatchService.ReadSelectionAsync(store, previous, ct).ConfigureAwait(false);
                ids.Add($"prior/{previous.BatchId:D}/{previous.History.Last(h => h.Action == "Assess").Evidence}");
                foreach (var closing in previous.Assessment!.Controls)
                {
                    var current = batch.Assessment.Controls.SingleOrDefault(c => c.Currency == closing.Currency && c.Symbol == closing.Symbol);
                    if ((current?.Opening ?? 0m) != closing.Closing)
                        continuityChanged = true;
                }
            }
        }
        if (continuityChanged)
            return new("Blocked", DateTimeOffset.UtcNow, ids,
                "The previous statement close changed. Replace this batch and verify its opening balances.");
        return pending == 0 ? new("Ready", DateTimeOffset.UtcNow, ids)
            : new("Blocked", DateTimeOffset.UtcNow, ids, $"{pending} statement batch(es) still need review or publication.");
    }

    // The ordinary statement store keeps every run forever. Coverage can count
    // only the active admitted batch, including a replacement that reused a run.
    internal async Task<FinancialImportBatch?> ActiveRunAsync(CoverageExpectation expectation, string runId, CancellationToken ct)
    {
        var period = expectation.Period;
        var source = expectation.Source;
        var key = FinancialImportSubject.AccountKeyFor(period.TenantId, period.CompanyId, source.AccountId);
        var journal = await FinancialImportBatchService.ReadAsync(store, key, ct).ConfigureAwait(false);
        var batch = journal.Batches.SingleOrDefault(b => b.Status == FinancialBatchStatus.Accepted
            && b.Receipt?.RunId == runId && b.Subject.Authorization().AccountingScope == period.Scope
            && string.Equals(b.Subject.Institution, source.Institution, StringComparison.OrdinalIgnoreCase)
            && string.Equals(b.Subject.ExternalAccountId, source.ExternalAccountId, StringComparison.OrdinalIgnoreCase));
        if (batch != null)
            await ReadAcceptedSelectionAsync(batch, ct).ConfigureAwait(false);
        return batch;
    }

    private async Task<FinancialPopulation> ReadAcceptedSelectionAsync(FinancialImportBatch batch, CancellationToken ct)
    {
        if (batch.Assessment is not { Findings.Length: 0, Included: > 0, Totals.Length: > 0 }
            || batch.Assessment.Totals.Any(t => t.Issue != null || t.Residual != 0)
            || batch.Receipt == null || string.IsNullOrWhiteSpace(batch.Receipt.RunId) || batch.Receipt.OperationsWorkflowId == Guid.Empty)
            throw new InvalidDataException("Accepted batch has an incomplete or unbalanced receipt.");
        await FinancialImportBatchService.ReadSegmentsAsync(store, batch, ct).ConfigureAwait(false);
        return await FinancialImportBatchService.ReadSelectionAsync(store, batch, ct).ConfigureAwait(false);
    }

    private async Task<(FinancialImportBatch[] Batches, FinancialImportJournal Journal)> ReadAsync(string tenantId, string companyId,
        CloseReadinessScopeDto scope, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(companyId);
        if (scope.FundAccountId is not { } account || account == Guid.Empty)
            throw new InvalidDataException("A financial account is required.");
        var key = FinancialImportSubject.AccountKeyFor(tenantId, companyId, account);
        var journal = await FinancialImportBatchService.ReadAsync(store, key, ct).ConfigureAwait(false);
        if (journal.Batches.Length == 0)
            return ([], journal);
        if (scope.LedgerBookId is null || !Guid.TryParse(scope.FundProfileId, out var fund) || !Guid.TryParse(scope.EntityId, out var entity)
            || !Guid.TryParse(scope.PeriodId, out var period))
            throw new InvalidDataException("A complete financial scope is required.");
        var normalized = new CloseReadinessScopeDto(fund.ToString("D"), scope.LedgerBookId, account, entity.ToString("D"), period.ToString("D"));
        return (journal.Batches.Where(b => b.Subject.Scope == normalized
            && b.Status is not (FinancialBatchStatus.Cancelled or FinancialBatchStatus.Superseded))
            .OrderBy(b => b.BatchId).ToArray(), journal);
    }
}
