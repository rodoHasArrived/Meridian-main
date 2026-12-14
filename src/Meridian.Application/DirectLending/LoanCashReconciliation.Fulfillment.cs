using Meridian.Contracts.DirectLending;

namespace Meridian.Application.DirectLending;

/// <summary>
/// Obligation fulfillment: how much of each projected obligation the retained receipts cover.
/// Unlike <see cref="Match"/>, which pairs one projected flow with one receipt, this view lets
/// several receipts cover one obligation and keeps the remainder outstanding. It reads the same
/// receipt slices as matching and changes nothing.
/// </summary>
public static partial class LoanCashReconciliation
{
    /// <summary>The attribution methodology reported with every fulfillment view.</summary>
    public const string FulfillmentAttributionMethod = "oldest-due-first-by-component-and-currency/v1";

    /// <summary>Retained inputs for one loan's obligation fulfillment view.</summary>
    public sealed record FulfillmentInputs(
        Guid LoanId,
        string? FacilityName,
        DateOnly AsOf,
        int HorizonDays,
        DateTimeOffset GeneratedAt,
        CurrencyCode? LoanCurrency,
        IReadOnlyList<ProjectionRunDto> ProjectionRuns,
        IReadOnlyDictionary<Guid, IReadOnlyList<ProjectedCashFlowDto>> FlowsByRun,
        IReadOnlyList<CashTransactionDto> Transactions,
        IReadOnlyList<PaymentAllocationDto> Allocations,
        IReadOnlyList<LoanEventLineageDto> History,
        LoanObligationReconciliationContextDto? Reconciliation = null,
        IReadOnlyList<string>? AdditionalWarnings = null);

    /// <summary>Chooses the completed run whose flows are the current obligations.</summary>
    public static ProjectionRunDto? CurrentProjectionRun(IReadOnlyList<ProjectionRunDto> runs) =>
        runs.Where(static run => run.Status == ProjectionRunStatus.Completed)
            .OrderByDescending(static run => run.GeneratedAt).ThenByDescending(static run => run.ProjectionRunId).FirstOrDefault();

    /// <summary>
    /// The most recent earlier completed (or since superseded) run produced under different terms, so an
    /// amendment's original expectation stays inspectable beside the revised one.
    /// </summary>
    public static ProjectionRunDto? PriorTermsProjectionRun(IReadOnlyList<ProjectionRunDto> runs, ProjectionRunDto current) =>
        runs.Where(run => run.ProjectionRunId != current.ProjectionRunId && run.GeneratedAt <= current.GeneratedAt
                && run.Status is ProjectionRunStatus.Completed or ProjectionRunStatus.Superseded
                && (run.LoanTermsVersion != current.LoanTermsVersion || !string.Equals(run.TermsHash, current.TermsHash, StringComparison.Ordinal)))
            .OrderByDescending(static run => run.GeneratedAt).ThenByDescending(static run => run.ProjectionRunId).FirstOrDefault();

    public static LoanObligationFulfillmentDto BuildFulfillment(FulfillmentInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        if (inputs.HorizonDays is < 0 or > DirectLendingServicingScheduleSupport.MaxPreviewDays)
            throw new ArgumentOutOfRangeException(nameof(inputs), "The horizon must be between 0 and 3660 calendar days.");
        var warnings = new List<string>(inputs.AdditionalWarnings ?? []);
        var current = CurrentProjectionRun(inputs.ProjectionRuns);
        if (current is null)
        {
            return Unavailable(inputs, warnings, inputs.ProjectionRuns.Count == 0
                ? "No projection run is retained for this loan. Request a projection before obligations can be shown."
                : "No retained projection run for this loan completed. Obligations stay unavailable rather than estimated.");
        }

        if (inputs.ProjectionRuns.Any(run => run.GeneratedAt > current.GeneratedAt && run.Status is ProjectionRunStatus.Requested or ProjectionRunStatus.Failed))
            warnings.Add("A newer projection run did not complete. Obligations come from the earlier completed run shown as the basis.");

        var windowEnd = inputs.AsOf.AddDays(inputs.HorizonDays);
        var currentFlows = Flows(inputs, current.ProjectionRunId)
            .Where(flow => flow.DueDate <= windowEnd)
            .OrderBy(static flow => flow.DueDate).ThenBy(static flow => flow.FlowSequenceNumber).ThenBy(static flow => flow.ProjectedCashFlowId)
            .ToArray();

        // Receipts: each retained transaction once; reversed receipts and probable duplicate intake are
        // listed but never counted, so they cannot discharge an obligation.
        var unattributed = new List<LoanObligationUnattributedReceiptDto>();
        var distinct = inputs.Transactions.Where(cash => cash.LoanId == inputs.LoanId)
            .DistinctBy(static cash => cash.CashTransactionId)
            .OrderBy(static cash => cash.SettlementDate).ThenBy(static cash => cash.RecordedAt).ThenBy(static cash => cash.CashTransactionId)
            .ToArray();
        foreach (var voided in distinct.Where(cash => cash.IsVoided && DirectLendingServiceSupport.IsIncomingReceipt(cash) && cash.SettlementDate <= inputs.AsOf))
            unattributed.Add(new(voided.CashTransactionId, null, null, voided.SettlementDate, voided.Currency.ToString(), voided.Amount,
                "Reversed", "The receipt was voided. Its record is retained, and it covers no obligation.", voided.ExternalRef));
        var counted = new List<CashTransactionDto>();
        foreach (var cash in EligibleReceipts(inputs.LoanId, inputs.AsOf, distinct))
        {
            var original = counted.FirstOrDefault(earlier => IsProbableDuplicate(earlier, cash));
            if (original is null)
            {
                counted.Add(cash);
                continue;
            }
            unattributed.Add(new(cash.CashTransactionId, null, null, cash.SettlementDate, cash.Currency.ToString(), cash.Amount, "PossibleDuplicate",
                $"Same external reference, amount, currency and settlement date as receipt {original.CashTransactionId:D}. It covers no obligation until the intake is reviewed.",
                cash.ExternalRef));
        }

        var candidates = BuildCandidates(inputs.LoanId, inputs.AsOf, counted, inputs.Allocations);
        var heldCashFailure = ReassignHeldCash(candidates, inputs.LoanId, inputs.AsOf, inputs.GeneratedAt, inputs.History, inputs.LoanCurrency);
        if (heldCashFailure is not null)
            warnings.Add($"{heldCashFailure} Held unapplied cash is excluded from coverage.");

        // Group obligations by component and currency; attribute slices oldest-due-first within each group.
        var states = currentFlows.Select(flow => new ObligationState(flow, ComponentOf(flow.FlowType))).ToArray();
        var excessByGroup = new Dictionary<(string Component, string Currency), decimal>();
        foreach (var slice in candidates.OrderBy(static payment => payment.MatchDate).ThenBy(static payment => payment.Cash.RecordedAt)
                     .ThenBy(static payment => payment.Cash.CashTransactionId).ThenBy(static payment => payment.AllocationId))
        {
            var currency = slice.Cash.Currency.ToString();
            var reason = slice.TargetType switch
            {
                null or "Unallocated" => "Unallocated",
                "InvalidAllocation" => "InvalidAllocation",
                "UnsupportedAllocation" => "UnsupportedAllocation",
                "RetainedExcess" => "HeldAsUnapplied",
                _ => null
            };
            if (reason is not null)
            {
                unattributed.Add(new(slice.Cash.CashTransactionId, slice.AllocationId, null, slice.MatchDate, currency, slice.Amount, reason,
                    UnattributedDetail(reason), slice.Cash.ExternalRef));
                continue;
            }

            var remaining = slice.Amount;
            foreach (var state in states.Where(state => state.Component == slice.TargetType && state.Currency == currency && state.Outstanding > 0m))
            {
                var take = Math.Min(remaining, state.Outstanding);
                state.Slices.Add(new(slice.Cash.CashTransactionId, slice.AllocationId, slice.MatchDate, take,
                    slice.FundingSources.Count > 0 ? "HeldCashApplication" : "Receipt", slice.Cash.ExternalRef));
                remaining -= take;
                if (remaining == 0m)
                    break;
            }
            if (remaining <= 0m)
                continue;

            var groupHasObligation = states.Any(state => state.Component == slice.TargetType && state.Currency == currency);
            var otherCurrency = !groupHasObligation && states.Any(state => state.Component == slice.TargetType);
            var excessReason = groupHasObligation ? "ExceedsExpected" : otherCurrency ? "CurrencyMismatch" : "NoObligationInWindow";
            if (groupHasObligation)
                excessByGroup[(slice.TargetType!, currency)] = excessByGroup.GetValueOrDefault((slice.TargetType!, currency)) + remaining;
            unattributed.Add(new(slice.Cash.CashTransactionId, slice.AllocationId, slice.TargetType, slice.MatchDate, currency, remaining, excessReason,
                excessReason switch
                {
                    "ExceedsExpected" => "Received beyond every obligation for this component in the window. The excess is kept explicit and not moved to another obligation.",
                    "CurrencyMismatch" => "Obligations for this component are in another currency. Amounts in different currencies are never combined.",
                    _ => "No obligation for this component falls in the window. It may relate to a later due date."
                }, slice.Cash.ExternalRef));
        }

        // Amendment continuity: the prior terms' expectation for the same component, date and currency.
        var prior = PriorTermsProjectionRun(inputs.ProjectionRuns, current);
        var priorByKey = prior is null ? null : Flows(inputs, prior.ProjectionRunId)
            .Where(flow => flow.DueDate <= windowEnd)
            .GroupBy(flow => (Component: ComponentOf(flow.FlowType), flow.DueDate, Currency: flow.Currency.ToString()))
            .ToDictionary(static group => group.Key, static group => group.ToArray());
        var currentKeys = states.GroupBy(static state => (state.Component, state.Flow.DueDate, state.Currency))
            .ToDictionary(static group => group.Key, static group => group.Sum(static state => state.Flow.Amount));
        var retired = priorByKey is null ? [] : priorByKey.Where(pair => !currentKeys.ContainsKey(pair.Key))
            .SelectMany(static pair => pair.Value)
            .OrderBy(static flow => flow.DueDate).ThenBy(static flow => flow.FlowSequenceNumber)
            .Select(flow => new LoanObligationRetiredDto(flow.ProjectedCashFlowId, flow.ProjectionRunId, flow.FlowType, flow.DueDate, flow.Currency.ToString(), flow.Amount))
            .ToArray();

        var obligations = states.Select(state =>
        {
            var key = (state.Component, state.Flow.DueDate, state.Currency);
            decimal? priorAmount = priorByKey is not null && priorByKey.TryGetValue(key, out var priorFlows)
                && priorFlows.Sum(static flow => flow.Amount) != currentKeys[key] ? priorFlows.Sum(static flow => flow.Amount) : null;
            return state.ToDto(inputs.AsOf, priorAmount);
        }).ToArray();

        var totals = obligations.GroupBy(static obligation => (obligation.Component, obligation.Currency))
            .OrderBy(static group => group.Key.Component, StringComparer.Ordinal).ThenBy(static group => group.Key.Currency, StringComparer.Ordinal)
            .Select(group => new LoanObligationComponentTotalDto(group.Key.Component, group.Key.Currency, group.Count(),
                group.Sum(static item => item.ExpectedAmount), group.Sum(static item => item.AttributedAmount),
                group.Sum(static item => item.OutstandingAmount),
                group.Where(item => item.DueDate < inputs.AsOf).Sum(static item => item.OutstandingAmount),
                excessByGroup.GetValueOrDefault((group.Key.Component, group.Key.Currency))))
            .ToArray();

        var status = warnings.Count > 0 ? "Partial" : "Current";
        var pastDue = obligations.Count(static item => item.TimingStatus == "PastDue" && item.OutstandingAmount > 0m);
        var detail = obligations.Length == 0
            ? "No obligation in the current projection run falls in this window."
            : $"{obligations.Length} obligation(s) in the window; {pastDue} past due with an amount outstanding. Coverage is attributed from retained receipts only.";
        return new(inputs.LoanId, inputs.FacilityName, inputs.AsOf, inputs.HorizonDays, status, detail, FulfillmentAttributionMethod,
            Basis(current), prior is null ? null : Basis(prior), obligations, retired,
            unattributed.OrderBy(static item => item.SettlementDate).ThenBy(static item => item.CashTransactionId).ThenBy(static item => item.PaymentAllocationId).ToArray(),
            totals, inputs.Reconciliation, warnings, inputs.GeneratedAt);
    }

    private static LoanObligationFulfillmentDto Unavailable(FulfillmentInputs inputs, List<string> warnings, string detail) =>
        new(inputs.LoanId, inputs.FacilityName, inputs.AsOf, inputs.HorizonDays, "Unavailable", detail, FulfillmentAttributionMethod,
            null, null, [], [], [], [], inputs.Reconciliation, warnings, inputs.GeneratedAt);

    private static IReadOnlyList<ProjectedCashFlowDto> Flows(FulfillmentInputs inputs, Guid runId) =>
        inputs.FlowsByRun.TryGetValue(runId, out var flows)
            ? flows.Where(flow => flow.LoanId == inputs.LoanId && flow.ProjectionRunId == runId).ToArray()
            : [];

    private static LoanObligationProjectionBasisDto Basis(ProjectionRunDto run) =>
        new(run.ProjectionRunId, run.LoanTermsVersion, run.TermsHash, run.EngineVersion, run.ProjectionAsOf, run.GeneratedAt);

    /// <summary>A flow's balance component in the same vocabulary receipts use; unknown types keep their own name and receive nothing.</summary>
    private static string ComponentOf(string flowType)
    {
        var component = AllocationTarget(flowType);
        return component is "UnsupportedAllocation" or "RetainedExcess" ? flowType : component;
    }

    /// <summary>
    /// A second receipt carrying an earlier receipt's external reference, amount, currency and settlement
    /// date is treated as repeated intake of the same payment. Receipts without a reference are never
    /// collapsed, because two genuine equal payments on one day are possible.
    /// </summary>
    private static bool IsProbableDuplicate(CashTransactionDto earlier, CashTransactionDto later) =>
        !string.IsNullOrWhiteSpace(later.ExternalRef)
        && string.Equals(earlier.ExternalRef?.Trim(), later.ExternalRef.Trim(), StringComparison.Ordinal)
        && earlier.Amount == later.Amount && earlier.Currency == later.Currency && earlier.SettlementDate == later.SettlementDate;

    private static string UnattributedDetail(string reason) => reason switch
    {
        "HeldAsUnapplied" => "Held as unapplied cash, prepaid interest or principal prepayment (or refunded from it). It counts toward an obligation only when a retained application applies it.",
        "InvalidAllocation" => "The receipt's retained allocations are invalid, so it cannot evidence coverage of any obligation.",
        "UnsupportedAllocation" => "The allocation names a balance this view does not attribute.",
        _ => "The receipt names no balance component, so it is not assigned to an obligation."
    };

    private sealed class ObligationState(ProjectedCashFlowDto flow, string component)
    {
        public ProjectedCashFlowDto Flow { get; } = flow;
        public string Component { get; } = component;
        public string Currency { get; } = flow.Currency.ToString();
        public List<LoanObligationReceiptSliceDto> Slices { get; } = [];
        public decimal Outstanding => Math.Max(0m, Flow.Amount - Slices.Sum(static slice => slice.Amount));

        public LoanObligationDto ToDto(DateOnly asOf, decimal? priorExpected)
        {
            var attributed = Slices.Sum(static slice => slice.Amount);
            var outstanding = Outstanding;
            var fulfillment = Flow.Amount <= 0m ? "NothingDue" : outstanding == 0m ? "Fulfilled" : attributed > 0m ? "Partial" : "Unfulfilled";
            var timing = Flow.DueDate > asOf ? "Upcoming" : Flow.DueDate == asOf ? "DueToday" : "PastDue";
            var daysPastDue = outstanding > 0m && Flow.DueDate < asOf ? asOf.DayNumber - Flow.DueDate.DayNumber : 0;
            int? daysLate = fulfillment == "Fulfilled" && Slices.Count > 0
                ? Math.Max(0, Slices.Max(static slice => slice.SettlementDate).DayNumber - Flow.DueDate.DayNumber)
                : null;
            return new(Flow.ProjectedCashFlowId, Flow.FlowSequenceNumber, Flow.FlowType, Component, Flow.DueDate, Flow.AccrualStartDate,
                Flow.AccrualEndDate, Currency, Flow.Amount, attributed, outstanding, fulfillment, timing, daysPastDue, daysLate,
                Flow.AnnualRate, Flow.PrincipalBasis, priorExpected, Slices.ToArray());
        }
    }
}
