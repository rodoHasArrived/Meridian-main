namespace Meridian.Optimization.LotRelief;

/// <summary>
/// One open long lot that a pending disposal may relieve. <see cref="CostPerUnit"/> is
/// <see langword="null"/> when the cost basis is not known; such a lot is never chosen by the
/// optimiser and any comparison method that would relieve it reports an incomplete figure rather
/// than a settled zero.
/// </summary>
public sealed record LotReliefCandidate(
    string LotId,
    DateOnly OpenedOn,
    decimal Quantity,
    decimal? CostPerUnit,
    string Currency);

/// <summary>What the optimiser minimises.</summary>
public enum LotReliefObjective
{
    /// <summary>Minimise Σ realized gain × character rate (requires both rates).</summary>
    MinimizeEstimatedTax,

    /// <summary>Minimise net realized gain (equivalently, harvest the largest net loss).</summary>
    MinimizeRealizedGain,
}

/// <summary>
/// A pending disposal of <see cref="QuantityToClose"/> units at <see cref="ClosePricePerUnit"/> on
/// <see cref="DisposalDate"/>. All amounts are in <see cref="Currency"/>; lots in another currency are
/// rejected, never converted. Rates are supplied explicitly because Meridian does not assume a tax
/// regime.
/// </summary>
public sealed record LotReliefRequest(
    string Currency,
    DateOnly DisposalDate,
    decimal QuantityToClose,
    decimal ClosePricePerUnit,
    IReadOnlyList<LotReliefCandidate> Lots)
{
    public LotReliefObjective Objective { get; init; } = LotReliefObjective.MinimizeEstimatedTax;

    /// <summary>Estimated marginal rate on short-term (held one year or less) realized results.</summary>
    public decimal? ShortTermRate { get; init; }

    /// <summary>Estimated marginal rate on long-term (held more than one year) realized results.</summary>
    public decimal? LongTermRate { get; init; }

    /// <summary>Smallest relievable quantity (1 = whole units; 0.0001 for fractional shares).</summary>
    public decimal QuantityIncrement { get; init; } = 1m;

    /// <summary>Lots that may not be relieved (for example pledged, or excluded by a wash-sale review).</summary>
    public IReadOnlyList<string>? RestrictedLotIds { get; init; }

    /// <summary>Optional ceiling on realized short-term gain.</summary>
    public decimal? MaxShortTermGain { get; init; }

    /// <summary>Optional ceiling on net realized gain (a negative value requires a minimum harvested loss).</summary>
    public decimal? MaxNetRealizedGain { get; init; }

    /// <summary>Optional floor on net realized gain (for example to use an expiring loss carryforward).</summary>
    public decimal? MinNetRealizedGain { get; init; }

    /// <summary>Monetary tolerance for decimal re-verification of the gain limits and method dominance.</summary>
    public decimal MonetaryTolerance { get; init; } = 0.005m;
}

/// <summary>Outcome of one relief method for the same pending disposal.</summary>
public enum LotReliefPlanStatus
{
    /// <summary>Every relieved lot has a known cost and every requested limit holds.</summary>
    Complete,

    /// <summary>The method would relieve a lot whose cost basis is unknown; figures are not computed.</summary>
    Incomplete,

    /// <summary>The method cannot reach the requested quantity from relievable lots.</summary>
    InsufficientQuantity,

    /// <summary>Figures are complete but at least one requested limit is breached.</summary>
    ViolatesLimits,
}

/// <summary>Quantity relieved from one lot under one method, re-computed in decimal.</summary>
public sealed record LotReliefSlice(
    string LotId,
    DateOnly OpenedOn,
    decimal Quantity,
    decimal? CostPerUnit,
    bool IsLongTerm,
    decimal? RealizedGain);

/// <summary>
/// A relief plan with decimal figures. Figures are <see langword="null"/> when the plan is
/// <see cref="LotReliefPlanStatus.Incomplete"/> or the rates needed for a tax estimate were not supplied.
/// </summary>
public sealed record LotReliefPlan(
    string Method,
    LotReliefPlanStatus Status,
    IReadOnlyList<LotReliefSlice> Slices,
    decimal? ShortTermGain,
    decimal? LongTermGain,
    decimal? NetRealizedGain,
    decimal? EstimatedTax,
    IReadOnlyList<string> Notes);

/// <summary>
/// Governed result. <see cref="Plan"/> is present only when HiGHS proved optimality, Meridian's
/// solver-independent checks accepted the candidate, the decimal re-computation satisfied every
/// limit, and no complete conventional method achieved a better objective.
/// <see cref="Comparison"/> is always populated for a valid request so an operator can compare
/// FIFO, LIFO and HIFO even when no optimised plan is available.
/// </summary>
public sealed record LotReliefResult(
    OptimizationStatus Status,
    OptimizationResult Optimization,
    string Currency,
    LotReliefPlan? Plan,
    IReadOnlyList<LotReliefPlan> Comparison,
    IReadOnlyList<string> Diagnostics,
    IReadOnlyList<string> Assumptions)
{
    public bool IsUsable => Status == OptimizationStatus.Optimal && Plan is not null;
}

/// <summary>
/// Tax-aware lot relief for a pending disposal, solved as a mixed-integer program by the reviewed
/// HiGHS release through <see cref="OptimizationEngine"/>. The output is decision support, not tax
/// advice: it carries no order or posting authority, and it does not model wash-sale disallowance,
/// loss-netting order, carryforward limits, fees or jurisdiction-specific holding rules.
/// </summary>
public sealed class LotReliefOptimizer
{
    /// <summary>Plan name of the optimiser's own proposal in <see cref="LotReliefResult.Plan"/>.</summary>
    public const string OptimizedMethod = "Optimized";

    /// <summary>
    /// Upper bound, in currency per quantity increment per rank step, of the term that breaks exact
    /// objective ties in favour of earlier-opened lots. The applied value is scaled down so that the
    /// whole tie-break across the plan stays within a quarter of the request's monetary tolerance,
    /// and so can never outweigh a real monetary difference at the requested quantity scale.
    /// Best effort within the MIP gap.
    /// </summary>
    internal const double TieBreakPerIncrement = 1e-7;

    private readonly OptimizationEngine _engine;

    public LotReliefOptimizer(OptimizationEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _engine = engine;
    }

    public LotReliefResult Optimize(
        LotReliefRequest request,
        OptimizationTolerances? tolerances = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        tolerances ??= OptimizationTolerances.Default;
        var assumptions = Assumptions(request);

        var issues = Validate(request);
        if (issues.Count > 0)
            return Invalid(request, tolerances, issues, assumptions);

        var restricted = (request.RestrictedLotIds ?? []).ToHashSet(StringComparer.Ordinal);
        var lots = request.Lots;
        var n = lots.Count;
        var increment = request.QuantityIncrement;
        var rank = lots.Select((lot, index) => (lot, index))
            .OrderBy(static p => p.lot.OpenedOn).ThenBy(static p => p.lot.LotId, StringComparer.Ordinal)
            .Select((p, order) => (p.index, order))
            .ToDictionary(static p => p.index, static p => p.order);

        var tieBreak = ScaledTieBreak(request, n);
        var variables = new List<DecisionVariable>(n);
        var objective = new double[n];
        var quantityRow = new double[n];
        var shortTermRow = new double[n];
        var netRow = new double[n];
        for (var i = 0; i < n; i++)
        {
            var lot = lots[i];
            var selectable = lot.CostPerUnit is not null && !restricted.Contains(lot.LotId);
            var upper = selectable ? (double)decimal.Floor(lot.Quantity / increment) : 0.0;
            variables.Add(new DecisionVariable($"lot:{lot.LotId}", 0.0, upper, IsInteger: true));
            quantityRow[i] = 1.0;
            if (!selectable)
                continue;

            var gainPerIncrement = increment * (request.ClosePricePerUnit - lot.CostPerUnit!.Value);
            var longTerm = IsLongTerm(lot.OpenedOn, request.DisposalDate);
            netRow[i] = (double)gainPerIncrement;
            if (!longTerm)
                shortTermRow[i] = (double)gainPerIncrement;
            var score = request.Objective == LotReliefObjective.MinimizeEstimatedTax
                ? gainPerIncrement * (longTerm ? request.LongTermRate!.Value : request.ShortTermRate!.Value)
                : gainPerIncrement;
            objective[i] = (double)score + tieBreak * rank[i];
        }

        var constraints = new List<LinearConstraint>
        {
            LinearConstraint.Equal("quantity", quantityRow, (double)(request.QuantityToClose / increment)),
        };
        if (request.MaxShortTermGain is { } maxShortTerm)
            constraints.Add(LinearConstraint.AtMost("max-short-term-gain", shortTermRow, (double)maxShortTerm));
        if (request.MaxNetRealizedGain is not null || request.MinNetRealizedGain is not null)
            constraints.Add(new LinearConstraint("net-realized-gain", netRow,
                request.MinNetRealizedGain is { } min ? (double)min : double.NegativeInfinity,
                request.MaxNetRealizedGain is { } max ? (double)max : double.PositiveInfinity));

        var comparison = new[]
        {
            Ordered("FIFO", request, restricted, lots.OrderBy(static l => l.OpenedOn).ThenBy(static l => l.LotId, StringComparer.Ordinal)),
            Ordered("LIFO", request, restricted, lots.OrderByDescending(static l => l.OpenedOn).ThenBy(static l => l.LotId, StringComparer.Ordinal)),
            Hifo(request, restricted),
        };

        var problem = new OptimizationProblem("tax-lot-relief", variables, objective, constraints);
        var result = _engine.Solve(problem, tolerances, cancellationToken);
        if (!result.IsUsable)
        {
            var diagnostics = result.Diagnostics.ToList();
            if (result.Status == OptimizationStatus.Infeasible)
                diagnostics.Add(InfeasibleHint(request, restricted));
            return new LotReliefResult(result.Status, result, request.Currency, null, comparison, diagnostics, assumptions);
        }

        // Publish whole increments only; the decimal plan below is the authority for every figure.
        var quantities = new decimal[n];
        for (var i = 0; i < n; i++)
            quantities[i] = Math.Max(0m, Math.Round((decimal)result.Solution![i], MidpointRounding.AwayFromZero)) * increment;

        var plan = Evaluate(OptimizedMethod, request, Enumerable.Range(0, n)
            .Where(i => quantities[i] > 0m)
            .Select(i => (lots[i], quantities[i])).ToList(), []);
        var verification = VerifyPlan(request, restricted, plan, quantities, comparison);
        if (verification.Count > 0)
            return new LotReliefResult(OptimizationStatus.VerificationFailed, result, request.Currency, null, comparison,
                ["The solver proposal failed Meridian's decimal re-verification.", .. verification], assumptions);

        return new LotReliefResult(OptimizationStatus.Optimal, result, request.Currency, plan, comparison, [], assumptions);
    }

    /// <summary>Long-term when the disposal date is after the first anniversary of the opening date.</summary>
    public static bool IsLongTerm(DateOnly openedOn, DateOnly disposalDate) => disposalDate > openedOn.AddYears(1);

    /// <summary>Decimal re-computation of a plan from (lot, quantity) pairs, independent of the solver.</summary>
    internal static LotReliefPlan Evaluate(
        string method,
        LotReliefRequest request,
        IReadOnlyList<(LotReliefCandidate Lot, decimal Quantity)> relief,
        IReadOnlyList<string> notes)
    {
        var slices = new List<LotReliefSlice>(relief.Count);
        var incomplete = false;
        decimal shortTerm = 0m, longTerm = 0m;
        foreach (var (lot, quantity) in relief)
        {
            var isLong = IsLongTerm(lot.OpenedOn, request.DisposalDate);
            decimal? gain = lot.CostPerUnit is { } cost ? quantity * (request.ClosePricePerUnit - cost) : null;
            slices.Add(new LotReliefSlice(lot.LotId, lot.OpenedOn, quantity, lot.CostPerUnit, isLong, gain));
            if (gain is null)
                incomplete = true;
            else if (isLong)
                longTerm += gain.Value;
            else
                shortTerm += gain.Value;
        }

        var planNotes = notes.ToList();
        var relieved = relief.Sum(static r => r.Quantity);
        if (relieved != request.QuantityToClose)
        {
            planNotes.Add($"Relievable lots supply {relieved} of the {request.QuantityToClose} units requested.");
            return new LotReliefPlan(method, LotReliefPlanStatus.InsufficientQuantity, slices, null, null, null, null, planNotes);
        }
        if (incomplete)
        {
            planNotes.Add("This method relieves a lot with an unknown cost basis; realized figures are incomplete, not zero.");
            return new LotReliefPlan(method, LotReliefPlanStatus.Incomplete, slices, null, null, null, null, planNotes);
        }

        var net = shortTerm + longTerm;
        decimal? tax = request.ShortTermRate is { } st && request.LongTermRate is { } lt ? shortTerm * st + longTerm * lt : null;
        if (tax is null)
            planNotes.Add("No estimated tax: both character rates are required.");

        var tolerance = request.MonetaryTolerance;
        var breaches = new List<string>();
        if (request.MaxShortTermGain is { } maxShortTerm && shortTerm > maxShortTerm + tolerance)
            breaches.Add($"Short-term gain {shortTerm} exceeds the {maxShortTerm} limit.");
        if (request.MaxNetRealizedGain is { } maxNet && net > maxNet + tolerance)
            breaches.Add($"Net realized gain {net} exceeds the {maxNet} limit.");
        if (request.MinNetRealizedGain is { } minNet && net < minNet - tolerance)
            breaches.Add($"Net realized gain {net} is below the {minNet} floor.");
        planNotes.AddRange(breaches);
        var breached = breaches.Count > 0;
        return new LotReliefPlan(method, breached ? LotReliefPlanStatus.ViolatesLimits : LotReliefPlanStatus.Complete,
            slices, shortTerm, longTerm, net, tax, planNotes);
    }

    /// <summary>
    /// Tie-break per increment per rank step, bounded so that its total contribution
    /// (at most total increments × highest rank × value) is no more than a quarter of the
    /// monetary tolerance used by the decimal dominance checks.
    /// </summary>
    internal static double ScaledTieBreak(LotReliefRequest request, int lotCount)
    {
        var totalIncrements = (double)(request.QuantityToClose / request.QuantityIncrement);
        var highestRank = Math.Max(1, lotCount - 1);
        if (totalIncrements <= 0)
            return TieBreakPerIncrement;
        var bound = (double)request.MonetaryTolerance / (4.0 * totalIncrements * highestRank);
        return Math.Min(TieBreakPerIncrement, bound);
    }

    private static LotReliefPlan Ordered(string method, LotReliefRequest request, HashSet<string> restricted, IEnumerable<LotReliefCandidate> order)
    {
        var notes = new List<string>();
        if (restricted.Count > 0)
            notes.Add("Restricted lots are skipped.");
        var remaining = request.QuantityToClose;
        var relief = new List<(LotReliefCandidate, decimal)>();
        foreach (var lot in order)
        {
            if (remaining <= 0m)
                break;
            if (restricted.Contains(lot.LotId))
                continue;
            var take = Math.Min(remaining, decimal.Floor(lot.Quantity / request.QuantityIncrement) * request.QuantityIncrement);
            if (take <= 0m)
                continue;
            relief.Add((lot, take));
            remaining -= take;
        }
        return Evaluate(method, request, relief, notes);
    }

    private static LotReliefPlan Hifo(LotReliefRequest request, HashSet<string> restricted)
    {
        // HIFO cannot rank a lot whose cost is unknown, so it is incomplete whenever one is relievable.
        var unknown = request.Lots.Where(l => l.CostPerUnit is null && !restricted.Contains(l.LotId)).ToList();
        if (unknown.Count > 0)
            return new LotReliefPlan("HIFO", LotReliefPlanStatus.Incomplete, [], null, null, null, null,
                [$"HIFO cannot order lots with an unknown cost basis ({string.Join(", ", unknown.Select(static l => l.LotId))}); figures are incomplete, not zero."]);
        return Ordered("HIFO", request, restricted, request.Lots
            .OrderByDescending(static l => l.CostPerUnit)
            .ThenBy(static l => l.OpenedOn)
            .ThenBy(static l => l.LotId, StringComparer.Ordinal));
    }

    private static List<string> VerifyPlan(
        LotReliefRequest request,
        HashSet<string> restricted,
        LotReliefPlan plan,
        IReadOnlyList<decimal> quantities,
        IReadOnlyList<LotReliefPlan> comparison)
    {
        var issues = new List<string>();
        for (var i = 0; i < request.Lots.Count; i++)
        {
            var lot = request.Lots[i];
            if (quantities[i] > lot.Quantity)
                issues.Add($"Lot {lot.LotId} relieves {quantities[i]}, more than its open {lot.Quantity}.");
            if (quantities[i] > 0m && restricted.Contains(lot.LotId))
                issues.Add($"Restricted lot {lot.LotId} was relieved.");
            if (quantities[i] > 0m && lot.CostPerUnit is null)
                issues.Add($"Lot {lot.LotId} with an unknown cost basis was relieved.");
        }
        if (plan.Status != LotReliefPlanStatus.Complete)
            issues.AddRange(plan.Notes.Count > 0 ? plan.Notes : [$"Decimal plan status is {plan.Status}."]);
        if (issues.Count > 0)
            return issues;

        // Dominance: a complete conventional method that meets every limit is itself a feasible plan,
        // so a proven optimum can never be worse. A violation means the proposal is not trustworthy.
        // Only methods that meet the limits exactly are feasible in the solved model; a method within
        // the monetary tolerance of a limit but over it is labelled Complete for display, yet it is not
        // an alternative the optimiser was allowed to choose, so it cannot dominate the proposal.
        var planScore = Score(request, plan);
        foreach (var method in comparison.Where(m => m.Status == LotReliefPlanStatus.Complete && MeetsLimitsExactly(request, m)))
        {
            if (Score(request, method) is { } methodScore && planScore is { } score && score > methodScore + request.MonetaryTolerance)
                issues.Add($"{method.Method} achieves {methodScore} against the optimised {score}; the proposal is dominated.");
        }
        return issues;
    }

    /// <summary>
    /// Whether a plan's decimal figures satisfy every gain limit with no tolerance allowance, which
    /// is the feasibility boundary of the optimisation model's constraints.
    /// </summary>
    private static bool MeetsLimitsExactly(LotReliefRequest request, LotReliefPlan plan) =>
        !(request.MaxShortTermGain is { } maxShortTerm && plan.ShortTermGain is { } shortTerm && shortTerm > maxShortTerm)
        && !(request.MaxNetRealizedGain is { } maxNet && plan.NetRealizedGain is { } net && net > maxNet)
        && !(request.MinNetRealizedGain is { } minNet && plan.NetRealizedGain is { } floorNet && floorNet < minNet);

    private static decimal? Score(LotReliefRequest request, LotReliefPlan plan) =>
        request.Objective == LotReliefObjective.MinimizeEstimatedTax ? plan.EstimatedTax : plan.NetRealizedGain;

    private static string InfeasibleHint(LotReliefRequest request, HashSet<string> restricted)
    {
        var relievable = request.Lots
            .Where(l => l.CostPerUnit is not null && !restricted.Contains(l.LotId))
            .Sum(l => decimal.Floor(l.Quantity / request.QuantityIncrement) * request.QuantityIncrement);
        return relievable < request.QuantityToClose
            ? $"Only {relievable} units are relievable (known cost, not restricted) against {request.QuantityToClose} requested."
            : "The requested gain limits cannot all hold for this quantity; relax a limit or change the quantity.";
    }

    private static List<string> Assumptions(LotReliefRequest request)
    {
        var list = new List<string>
        {
            $"All amounts are in {request.Currency}; lots in another currency are rejected, never converted.",
            "Long-term means the disposal date is after the first anniversary of the lot's opening date; other holding rules are not modelled.",
            "Estimated tax is Σ realized gain × character rate; losses are valued at their own character rate. Loss-netting order, carryforward limits, wash-sale disallowance and fees are not modelled.",
            $"Quantities are whole multiples of {request.QuantityIncrement} (mixed-integer program).",
            "Lots with an unknown cost basis or listed as restricted are never relieved by the optimiser.",
            "Decision support, not tax advice: the plan carries no order or ledger authority. Relief is applied only through the governed SpecificId selection path.",
        };
        list.Add(request.Objective == LotReliefObjective.MinimizeEstimatedTax
            ? $"Objective: minimise estimated tax at {request.ShortTermRate:0.####} short-term and {request.LongTermRate:0.####} long-term."
            : "Objective: minimise net realized gain.");
        if (request.MaxShortTermGain is { } st)
            list.Add($"Realized short-term gain may not exceed {st} {request.Currency}.");
        if (request.MaxNetRealizedGain is { } maxNet)
            list.Add($"Net realized gain may not exceed {maxNet} {request.Currency}.");
        if (request.MinNetRealizedGain is { } minNet)
            list.Add($"Net realized gain must be at least {minNet} {request.Currency}.");
        return list;
    }

    private static List<string> Validate(LotReliefRequest request)
    {
        var issues = new List<string>();
        if (string.IsNullOrWhiteSpace(request.Currency))
            issues.Add("A request currency is required.");
        if (request.Lots is null || request.Lots.Count == 0)
        {
            issues.Add("At least one open lot is required.");
            return issues;
        }
        if (request.QuantityIncrement <= 0m)
            issues.Add("The quantity increment must be positive.");
        else if (request.QuantityToClose <= 0m || request.QuantityToClose % request.QuantityIncrement != 0m)
            issues.Add($"The quantity to close must be a positive multiple of {request.QuantityIncrement}.");
        if (request.ClosePricePerUnit < 0m)
            issues.Add("The close price must not be negative.");
        if (request.MonetaryTolerance < 0m)
            issues.Add("The monetary tolerance must not be negative.");
        if (request.MinNetRealizedGain is { } min && request.MaxNetRealizedGain is { } max && min > max)
            issues.Add("The net realized gain floor exceeds its ceiling.");
        if (request.ShortTermRate is < 0m or > 1m || request.LongTermRate is < 0m or > 1m)
            issues.Add("Character rates must lie between 0 and 1.");
        if (request.Objective == LotReliefObjective.MinimizeEstimatedTax && (request.ShortTermRate is null || request.LongTermRate is null))
            issues.Add("Minimising estimated tax requires explicit short-term and long-term rates; Meridian does not assume a tax regime.");

        foreach (var duplicate in request.Lots.GroupBy(static l => l.LotId, StringComparer.Ordinal).Where(static g => g.Count() > 1))
            issues.Add($"Lot '{duplicate.Key}' is listed more than once.");
        foreach (var lot in request.Lots)
        {
            if (string.IsNullOrWhiteSpace(lot.LotId))
                issues.Add("Every lot needs an id.");
            if (!string.Equals(lot.Currency, request.Currency, StringComparison.Ordinal))
                issues.Add($"Lot '{lot.LotId}' is in {lot.Currency}, not {request.Currency}; supply FX-converted cost explicitly.");
            if (lot.Quantity <= 0m)
                issues.Add($"Lot '{lot.LotId}' must have a positive open quantity; short lots are not supported.");
            if (lot.CostPerUnit is < 0m)
                issues.Add($"Lot '{lot.LotId}' has a negative cost per unit.");
            if (lot.OpenedOn > request.DisposalDate)
                issues.Add($"Lot '{lot.LotId}' opens after the disposal date.");
        }
        var ids = request.Lots.Select(static l => l.LotId).ToHashSet(StringComparer.Ordinal);
        foreach (var unknown in (request.RestrictedLotIds ?? []).Where(id => !ids.Contains(id)))
            issues.Add($"Restricted lot '{unknown}' is not among the open lots.");
        return issues;
    }

    private static LotReliefResult Invalid(LotReliefRequest request, OptimizationTolerances tolerances, List<string> issues, List<string> assumptions)
    {
        var result = new OptimizationResult("tax-lot-relief", OptimizationStatus.InvalidProblem, null, null, null, null, null, null,
            tolerances, issues, 0, TimeSpan.Zero);
        return new LotReliefResult(OptimizationStatus.InvalidProblem, result, request.Currency ?? string.Empty, null, [], issues, assumptions);
    }
}
