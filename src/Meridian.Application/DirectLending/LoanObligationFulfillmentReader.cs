using Meridian.Contracts.DirectLending;

namespace Meridian.Application.DirectLending;

/// <summary>
/// Reads one loan's retained projection runs, receipts, allocations, history and latest
/// reconciliation run through <see cref="IDirectLendingService"/> and composes the obligation
/// fulfillment view. Read-only: it never requests a projection, runs a reconciliation, opens a
/// case or posts a journal.
/// </summary>
public static class LoanObligationFulfillmentReader
{
    public const int DefaultHorizonDays = 90;

    public static async Task<LoanObligationFulfillmentDto?> ReadAsync(
        IDirectLendingService service, Guid loanId, DateOnly asOf, int horizonDays, DateTimeOffset generatedAt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(service);
        var loan = await service.GetLoanAsync(loanId, ct).ConfigureAwait(false);
        if (loan is null)
            return null;

        var runs = await service.GetProjectionsAsync(loanId, ct).ConfigureAwait(false);
        var flowsByRun = new Dictionary<Guid, IReadOnlyList<ProjectedCashFlowDto>>();
        var current = LoanCashReconciliation.CurrentProjectionRun(runs);
        if (current is not null)
        {
            flowsByRun[current.ProjectionRunId] = await service.GetProjectedCashFlowsAsync(current.ProjectionRunId, ct).ConfigureAwait(false);
            if (LoanCashReconciliation.PriorTermsProjectionRun(runs, current) is { } prior)
                flowsByRun[prior.ProjectionRunId] = await service.GetProjectedCashFlowsAsync(prior.ProjectionRunId, ct).ConfigureAwait(false);
        }

        var transactions = await service.GetCashTransactionsAsync(loanId, ct).ConfigureAwait(false);
        var allocations = await service.GetPaymentAllocationsAsync(loanId, ct).ConfigureAwait(false);
        var history = await service.GetHistoryAsync(loanId, ct).ConfigureAwait(false);
        var reconciliation = await ReadReconciliationAsync(service, loanId, current?.ProjectionRunId, ct).ConfigureAwait(false);
        var warnings = new List<string>();
        if (reconciliation is { UsesCurrentProjection: false })
            warnings.Add("The latest reconciliation run used a different projection run than these obligations. Re-run reconciliation before relying on its results.");

        return LoanCashReconciliation.BuildFulfillment(new LoanCashReconciliation.FulfillmentInputs(
            loanId, loan.FacilityName, asOf, horizonDays, generatedAt, loan.CurrentTerms.BaseCurrency,
            runs, flowsByRun, transactions, allocations, history, reconciliation, warnings));
    }

    private static async Task<LoanObligationReconciliationContextDto?> ReadReconciliationAsync(
        IDirectLendingService service, Guid loanId, Guid? currentProjectionRunId, CancellationToken ct)
    {
        var runs = await service.GetReconciliationRunsAsync(loanId, ct).ConfigureAwait(false);
        var latest = runs.Where(run => run.LoanId == loanId)
            .OrderByDescending(static run => run.RequestedAt).ThenByDescending(static run => run.ReconciliationRunId).FirstOrDefault();
        if (latest is null)
            return null;
        var results = await service.GetReconciliationResultsAsync(latest.ReconciliationRunId, ct).ConfigureAwait(false);
        var cashResults = results.Where(static result => result.MeasurementKind is null || result.MeasurementKind.StartsWith("cash", StringComparison.Ordinal)).ToArray();
        var resultIds = results.Select(static result => result.ReconciliationResultId).ToHashSet();
        var exceptions = await service.GetReconciliationExceptionsAsync(ct).ConfigureAwait(false);
        var open = exceptions.Count(exception => resultIds.Contains(exception.ReconciliationResultId)
            && !string.Equals(exception.Status, "Resolved", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(exception.Status, "Closed", StringComparison.OrdinalIgnoreCase));
        return new(latest.ReconciliationRunId, latest.ProjectionRunId, latest.AsOfDate, latest.Status, latest.RequestedAt,
            cashResults.Count(static result => result.MatchStatus == "Matched"),
            cashResults.Count(static result => result.MatchStatus != "Matched"),
            open,
            currentProjectionRunId is not null && latest.ProjectionRunId == currentProjectionRunId);
    }
}
