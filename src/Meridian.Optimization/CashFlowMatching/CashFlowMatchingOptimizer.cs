namespace Meridian.Optimization.CashFlowMatching;

/// <summary>
/// A candidate instrument for a dedicated (cash-flow matched) portfolio. Cash flows are per unit
/// held, in <see cref="Currency"/>, keyed by payment date. Callers derive them from governed
/// Security Master terms; this optimiser does not project cash flows itself.
/// </summary>
public sealed record MatchingInstrument(
    string InstrumentId,
    string Currency,
    decimal PricePerUnit,
    IReadOnlyDictionary<DateOnly, decimal> CashFlowPerUnit,
    decimal? MaxUnits = null,
    decimal LotSize = 1m);

/// <summary>A dated obligation that must be fully funded on or before <see cref="Date"/>.</summary>
public sealed record MatchingLiability(DateOnly Date, decimal Amount);

/// <summary>
/// Cash-flow matching request. Surplus cash carried between consecutive timeline dates earns
/// <see cref="ReinvestmentRateAnnual"/> as simple interest on an ACT/365 basis (0 = conservative,
/// no reinvestment credit). No borrowing is permitted and cash flows after the final liability are
/// not credited.
/// </summary>
public sealed record CashFlowMatchingRequest(
    string Currency,
    IReadOnlyList<MatchingInstrument> Instruments,
    IReadOnlyList<MatchingLiability> Liabilities,
    decimal ReinvestmentRateAnnual = 0m,
    bool RequireWholeLots = false,
    decimal InitialCash = 0m,
    decimal CoverageTolerance = 0.005m)
{
    /// <summary>
    /// Dated cash movements that are not decisions (for example receipts from holdings already owned,
    /// negative for a short holding). They enter each date's balance as given and are never scaled.
    /// </summary>
    public IReadOnlyDictionary<DateOnly, decimal>? CommittedFlows { get; init; }

    /// <summary>Cash that must remain after every timeline date (a minimum liquidity reserve).</summary>
    public decimal MinimumSurplus { get; init; }

    /// <summary>Optional ceiling on the total purchase cost of the proposal.</summary>
    public decimal? MaxTotalCost { get; init; }

    /// <summary>Optional limits on each group's share of total purchase cost (issuer or instrument concentration).</summary>
    public IReadOnlyList<MatchingCostShareLimit>? CostShareLimits { get; init; }

    /// <summary>
    /// When set, purchases are paid on this date from <see cref="InitialCash"/> plus new money, and the
    /// objective is the minimum new money (purchase cost breaks ties). When null, the classic formulation
    /// applies: purchase cost is the objective and initial cash is held as cash.
    /// </summary>
    public DateOnly? PurchaseDate { get; init; }

    /// <summary>
    /// Optional ceiling on new money in the purchase-date formulation. Without it, new money held as cash
    /// can always fund every liability, so cost and concentration limits alone cannot make the problem infeasible.
    /// </summary>
    public decimal? MaxNewMoney { get; init; }
}

/// <summary>The instruments in <see cref="GroupId"/> may make up at most <see cref="MaxShare"/> of total purchase cost.</summary>
public sealed record MatchingCostShareLimit(string GroupId, IReadOnlyList<string> InstrumentIds, decimal MaxShare);

public sealed record MatchingHolding(string InstrumentId, decimal Units, decimal Cost);

/// <summary>Decimal re-computation of one timeline date from the published holdings.</summary>
public sealed record MatchingCoverageRow(
    DateOnly Date,
    decimal Liability,
    decimal InstrumentInflows,
    decimal CarriedIn,
    decimal SurplusOut,
    decimal Shortfall)
{
    /// <summary>Committed (non-decision) movements on this date.</summary>
    public decimal CommittedFlows { get; init; }

    /// <summary>Purchase cost paid on this date (purchase-date formulation only).</summary>
    public decimal PurchaseCost { get; init; }

    /// <summary>New money contributed on this date (purchase-date formulation only).</summary>
    public decimal NewMoney { get; init; }
}

public sealed record CashFlowMatchingResult(
    OptimizationStatus Status,
    OptimizationResult Optimization,
    string Currency,
    IReadOnlyList<MatchingHolding>? Holdings,
    decimal? TotalCost,
    IReadOnlyList<MatchingCoverageRow>? Coverage,
    IReadOnlyList<string> Diagnostics,
    IReadOnlyList<string> Assumptions)
{
    public bool IsUsable => Status == OptimizationStatus.Optimal && Holdings is not null;

    /// <summary>Minimum new money at the purchase date; null for the classic formulation.</summary>
    public decimal? NewMoney { get; init; }
}

/// <summary>
/// Minimum-cost dedicated portfolio (classic cash-flow matching LP, or MIP when whole lots are
/// required): choose instrument quantities so every liability is funded from instrument cash flows
/// plus carried surplus. The solver works in binary floating point; the published holdings are then
/// re-verified as a decimal cash ledger in the request currency, and any shortfall beyond
/// <see cref="CashFlowMatchingRequest.CoverageTolerance"/> rejects the proposal.
/// </summary>
public sealed class CashFlowMatchingOptimizer
{
    private readonly OptimizationEngine _engine;

    public CashFlowMatchingOptimizer(OptimizationEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _engine = engine;
    }

    public CashFlowMatchingResult Optimize(
        CashFlowMatchingRequest request,
        OptimizationTolerances? tolerances = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        tolerances ??= OptimizationTolerances.Default;
        var purchaseMode = request.PurchaseDate is not null;
        var assumptions = new List<string>
        {
            $"All amounts are in {request.Currency}; instruments or liabilities in another currency are rejected, never converted.",
            "Instrument cash flows are taken as supplied (per unit); this optimiser does not project or re-derive them.",
            $"Surplus earns {request.ReinvestmentRateAnnual:0.######} annual simple interest, ACT/365, between timeline dates; no borrowing.",
            "Cash flows dated after the final liability are not credited.",
            request.RequireWholeLots ? "Quantities are whole multiples of each instrument's lot size (MIP)." : "Quantities are continuous (LP relaxation).",
            "The result is an analytical proposal; it carries no order authority and posts nothing to the ledger.",
        };
        if (purchaseMode)
            assumptions.Add($"Purchases are paid on {request.PurchaseDate:yyyy-MM-dd} from initial cash plus new money; the objective is the minimum new money, then the minimum purchase cost.");
        if (request.MinimumSurplus > 0m)
            assumptions.Add($"At least {request.MinimumSurplus} {request.Currency} must remain after every timeline date.");
        if (request.CommittedFlows is { Count: > 0 })
            assumptions.Add("Committed flows are fixed movements (for example holdings already owned) and are not decisions.");
        if (request.MaxNewMoney is { } newMoneyCeiling)
            assumptions.Add($"New money may not exceed {newMoneyCeiling} {request.Currency}; new money not invested is held as cash.");
        if (request.MaxTotalCost is { } budget)
            assumptions.Add($"Total purchase cost may not exceed {budget} {request.Currency}.");
        foreach (var limit in request.CostShareLimits ?? [])
            assumptions.Add($"Group {limit.GroupId} may make up at most {limit.MaxShare:P2} of total purchase cost.");

        var issues = ValidateRequest(request);
        if (issues.Count > 0)
            return Invalid(request, tolerances, issues, assumptions);

        var committed = request.CommittedFlows ?? new Dictionary<DateOnly, decimal>();
        var lastLiability = request.Liabilities.Max(static l => l.Date);
        var timeline = request.Liabilities.Select(static l => l.Date)
            .Concat(request.Instruments.SelectMany(static i => i.CashFlowPerUnit.Keys))
            .Concat(committed.Keys)
            .Concat(request.PurchaseDate is { } purchaseDate ? [purchaseDate] : [])
            .Where(d => d <= lastLiability)
            .Distinct()
            .Order()
            .ToArray();
        var growth = GrowthFactors(timeline, request.ReinvestmentRateAnnual);
        var liabilityByDate = request.Liabilities.GroupBy(static l => l.Date).ToDictionary(static g => g.Key, static g => g.Sum(static l => l.Amount));

        var instrumentCount = request.Instruments.Count;
        var dateCount = timeline.Length;
        var newMoneyIndex = instrumentCount + dateCount;
        var variableCount = newMoneyIndex + (purchaseMode ? 1 : 0);
        var variables = new List<DecisionVariable>(variableCount);
        var cost = new double[variableCount];
        var unitCost = new double[instrumentCount];
        for (var j = 0; j < instrumentCount; j++)
        {
            var instrument = request.Instruments[j];
            var scale = request.RequireWholeLots ? instrument.LotSize : 1m;
            var upper = instrument.MaxUnits is { } max ? (double)(max / scale) : double.PositiveInfinity;
            if (request.RequireWholeLots && double.IsFinite(upper))
                upper = Math.Floor(upper + 1e-12);
            variables.Add(new DecisionVariable(instrument.InstrumentId, 0.0, upper, request.RequireWholeLots));
            unitCost[j] = (double)(instrument.PricePerUnit * scale);
            // In the purchase-date formulation purchase cost only breaks ties between equal new money.
            cost[j] = purchaseMode ? unitCost[j] * PurchaseCostTieBreak : unitCost[j];
        }

        for (var t = 0; t < dateCount; t++)
            variables.Add(new DecisionVariable($"surplus:{timeline[t]:yyyy-MM-dd}", (double)request.MinimumSurplus, double.PositiveInfinity));
        if (purchaseMode)
        {
            variables.Add(new DecisionVariable("new-money", 0.0, request.MaxNewMoney is { } maxNewMoney ? (double)maxNewMoney : double.PositiveInfinity));
            cost[newMoneyIndex] = 1.0;
        }

        // Balance at each date t: Σ_j F_tj·x_j + g_t·s_{t-1} − s_t [+ N − Σ_j c_j·x_j on the purchase date]
        //   = L_t − C_t − (t == 0 ? initial cash : 0).
        var constraints = new List<LinearConstraint>(dateCount + 2);
        for (var t = 0; t < dateCount; t++)
        {
            var row = new double[variableCount];
            for (var j = 0; j < instrumentCount; j++)
            {
                var instrument = request.Instruments[j];
                var scale = request.RequireWholeLots ? instrument.LotSize : 1m;
                if (instrument.CashFlowPerUnit.TryGetValue(timeline[t], out var flow))
                    row[j] = (double)(flow * scale);
                if (purchaseMode && timeline[t] == request.PurchaseDate)
                    row[j] -= unitCost[j];
            }
            if (t > 0)
                row[instrumentCount + t - 1] = (double)growth[t];
            row[instrumentCount + t] = -1.0;
            if (purchaseMode && timeline[t] == request.PurchaseDate)
                row[newMoneyIndex] = 1.0;
            var required = liabilityByDate.GetValueOrDefault(timeline[t]) - committed.GetValueOrDefault(timeline[t])
                - (t == 0 ? request.InitialCash : 0m);
            constraints.Add(LinearConstraint.Equal($"balance:{timeline[t]:yyyy-MM-dd}", row, (double)required));
        }

        if (request.MaxTotalCost is { } maxTotalCost)
        {
            var row = new double[variableCount];
            Array.Copy(unitCost, row, instrumentCount);
            constraints.Add(LinearConstraint.AtMost("budget", row, (double)maxTotalCost));
        }

        // Group share: Σ_{j∈G} c_j·x_j − share·Σ_k c_k·x_k ≤ 0.
        foreach (var limit in request.CostShareLimits ?? [])
        {
            var row = new double[variableCount];
            var members = limit.InstrumentIds.ToHashSet(StringComparer.Ordinal);
            for (var j = 0; j < instrumentCount; j++)
                row[j] = (members.Contains(request.Instruments[j].InstrumentId) ? unitCost[j] : 0.0) - (double)limit.MaxShare * unitCost[j];
            constraints.Add(LinearConstraint.AtMost($"share:{limit.GroupId}", row, 0.0));
        }

        var problem = new OptimizationProblem("cash-flow-matching", variables, cost, constraints);
        var result = _engine.Solve(problem, tolerances, cancellationToken);
        if (!result.IsUsable)
            return new CashFlowMatchingResult(result.Status, result, request.Currency, null, null, null, result.Diagnostics, assumptions);

        // Publish holdings in instrument units (decimal), clamping solver noise below zero.
        var holdings = new List<MatchingHolding>(instrumentCount);
        for (var j = 0; j < instrumentCount; j++)
        {
            var instrument = request.Instruments[j];
            var raw = result.Solution![j];
            decimal units;
            if (request.RequireWholeLots)
                units = Math.Max(0m, Math.Round((decimal)raw, MidpointRounding.AwayFromZero)) * instrument.LotSize;
            else
                units = Math.Max(0m, (decimal)raw);
            holdings.Add(new MatchingHolding(instrument.InstrumentId, units, units * instrument.PricePerUnit));
        }
        decimal? newMoney = purchaseMode ? Math.Max(0m, (decimal)result.Solution![newMoneyIndex]) : null;

        var coverage = RecomputeCoverage(request, timeline, growth, liabilityByDate, holdings, newMoney ?? 0m);
        var diagnostics = coverage.Where(c => c.Shortfall > request.CoverageTolerance)
            .Select(s => $"Decimal re-verification found a {s.Shortfall} {request.Currency} shortfall on {s.Date:yyyy-MM-dd}.").ToList();
        var totalCost = holdings.Sum(static h => h.Cost);
        if (request.MaxNewMoney is { } newMoneyLimit && newMoney > newMoneyLimit + request.CoverageTolerance)
            diagnostics.Add($"Decimal re-verification found new money {newMoney} above the {newMoneyLimit} {request.Currency} ceiling.");
        if (request.MaxTotalCost is { } ceiling && totalCost > ceiling + request.CoverageTolerance)
            diagnostics.Add($"Decimal re-verification found total cost {totalCost} above the {ceiling} {request.Currency} ceiling.");
        foreach (var limit in request.CostShareLimits ?? [])
        {
            var members = limit.InstrumentIds.ToHashSet(StringComparer.Ordinal);
            var groupCost = holdings.Where(h => members.Contains(h.InstrumentId)).Sum(static h => h.Cost);
            if (groupCost > limit.MaxShare * totalCost + request.CoverageTolerance)
                diagnostics.Add($"Decimal re-verification found group {limit.GroupId} at {groupCost} {request.Currency}, above {limit.MaxShare:P2} of total cost.");
        }
        if (diagnostics.Count > 0)
            return new CashFlowMatchingResult(OptimizationStatus.VerificationFailed, result, request.Currency, null, null, coverage, diagnostics, assumptions);

        return new CashFlowMatchingResult(OptimizationStatus.Optimal, result, request.Currency, holdings,
            totalCost, coverage, [], assumptions)
        { NewMoney = newMoney };
    }

    /// <summary>Weight of purchase cost relative to new money in the purchase-date objective.</summary>
    internal const double PurchaseCostTieBreak = 1e-6;

    /// <summary>Re-runs the cash ledger in decimal from the published holdings, independent of the solver.</summary>
    internal static IReadOnlyList<MatchingCoverageRow> RecomputeCoverage(
        CashFlowMatchingRequest request,
        IReadOnlyList<DateOnly> timeline,
        IReadOnlyList<decimal> growth,
        IReadOnlyDictionary<DateOnly, decimal> liabilityByDate,
        IReadOnlyList<MatchingHolding> holdings,
        decimal newMoney = 0m)
    {
        var rows = new List<MatchingCoverageRow>(timeline.Count);
        var surplus = request.InitialCash;
        var totalCost = holdings.Sum(static h => h.Cost);
        for (var t = 0; t < timeline.Count; t++)
        {
            var date = timeline[t];
            var inflows = 0m;
            for (var j = 0; j < holdings.Count; j++)
            {
                if (request.Instruments[j].CashFlowPerUnit.TryGetValue(date, out var flow))
                    inflows += flow * holdings[j].Units;
            }
            var committed = request.CommittedFlows?.GetValueOrDefault(date) ?? 0m;
            var purchase = request.PurchaseDate == date;
            var purchaseCost = purchase ? totalCost : 0m;
            var contributed = purchase ? newMoney : 0m;
            var carriedIn = t == 0 ? surplus : surplus * growth[t];
            var liability = liabilityByDate.GetValueOrDefault(date);
            var available = inflows + committed + contributed - purchaseCost + carriedIn - liability;
            var shortfall = available < request.MinimumSurplus ? request.MinimumSurplus - available : 0m;
            surplus = Math.Max(0m, available);
            rows.Add(new MatchingCoverageRow(date, liability, inflows, carriedIn, surplus, shortfall)
            {
                CommittedFlows = committed,
                PurchaseCost = purchaseCost,
                NewMoney = contributed
            });
        }
        return rows;
    }

    internal static decimal[] GrowthFactors(IReadOnlyList<DateOnly> timeline, decimal annualRate)
    {
        var growth = new decimal[timeline.Count];
        for (var t = 0; t < timeline.Count; t++)
        {
            growth[t] = t == 0
                ? 1m
                : 1m + annualRate * (timeline[t].DayNumber - timeline[t - 1].DayNumber) / 365m;
        }
        return growth;
    }

    private static List<string> ValidateRequest(CashFlowMatchingRequest request)
    {
        var issues = new List<string>();
        IReadOnlyList<MatchingInstrument> instruments = request.Instruments ?? [];
        IReadOnlyList<MatchingLiability> liabilities = request.Liabilities ?? [];
        if (string.IsNullOrWhiteSpace(request.Currency))
            issues.Add("A request currency is required.");
        if (instruments.Count == 0)
            issues.Add("At least one candidate instrument is required.");
        if (liabilities.Count == 0)
            issues.Add("At least one liability is required.");
        if (issues.Count > 0)
            return issues;

        if (request.ReinvestmentRateAnnual < 0m)
            issues.Add("Reinvestment rate must not be negative; borrowing is not modelled.");
        if (request.InitialCash < 0m)
            issues.Add("Initial cash must not be negative.");
        if (request.CoverageTolerance < 0m)
            issues.Add("Coverage tolerance must not be negative.");
        if (request.MinimumSurplus < 0m)
            issues.Add("Minimum surplus must not be negative.");
        if (request.MaxTotalCost is < 0m)
            issues.Add("The total cost ceiling must not be negative.");
        if (request.MaxNewMoney is < 0m)
            issues.Add("The new money ceiling must not be negative.");
        if (request.MaxNewMoney is not null && request.PurchaseDate is null)
            issues.Add("A new money ceiling applies only with a purchase date.");

        foreach (var duplicate in instruments.GroupBy(static i => i.InstrumentId, StringComparer.Ordinal).Where(static g => g.Count() > 1))
            issues.Add($"Instrument '{duplicate.Key}' is listed more than once.");

        foreach (var instrument in instruments)
        {
            if (!string.Equals(instrument.Currency, request.Currency, StringComparison.Ordinal))
                issues.Add($"Instrument '{instrument.InstrumentId}' is denominated in {instrument.Currency}, not {request.Currency}; supply FX-converted terms explicitly.");
            if (instrument.PricePerUnit <= 0m)
                issues.Add($"Instrument '{instrument.InstrumentId}' must have a positive price per unit.");
            if (instrument.CashFlowPerUnit.Count == 0)
                issues.Add($"Instrument '{instrument.InstrumentId}' has no cash flows.");
            if (instrument.CashFlowPerUnit.Values.Any(static f => f < 0m))
                issues.Add($"Instrument '{instrument.InstrumentId}' has a negative cash flow; only asset-side flows are supported.");
            if (instrument.MaxUnits is < 0m)
                issues.Add($"Instrument '{instrument.InstrumentId}' has a negative unit limit.");
            if (instrument.LotSize <= 0m)
                issues.Add($"Instrument '{instrument.InstrumentId}' must have a positive lot size.");
            if (request.PurchaseDate is { } purchaseDate && instrument.CashFlowPerUnit.Keys.Any(d => d <= purchaseDate))
                issues.Add($"Instrument '{instrument.InstrumentId}' has a cash flow on or before the purchase date; a purchase cannot receive it.");
        }

        foreach (var liability in liabilities.Where(static l => l.Amount < 0m))
            issues.Add($"Liability on {liability.Date:yyyy-MM-dd} is negative; supply inflows as instruments or initial cash.");

        if (request.PurchaseDate is { } start)
        {
            if (liabilities.Any(l => l.Date < start) || request.CommittedFlows?.Keys.Any(d => d < start) == true)
                issues.Add("Liabilities and committed flows must not precede the purchase date.");
        }

        var ids = instruments.Select(static i => i.InstrumentId).ToHashSet(StringComparer.Ordinal);
        foreach (var limit in request.CostShareLimits ?? [])
        {
            if (limit is null || string.IsNullOrWhiteSpace(limit.GroupId) || limit.InstrumentIds is null)
            {
                issues.Add("Every cost-share limit needs a group id and instrument list.");
                continue;
            }
            if (limit.MaxShare is <= 0m or > 1m)
                issues.Add($"Cost-share limit {limit.GroupId} must be above 0 and at most 1.");
            foreach (var unknown in limit.InstrumentIds.Where(id => !ids.Contains(id)))
                issues.Add($"Cost-share limit {limit.GroupId} names unknown instrument '{unknown}'.");
        }

        return issues;
    }

    private static CashFlowMatchingResult Invalid(CashFlowMatchingRequest request, OptimizationTolerances tolerances, List<string> issues, List<string> assumptions)
    {
        var result = new OptimizationResult("cash-flow-matching", OptimizationStatus.InvalidProblem, null, null, null, null, null, null,
            tolerances, issues, 0, TimeSpan.Zero);
        return new CashFlowMatchingResult(OptimizationStatus.InvalidProblem, result, request.Currency, null, null, null, issues, assumptions);
    }
}
