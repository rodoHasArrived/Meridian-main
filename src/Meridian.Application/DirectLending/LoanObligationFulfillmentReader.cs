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
        foreach (var runId in BasisRuns(runs))
            flowsByRun[runId] = await service.GetProjectedCashFlowsAsync(runId, ct).ConfigureAwait(false);

        var transactions = await service.GetCashTransactionsAsync(loanId, ct).ConfigureAwait(false);
        var allocations = await service.GetPaymentAllocationsAsync(loanId, ct).ConfigureAwait(false);
        var history = await service.GetHistoryAsync(loanId, ct).ConfigureAwait(false);
        var latest = LatestReconciliation(loanId, await service.GetReconciliationRunsAsync(loanId, ct).ConfigureAwait(false));
        IReadOnlyList<ReconciliationResultDto> results = [];
        IReadOnlyList<ReconciliationExceptionDto> exceptions = [];
        if (latest is not null)
        {
            results = await service.GetReconciliationResultsAsync(latest.ReconciliationRunId, ct).ConfigureAwait(false);
            exceptions = await service.GetReconciliationExceptionsAsync(ct).ConfigureAwait(false);
        }

        return Compose(
            new LoanObligationEvidence(loan, runs, flowsByRun, transactions, allocations, history, latest, results, exceptions),
            loanId, asOf, horizonDays, generatedAt);
    }

    /// <summary>Composes the view from evidence already read. Pure: the same evidence always gives the same view.</summary>
    internal static LoanObligationFulfillmentDto Compose(
        LoanObligationEvidence evidence, Guid loanId, DateOnly asOf, int horizonDays, DateTimeOffset generatedAt)
    {
        var current = LoanCashReconciliation.CurrentProjectionRun(evidence.ProjectionRuns);
        var reconciliation = ComposeReconciliation(evidence, current?.ProjectionRunId);
        var warnings = new List<string>();
        if (reconciliation is { UsesCurrentProjection: false })
            warnings.Add("The latest reconciliation run used a different projection run than these obligations. Re-run reconciliation before relying on its results.");

        return LoanCashReconciliation.BuildFulfillment(new LoanCashReconciliation.FulfillmentInputs(
            loanId, evidence.Loan.FacilityName, asOf, horizonDays, generatedAt, evidence.Loan.CurrentTerms.BaseCurrency,
            evidence.ProjectionRuns, evidence.FlowsByRun, evidence.Transactions, evidence.Allocations, evidence.History, reconciliation, warnings));
    }

    /// <summary>The projection runs whose flows the view needs: the current one and, when retained, the prior-terms one.</summary>
    internal static IReadOnlyList<Guid> BasisRuns(IReadOnlyList<ProjectionRunDto> runs)
    {
        var current = LoanCashReconciliation.CurrentProjectionRun(runs);
        if (current is null)
            return [];
        return LoanCashReconciliation.PriorTermsProjectionRun(runs, current) is { } prior
            ? [current.ProjectionRunId, prior.ProjectionRunId]
            : [current.ProjectionRunId];
    }

    internal static ReconciliationRunDto? LatestReconciliation(Guid loanId, IReadOnlyList<ReconciliationRunDto> runs) =>
        runs.Where(run => run.LoanId == loanId)
            .OrderByDescending(static run => run.RequestedAt).ThenByDescending(static run => run.ReconciliationRunId).FirstOrDefault();

    private static LoanObligationReconciliationContextDto? ComposeReconciliation(LoanObligationEvidence evidence, Guid? currentProjectionRunId)
    {
        if (evidence.LatestReconciliation is not { } latest)
            return null;
        var results = evidence.LatestResults;
        var cashResults = results.Where(static result => result.MeasurementKind is null || result.MeasurementKind.StartsWith("cash", StringComparison.Ordinal)).ToArray();
        var resultIds = results.Select(static result => result.ReconciliationResultId).ToHashSet();
        var open = evidence.Exceptions.Count(exception => resultIds.Contains(exception.ReconciliationResultId)
            && !string.Equals(exception.Status, "Resolved", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(exception.Status, "Closed", StringComparison.OrdinalIgnoreCase));
        return new(latest.ReconciliationRunId, latest.ProjectionRunId, latest.AsOfDate, latest.Status, latest.RequestedAt,
            cashResults.Count(static result => result.MatchStatus == "Matched"),
            cashResults.Count(static result => result.MatchStatus != "Matched"),
            open,
            currentProjectionRunId is not null && latest.ProjectionRunId == currentProjectionRunId);
    }
}
