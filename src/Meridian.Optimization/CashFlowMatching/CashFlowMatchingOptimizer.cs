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
    decimal CoverageTolerance = 0.005m);

public sealed record MatchingHolding(string InstrumentId, decimal Units, decimal Cost);

/// <summary>Decimal re-computation of one timeline date from the published holdings.</summary>
public sealed record MatchingCoverageRow(
    DateOnly Date,
    decimal Liability,
    decimal InstrumentInflows,
    decimal CarriedIn,
    decimal SurplusOut,
    decimal Shortfall);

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
        var assumptions = new List<string>
        {
            $"All amounts are in {request.Currency}; instruments or liabilities in another currency are rejected, never converted.",
            "Instrument cash flows are taken as supplied (per unit); this optimiser does not project or re-derive them.",
            $"Surplus earns {request.ReinvestmentRateAnnual:0.######} annual simple interest, ACT/365, between timeline dates; no borrowing.",
            "Cash flows dated after the final liability are not credited.",
            request.RequireWholeLots ? "Quantities are whole multiples of each instrument's lot size (MIP)." : "Quantities are continuous (LP relaxation).",
            "The result is an analytical proposal; it carries no order authority and posts nothing to the ledger.",
        };

        var issues = ValidateRequest(request);
        if (issues.Count > 0)
            return Invalid(request, tolerances, issues, assumptions);

        var lastLiability = request.Liabilities.Max(static l => l.Date);
        var timeline = request.Liabilities.Select(static l => l.Date)
            .Concat(request.Instruments.SelectMany(static i => i.CashFlowPerUnit.Keys))
            .Where(d => d <= lastLiability)
            .Distinct()
            .Order()
            .ToArray();
        var growth = GrowthFactors(timeline, request.ReinvestmentRateAnnual);
        var liabilityByDate = request.Liabilities.GroupBy(static l => l.Date).ToDictionary(static g => g.Key, static g => g.Sum(static l => l.Amount));

        var instrumentCount = request.Instruments.Count;
        var dateCount = timeline.Length;
        var variableCount = instrumentCount + dateCount;
        var variables = new List<DecisionVariable>(variableCount);
        var cost = new double[variableCount];
        for (var j = 0; j < instrumentCount; j++)
        {
            var instrument = request.Instruments[j];
            var scale = request.RequireWholeLots ? instrument.LotSize : 1m;
            var upper = instrument.MaxUnits is { } max ? (double)(max / scale) : double.PositiveInfinity;
            if (request.RequireWholeLots && double.IsFinite(upper))
                upper = Math.Floor(upper + 1e-12);
            variables.Add(new DecisionVariable(instrument.InstrumentId, 0.0, upper, request.RequireWholeLots));
            cost[j] = (double)(instrument.PricePerUnit * scale);
        }

        for (var t = 0; t < dateCount; t++)
            variables.Add(new DecisionVariable($"surplus:{timeline[t]:yyyy-MM-dd}", 0.0, double.PositiveInfinity));

        // Balance at each date t: Σ_j F_tj·x_j + g_t·s_{t-1} − s_t = L_t − (t == 0 ? initial cash : 0).
        var constraints = new List<LinearConstraint>(dateCount);
        for (var t = 0; t < dateCount; t++)
        {
            var row = new double[variableCount];
            for (var j = 0; j < instrumentCount; j++)
            {
                var instrument = request.Instruments[j];
                var scale = request.RequireWholeLots ? instrument.LotSize : 1m;
                if (instrument.CashFlowPerUnit.TryGetValue(timeline[t], out var flow))
                    row[j] = (double)(flow * scale);
            }
            if (t > 0)
                row[instrumentCount + t - 1] = (double)growth[t];
            row[instrumentCount + t] = -1.0;
            var required = liabilityByDate.GetValueOrDefault(timeline[t]) - (t == 0 ? request.InitialCash : 0m);
            constraints.Add(LinearConstraint.Equal($"balance:{timeline[t]:yyyy-MM-dd}", row, (double)required));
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

        var coverage = RecomputeCoverage(request, timeline, growth, liabilityByDate, holdings);
        var shortfalls = coverage.Where(c => c.Shortfall > request.CoverageTolerance).ToList();
        if (shortfalls.Count > 0)
        {
            var diagnostics = shortfalls.Select(s => $"Decimal re-verification found a {s.Shortfall} {request.Currency} shortfall on {s.Date:yyyy-MM-dd}.").ToList();
            return new CashFlowMatchingResult(OptimizationStatus.VerificationFailed, result, request.Currency, null, null, coverage, diagnostics, assumptions);
        }

        return new CashFlowMatchingResult(OptimizationStatus.Optimal, result, request.Currency, holdings,
            holdings.Sum(static h => h.Cost), coverage, [], assumptions);
    }

    /// <summary>Re-runs the cash ledger in decimal from the published holdings, independent of the solver.</summary>
    internal static IReadOnlyList<MatchingCoverageRow> RecomputeCoverage(
        CashFlowMatchingRequest request,
        IReadOnlyList<DateOnly> timeline,
        IReadOnlyList<decimal> growth,
        IReadOnlyDictionary<DateOnly, decimal> liabilityByDate,
        IReadOnlyList<MatchingHolding> holdings)
    {
        var rows = new List<MatchingCoverageRow>(timeline.Count);
        var surplus = request.InitialCash;
        for (var t = 0; t < timeline.Count; t++)
        {
            var date = timeline[t];
            var inflows = 0m;
            for (var j = 0; j < holdings.Count; j++)
            {
                if (request.Instruments[j].CashFlowPerUnit.TryGetValue(date, out var flow))
                    inflows += flow * holdings[j].Units;
            }
            var carriedIn = t == 0 ? surplus : surplus * growth[t];
            var liability = liabilityByDate.GetValueOrDefault(date);
            var available = inflows + carriedIn - liability;
            var shortfall = available < 0m ? -available : 0m;
            surplus = Math.Max(0m, available);
            rows.Add(new MatchingCoverageRow(date, liability, inflows, carriedIn, surplus, shortfall));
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
        }

        foreach (var liability in liabilities.Where(static l => l.Amount < 0m))
            issues.Add($"Liability on {liability.Date:yyyy-MM-dd} is negative; supply inflows as instruments or initial cash.");

        return issues;
    }

    private static CashFlowMatchingResult Invalid(CashFlowMatchingRequest request, OptimizationTolerances tolerances, List<string> issues, List<string> assumptions)
    {
        var result = new OptimizationResult("cash-flow-matching", OptimizationStatus.InvalidProblem, null, null, null, null, null, null,
            tolerances, issues, 0, TimeSpan.Zero);
        return new CashFlowMatchingResult(OptimizationStatus.InvalidProblem, result, request.Currency, null, null, null, issues, assumptions);
    }
}
