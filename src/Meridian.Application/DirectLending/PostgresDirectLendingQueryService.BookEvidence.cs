using Meridian.Contracts.DirectLending;

namespace Meridian.Application.DirectLending;

public sealed partial class PostgresDirectLendingQueryService
{
    public async Task<IReadOnlyDictionary<Guid, LoanOperationsEvidence>> ReadOperationsEvidenceAsync(
        IReadOnlyCollection<Guid> loanIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(loanIds);
        var evidence = new Dictionary<Guid, LoanOperationsEvidence>();
        var ids = loanIds.Distinct().ToArray();
        var servicing = await _stateStore.LoadServicingProjectionsAsync(ids, ct).ConfigureAwait(false);
        var contracts = await _stateStore.LoadContractProjectionsAsync(ids, ct).ConfigureAwait(false);
        var journals = await _operationsStore.GetJournalEntriesByLoanAsync(ids, ct).ConfigureAwait(false);
        var runs = await _operationsStore.GetReconciliationRunsByLoanAsync(ids, ct).ConfigureAwait(false);
        var projections = await _operationsStore.GetProjectionRunsByLoanAsync(ids, ct).ConfigureAwait(false);
        var results = await _operationsStore.GetReconciliationResultsByRunAsync(
            ids.SelectMany(id => runs[id]).Select(static run => run.ReconciliationRunId).ToArray(), ct).ConfigureAwait(false);

        foreach (var id in ids)
        {
            // As in the single reads, a loan without a projection is rebuilt from its aggregate.
            evidence[id] = new LoanOperationsEvidence(
                servicing.GetValueOrDefault(id) ?? (await LoadAggregateAsync(id, ct).ConfigureAwait(false))?.Servicing,
                contracts.GetValueOrDefault(id) ?? (await LoadAggregateAsync(id, ct).ConfigureAwait(false))?.Contract,
                journals[id],
                runs[id],
                runs[id].SelectMany(run => results[run.ReconciliationRunId]).ToArray(),
                projections[id]);
        }

        return evidence;
    }

    public async Task<IReadOnlyDictionary<Guid, LoanObligationEvidence>> ReadObligationEvidenceAsync(
        IReadOnlyCollection<Guid> loanIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(loanIds);
        var evidence = new Dictionary<Guid, LoanObligationEvidence>();
        var ids = loanIds.Distinct().ToArray();
        var contracts = await _stateStore.LoadContractProjectionsAsync(ids, ct).ConfigureAwait(false);
        var projections = await _operationsStore.GetProjectionRunsByLoanAsync(ids, ct).ConfigureAwait(false);
        var transactions = await _operationsStore.GetCashTransactionsByLoanAsync(ids, ct).ConfigureAwait(false);
        var allocations = await _operationsStore.GetPaymentAllocationsByLoanAsync(ids, ct).ConfigureAwait(false);
        var histories = await _stateStore.GetHistoriesAsync(ids, ct).ConfigureAwait(false);
        var runs = await _operationsStore.GetReconciliationRunsByLoanAsync(ids, ct).ConfigureAwait(false);

        var basis = ids.ToDictionary(static id => id, id => LoanObligationFulfillmentReader.BasisRuns(projections[id]));
        var flows = await _operationsStore.GetProjectedCashFlowsByRunAsync(
            basis.Values.SelectMany(static run => run).ToArray(), ct).ConfigureAwait(false);
        var latest = ids.ToDictionary(static id => id, id => LoanObligationFulfillmentReader.LatestReconciliation(id, runs[id]));
        var latestIds = latest.Values.OfType<ReconciliationRunDto>().Select(static run => run.ReconciliationRunId).ToArray();
        var results = await _operationsStore.GetReconciliationResultsByRunAsync(latestIds, ct).ConfigureAwait(false);
        var exceptions = latestIds.Length == 0
            ? []
            : await _operationsStore.GetReconciliationExceptionsAsync(ct).ConfigureAwait(false);

        foreach (var id in ids)
        {
            var loan = contracts.GetValueOrDefault(id) ?? (await LoadAggregateAsync(id, ct).ConfigureAwait(false))?.Contract;
            if (loan is null)
            {
                continue;
            }

            var reconciliation = latest[id];
            evidence[id] = new LoanObligationEvidence(
                loan,
                projections[id],
                basis[id].ToDictionary(static run => run, run => flows[run]),
                transactions[id],
                allocations[id],
                histories[id],
                reconciliation,
                reconciliation is null ? [] : results[reconciliation.ReconciliationRunId],
                reconciliation is null ? [] : exceptions);
        }

        return evidence;
    }
}
