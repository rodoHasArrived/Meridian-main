using Meridian.Contracts.DirectLending;
using Meridian.Storage.DirectLending;

namespace Meridian.Application.DirectLending;

/// <summary>
/// Reads durable loan projections and reconstructs loan state from retained history.
/// </summary>
public sealed partial class PostgresDirectLendingQueryService : IDirectLendingQueryService
{
    private readonly IDirectLendingStateStore _stateStore;
    private readonly IDirectLendingOperationsStore _operationsStore;
    private readonly DirectLendingEventRebuilder _rebuilder;

    public PostgresDirectLendingQueryService(
        IDirectLendingStateStore stateStore,
        IDirectLendingOperationsStore operationsStore,
        DirectLendingEventRebuilder rebuilder)
    {
        _stateStore = stateStore;
        _operationsStore = operationsStore;
        _rebuilder = rebuilder;
    }

    // Statement previews and pre-claim checks must never repair a projection or write a snapshot.
    internal Task<IReadOnlyList<Guid>> StatementLoanIdsAsync(CancellationToken ct) =>
        _operationsStore.GetLoanIdsAsync(ct);

    internal async Task<LoanAggregateSnapshotDto?> ReadStatementLoanAsync(Guid loanId, CancellationToken ct)
    {
        var stored = await _stateStore.LoadAsync(loanId, ct).ConfigureAwait(false);
        return stored == null ? null : new(stored.LoanId, stored.AggregateVersion, stored.Contract, stored.Servicing);
    }

    public async Task<LoanContractDetailDto?> GetLoanAsync(Guid loanId, CancellationToken ct = default)
    {
        var projected = await _stateStore.LoadContractProjectionAsync(loanId, ct).ConfigureAwait(false);
        if (projected is not null)
        {
            return projected;
        }

        var stored = await LoadAggregateAsync(loanId, ct).ConfigureAwait(false);
        return stored?.Contract;
    }

    public async Task<LoanContractDetailDto?> GetContractProjectionAsync(Guid loanId, CancellationToken ct = default)
    {
        var projected = await _stateStore.LoadContractProjectionAsync(loanId, ct).ConfigureAwait(false);
        if (projected is not null)
        {
            return projected;
        }

        var rebuilt = await LoadAggregateAsync(loanId, ct).ConfigureAwait(false);
        return rebuilt?.Contract;
    }

    public async Task<LoanAggregateSnapshotDto?> RebuildStateFromHistoryAsync(Guid loanId, CancellationToken ct = default)
    {
        const int maximumAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            var history = await _stateStore.GetHistoryAsync(loanId, ct).ConfigureAwait(false);
            var rebuilt = _rebuilder.Rebuild(loanId, history);
            if (rebuilt is null)
            {
                return null;
            }

            try
            {
                await _stateStore.SaveStateAsync(loanId, rebuilt.AggregateVersion, rebuilt.Contract, rebuilt.Servicing, ct).ConfigureAwait(false);
                return new LoanAggregateSnapshotDto(rebuilt.LoanId, rebuilt.AggregateVersion, rebuilt.Contract, rebuilt.Servicing);
            }
            catch (DirectLendingCommandException exception) when (
                exception.Error.Code == DirectLendingErrorCode.ConcurrencyConflict && attempt < maximumAttempts)
            {
                // A posting committed after the history was read. Rebuild from the longer history.
            }
        }
    }

    public Task<IReadOnlyList<LoanEventLineageDto>> GetHistoryAsync(Guid loanId, CancellationToken ct = default)
        => _stateStore.GetHistoryAsync(loanId, ct);

    public async Task<IReadOnlyList<LoanTermsVersionDto>> GetTermsVersionsAsync(Guid loanId, CancellationToken ct = default)
    {
        var projected = await _stateStore.LoadTermsVersionProjectionsAsync(loanId, ct).ConfigureAwait(false);
        if (projected.Count > 0)
        {
            return projected;
        }

        var stored = await LoadAggregateAsync(loanId, ct).ConfigureAwait(false);
        return stored is null
            ? []
            : stored.Contract.TermsVersions.OrderByDescending(static item => item.VersionNumber).ToArray();
    }

    public async Task<IReadOnlyList<LoanTermsVersionDto>> GetTermsVersionProjectionsAsync(Guid loanId, CancellationToken ct = default)
    {
        var projected = await _stateStore.LoadTermsVersionProjectionsAsync(loanId, ct).ConfigureAwait(false);
        if (projected.Count > 0)
        {
            return projected;
        }

        var rebuilt = await LoadAggregateAsync(loanId, ct).ConfigureAwait(false);
        return rebuilt is null
            ? []
            : rebuilt.Contract.TermsVersions.OrderByDescending(static item => item.VersionNumber).ToArray();
    }

    public async Task<LoanServicingStateDto?> GetServicingStateAsync(Guid loanId, CancellationToken ct = default)
    {
        var projected = await _stateStore.LoadServicingProjectionAsync(loanId, ct).ConfigureAwait(false);
        if (projected is not null)
        {
            return projected;
        }

        var stored = await LoadAggregateAsync(loanId, ct).ConfigureAwait(false);
        return stored?.Servicing;
    }

    public async Task<LoanServicingStateDto?> GetServicingProjectionAsync(Guid loanId, CancellationToken ct = default)
    {
        var projected = await _stateStore.LoadServicingProjectionAsync(loanId, ct).ConfigureAwait(false);
        if (projected is not null)
        {
            return projected;
        }

        var rebuilt = await LoadAggregateAsync(loanId, ct).ConfigureAwait(false);
        return rebuilt?.Servicing;
    }

    public async Task<IReadOnlyList<DrawdownLotDto>> GetDrawdownLotProjectionsAsync(Guid loanId, CancellationToken ct = default)
    {
        var projected = await _stateStore.LoadDrawdownLotProjectionsAsync(loanId, ct).ConfigureAwait(false);
        if (projected.Count > 0)
        {
            return projected;
        }

        var rebuilt = await LoadAggregateAsync(loanId, ct).ConfigureAwait(false);
        return rebuilt is null ? [] : rebuilt.Servicing.DrawdownLots.OrderBy(static item => item.DrawdownDate).ToArray();
    }

    public async Task<IReadOnlyList<ServicingRevisionDto>> GetServicingRevisionProjectionsAsync(Guid loanId, CancellationToken ct = default)
    {
        var projected = await _stateStore.LoadServicingRevisionProjectionsAsync(loanId, ct).ConfigureAwait(false);
        if (projected.Count > 0)
        {
            return projected;
        }

        var rebuilt = await LoadAggregateAsync(loanId, ct).ConfigureAwait(false);
        return rebuilt is null ? [] : rebuilt.Servicing.RevisionHistory.OrderByDescending(static item => item.RevisionNumber).ToArray();
    }

    public async Task<IReadOnlyList<DailyAccrualEntryDto>> GetAccrualEntryProjectionsAsync(Guid loanId, CancellationToken ct = default)
    {
        var projected = await _stateStore.LoadAccrualEntryProjectionsAsync(loanId, ct).ConfigureAwait(false);
        if (projected.Count > 0)
        {
            return projected;
        }

        var rebuilt = await LoadAggregateAsync(loanId, ct).ConfigureAwait(false);
        return rebuilt is null ? [] : rebuilt.Servicing.AccrualEntries.OrderByDescending(static item => item.AccrualDate).ToArray();
    }

    public Task<IReadOnlyList<CashTransactionDto>> GetCashTransactionsAsync(Guid loanId, CancellationToken ct = default)
        => _operationsStore.GetCashTransactionsAsync(loanId, ct);

    public Task<IReadOnlyList<PaymentAllocationDto>> GetPaymentAllocationsAsync(Guid loanId, CancellationToken ct = default)
        => _operationsStore.GetPaymentAllocationsAsync(loanId, ct);

    public Task<IReadOnlyList<FeeBalanceDto>> GetFeeBalancesAsync(Guid loanId, CancellationToken ct = default)
        => _operationsStore.GetFeeBalancesAsync(loanId, ct);

    public Task<IReadOnlyList<ProjectionRunDto>> GetProjectionsAsync(Guid loanId, CancellationToken ct = default)
        => _operationsStore.GetProjectionRunsAsync(loanId, ct);

    public Task<IReadOnlyList<ProjectedCashFlowDto>> GetProjectedCashFlowsAsync(Guid projectionRunId, CancellationToken ct = default)
        => _operationsStore.GetProjectedCashFlowsAsync(projectionRunId, ct);

    public Task<IReadOnlyList<JournalEntryDto>> GetJournalsAsync(Guid loanId, CancellationToken ct = default)
        => _operationsStore.GetJournalEntriesAsync(loanId, ct);

    public Task<IReadOnlyList<ReconciliationRunDto>> GetReconciliationRunsAsync(Guid loanId, CancellationToken ct = default)
        => _operationsStore.GetReconciliationRunsAsync(loanId, ct);

    public Task<IReadOnlyList<ReconciliationResultDto>> GetReconciliationResultsAsync(Guid reconciliationRunId, CancellationToken ct = default)
        => _operationsStore.GetReconciliationResultsAsync(reconciliationRunId, ct);

    public Task<IReadOnlyList<ReconciliationExceptionDto>> GetReconciliationExceptionsAsync(CancellationToken ct = default)
        => _operationsStore.GetReconciliationExceptionsAsync(ct);

    public Task<ReconciliationExceptionDto?> ResolveReconciliationExceptionAsync(Guid exceptionId, ResolveReconciliationExceptionRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return DirectLendingServiceSupport.ValidateExceptionResolution(request) is { } invalid
            ? throw new DirectLendingCommandException(invalid)
            : _operationsStore.ResolveReconciliationExceptionAsync(exceptionId, request.ResolutionNote, request.AssignedTo, ct);
    }

    public Task<ServicerReportBatchDto?> GetServicerReportBatchAsync(Guid batchId, CancellationToken ct = default)
        => _operationsStore.GetServicerBatchAsync(batchId, ct);

    public Task<IReadOnlyList<ServicerPositionReportLineDto>> GetServicerPositionLinesAsync(Guid batchId, CancellationToken ct = default)
        => _operationsStore.GetServicerPositionLinesAsync(batchId, ct);

    public Task<IReadOnlyList<ServicerTransactionReportLineDto>> GetServicerTransactionLinesAsync(Guid batchId, CancellationToken ct = default)
        => _operationsStore.GetServicerTransactionLinesAsync(batchId, ct);

    public Task<IReadOnlyList<RebuildCheckpointDto>> GetRebuildCheckpointsAsync(CancellationToken ct = default)
        => _operationsStore.GetCheckpointsAsync(ct);

    public async Task<PersistedDirectLendingState?> LoadAggregateAsync(Guid loanId, CancellationToken ct = default)
    {
        var stored = await _stateStore.LoadAsync(loanId, ct).ConfigureAwait(false);
        if (stored is not null)
        {
            return stored;
        }

        var history = await _stateStore.GetHistoryAsync(loanId, ct).ConfigureAwait(false);
        var rebuilt = _rebuilder.Rebuild(loanId, history);
        if (rebuilt is null)
        {
            return null;
        }

        try
        {
            await _stateStore.SaveStateAsync(loanId, rebuilt.AggregateVersion, rebuilt.Contract, rebuilt.Servicing, ct).ConfigureAwait(false);
        }
        catch (DirectLendingCommandException exception) when (exception.Error.Code == DirectLendingErrorCode.ConcurrencyConflict)
        {
            // Another request stored this or a newer version after the first read. Answer with it.
            if (await _stateStore.LoadAsync(loanId, ct).ConfigureAwait(false) is { } current)
                return current;
            throw;
        }

        return rebuilt;
    }

    public async Task<LoanPortfolioSummaryDto> GetPortfolioSummaryAsync(CancellationToken ct = default)
    {
        var loanIds = await _operationsStore.GetLoanIdsAsync(ct).ConfigureAwait(false);

        var summaries = new List<LoanSummaryDto>(loanIds.Count);
        var collateral = new List<CollateralDto>();
        foreach (var ids in loanIds.Chunk(IDirectLendingBookEvidenceReader.LoansPerRead))
        {
            var stored = await _stateStore.LoadManyAsync(ids, ct).ConfigureAwait(false);
            foreach (var loanId in ids)
            {
                // The narrow servicing projection omits collateral. Read the retained
                // aggregate so balances and appraisals come from the same stored version.
                var aggregate = stored.GetValueOrDefault(loanId) ?? await LoadAggregateAsync(loanId, ct).ConfigureAwait(false);
                if (aggregate is null)
                {
                    continue;
                }

                var contract = aggregate.Contract;
                var servicing = aggregate.Servicing;
                collateral.AddRange(servicing.Collateral ?? []);

                summaries.Add(new LoanSummaryDto(
                    loanId,
                    contract.FacilityName,
                    contract.Borrower.BorrowerId,
                    contract.Borrower.BorrowerName,
                    contract.Status,
                    contract.CurrentTerms.BaseCurrency,
                    contract.CurrentTerms.CommitmentAmount,
                    servicing.Balances.PrincipalOutstanding,
                    servicing.Balances.InterestAccruedUnpaid,
                    servicing.Balances.PenaltyAccruedUnpaid,
                    servicing.AvailableToDraw,
                    contract.CurrentTerms.OriginationDate,
                    contract.CurrentTerms.MaturityDate,
                    servicing.LastAccrualDate,
                    servicing.LastPaymentDate,
                    servicing.Balances.PrepaidInterest,
                    servicing.Balances.UnappliedCash));
            }
        }

        return LoanPortfolioSummaryBuilder.Build(summaries, collateral);
    }
}
