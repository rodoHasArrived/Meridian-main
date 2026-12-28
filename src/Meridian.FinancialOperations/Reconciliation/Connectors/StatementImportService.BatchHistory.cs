namespace Meridian.FinancialOperations.Reconciliation.Connectors;

public sealed partial class StatementImportService
{
    internal async Task<List<FinancialPriorActivity>> PriorActivitiesAsync(FinancialImportSubject subject,
        CancellationToken ct)
    {
        var prior = new List<FinancialPriorActivity>();
        var accountId = subject.Scope.FundAccountId!.Value;
        var history = (await workflow.ListImportsAsync(ct).ConfigureAwait(false))
            .Where(i => Guid.TryParse(i.FundAccountId, out var account) && account == accountId
                && i.AccountingScope?.LedgerBookId == subject.Scope.LedgerBookId
                && AccountsMatch(i.ExternalAccountId, subject.ExternalAccountId)
                && AccountsMatch(i.SourceInstitution, subject.Institution))
            .OrderBy(i => i.ImportedAtUtc);
        foreach (var import in history)
        {
            var evidence = await _evidenceReader.ReadImportAsync(import, ct).ConfigureAwait(false);
            if (evidence is null && import.StatementPeriodStart <= subject.End && import.StatementPeriodEnd >= subject.Start)
                throw new InvalidDataException("Prior statement evidence is missing for this account and period.");
            // The batch journal only projects the active version. Never revive an older
            // superseded batch by enumerating all of the retained statement artifacts.
            if (evidence is null || evidence.ConnectorId == FinancialImportBatchService.ConnectorId)
                continue;
            foreach (var row in evidence.Records)
            {
                var key = FinancialEventIdentity.ProviderKey(subject.TenantId, subject.CompanyId, accountId, subject.Institution, row);
                if (key != null)
                    prior.Add(new(key, FinancialEventIdentity.Revision(row), row,
                        import.AccountingScope == subject.Authorization().AccountingScope, false, import.ImportId));
            }
        }
        return prior;
    }
}
