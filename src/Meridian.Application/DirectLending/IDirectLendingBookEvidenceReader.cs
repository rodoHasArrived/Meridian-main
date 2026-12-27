using Meridian.Contracts.DirectLending;

namespace Meridian.Application.DirectLending;

/// <summary>
/// Reads the evidence behind whole-book screens for many loans at once. A direct-lending service that
/// implements it is asked for a group of loans in one call; any other is read loan by loan. Both give
/// the same evidence.
/// </summary>
public interface IDirectLendingBookEvidenceReader
{
    /// <summary>
    /// Loans to ask for in one call. Bounds how much history is held in memory at once, and how many
    /// loans are read again when one of them cannot be read.
    /// </summary>
    const int LoansPerRead = 50;

    /// <summary>Every requested loan has an entry. A loan that is not retained has no contract or servicing.</summary>
    Task<IReadOnlyDictionary<Guid, LoanOperationsEvidence>> ReadOperationsEvidenceAsync(IReadOnlyCollection<Guid> loanIds, CancellationToken ct = default);

    /// <summary>A loan that is not retained has no entry.</summary>
    Task<IReadOnlyDictionary<Guid, LoanObligationEvidence>> ReadObligationEvidenceAsync(IReadOnlyCollection<Guid> loanIds, CancellationToken ct = default);
}

/// <summary>What the operations screen reads about one loan.</summary>
public sealed record LoanOperationsEvidence(
    LoanServicingStateDto? Servicing,
    LoanContractDetailDto? Contract,
    IReadOnlyList<JournalEntryDto> Journals,
    IReadOnlyList<ReconciliationRunDto> ReconciliationRuns,
    IReadOnlyList<ReconciliationResultDto> ReconciliationResults,
    IReadOnlyList<ProjectionRunDto> Projections)
{
    public static async Task<LoanOperationsEvidence> ReadAsync(IDirectLendingService service, Guid loanId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(service);
        var servicing = await service.GetServicingStateAsync(loanId, ct).ConfigureAwait(false);
        var contract = await service.GetLoanAsync(loanId, ct).ConfigureAwait(false);
        var journals = await service.GetJournalsAsync(loanId, ct).ConfigureAwait(false);
        var runs = await service.GetReconciliationRunsAsync(loanId, ct).ConfigureAwait(false);
        var projections = await service.GetProjectionsAsync(loanId, ct).ConfigureAwait(false);
        var results = new List<ReconciliationResultDto>();
        foreach (var run in runs)
        {
            results.AddRange(await service.GetReconciliationResultsAsync(run.ReconciliationRunId, ct).ConfigureAwait(false));
        }

        return new LoanOperationsEvidence(servicing, contract, journals, runs, results, projections);
    }
}

/// <summary>
/// What the obligation view reads about one loan. <paramref name="FlowsByRun"/> holds the current
/// projection run and the prior-terms run; the reconciliation results and exceptions are read only
/// when the loan has a latest reconciliation run.
/// </summary>
public sealed record LoanObligationEvidence(
    LoanContractDetailDto Loan,
    IReadOnlyList<ProjectionRunDto> ProjectionRuns,
    IReadOnlyDictionary<Guid, IReadOnlyList<ProjectedCashFlowDto>> FlowsByRun,
    IReadOnlyList<CashTransactionDto> Transactions,
    IReadOnlyList<PaymentAllocationDto> Allocations,
    IReadOnlyList<LoanEventLineageDto> History,
    ReconciliationRunDto? LatestReconciliation,
    IReadOnlyList<ReconciliationResultDto> LatestResults,
    IReadOnlyList<ReconciliationExceptionDto> Exceptions);
