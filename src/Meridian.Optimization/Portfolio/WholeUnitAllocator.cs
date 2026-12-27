namespace Meridian.Optimization.Portfolio;

/// <summary>
/// Converts target weights into whole tradable quantities within available cash, as a mixed-integer program solved by
/// the reviewed HiGHS release: minimise Σ|final value − target value| over assets and cash, plus trading costs. The
/// absolute-deviation formulation follows PyPortfolioOpt's <c>DiscreteAllocation.lp_portfolio</c> (MIT, reference
/// only; no code is copied). The output is a proposal: it carries no order authority and changes no portfolio record.
/// </summary>
public sealed partial class WholeUnitAllocator
{
    public const string OptimizedMethod = "Optimized";
    public const string RoundDownMethod = "RoundDown";
    public const string GreedyMethod = "Greedy";
    public const int MaxAssets = 250;

    /// <summary>Accepted excess of Σ weights over one, and of a long-only weight below zero, from upstream solver tolerance.</summary>
    public const decimal WeightTolerance = 0.000001m;

    // Above these the binary64 model can no longer resolve a cent, or integer steps, reliably.
    private const decimal MaxPortfolioValue = 1_000_000_000_000m;
    private const decimal MaxLots = 1_000_000_000m;
    private const decimal MaxLotsWithOrderFee = 100_000_000m;

    private readonly OptimizationEngine _engine;

    public WholeUnitAllocator(OptimizationEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _engine = engine;
    }

    public WholeUnitAllocationResult Allocate(
        WholeUnitAllocationRequest request,
        OptimizationTolerances? tolerances = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        tolerances ??= OptimizationTolerances.Default;
        try
        {
            return AllocateCore(request, tolerances, cancellationToken);
        }
        catch (ArithmeticException)
        {
            return Refused(request, tolerances, 0m, ["The request exceeds the supported decimal range."]);
        }
    }

    private WholeUnitAllocationResult AllocateCore(WholeUnitAllocationRequest request, OptimizationTolerances tolerances, CancellationToken cancellationToken)
    {
        var issues = Validate(request);
        if (issues.Count > 0)
            return Refused(request, tolerances, 0m, issues);
        var portfolioValue = request.AvailableCash + request.Assets.Sum(static a => a.CurrentQuantity * UnitValue(a));
        if (portfolioValue is <= 0m or > MaxPortfolioValue)
            return Refused(request, tolerances, portfolioValue, [$"Total portfolio value must be positive and at most {MaxPortfolioValue}."]);
        var book = new Book(request, portfolioValue, [.. request.Assets.Select(asset => Terms.From(asset, request, portfolioValue))]);
        foreach (var term in book.Terms.Where(static t => t.MaxBuyLots > MaxLots || t.MaxSellLots > MaxLots))
            issues.Add($"'{term.Asset.AssetId}' could trade more than {MaxLots} increments; use a larger quantity increment or a maximum quantity.");
        // The order switch is resolved to a billionth, so beyond this a single increment could slip past its fee.
        foreach (var term in book.Terms.Where(static t => t.HasOrderSwitch && Math.Max(t.MaxBuyLots, t.MaxSellLots) is > MaxLotsWithOrderFee and <= MaxLots))
            issues.Add($"'{term.Asset.AssetId}' has a minimum or per-order fee and could trade more than {MaxLotsWithOrderFee} increments; use a larger quantity increment.");
        if (issues.Count > 0)
            return Refused(request, tolerances, portfolioValue, issues);

        var assumptions = Assumptions(request);
        WholeUnitPlan[] comparison =
        [
            book.Evaluate(RoundDownMethod, book.Round(greedy: false, cancellationToken)),
            book.Evaluate(GreedyMethod, book.Round(greedy: true, cancellationToken)),
        ];
        var unreachable = book.Terms.Where(static t => t.MinNetLots > t.MaxNetLots)
            .Select(static t => $"'{t.Asset.AssetId}' has no whole increment between its minimum and maximum quantity.").ToList();
        if (unreachable.Count > 0)
            return Unusable(request, OptimizationStatus.Infeasible, WithoutSolver(OptimizationStatus.Infeasible, tolerances, unreachable),
                portfolioValue, comparison, unreachable, assumptions);

        // The solver accepts quantities within a billionth of whole, so its answer can overspend by a fraction of a cent once rounded.
        // Solve again with that much set aside rather than refuse a request that has a valid answer.
        var n = book.Terms.Length;
        var lots = new decimal[n];
        var cushion = 0m;
        OptimizationResult solved;
        for (var attempt = 0; ; attempt++)
        {
            solved = _engine.Solve(BuildProblem(book, cushion), tolerances, cancellationToken);
            if (!solved.IsUsable)
                break;
            // Publish whole increments only. Buying and selling the same asset nets to one trade, which never costs more.
            for (var i = 0; i < n; i++)
                lots[i] = Math.Round((decimal)solved.Solution![i]) - Math.Round((decimal)solved.Solution[n + i]);
            var excess = book.Excess(lots);
            if (excess == 0m || attempt == 2 || cushion + 2m * excess > request.MonetaryTolerance)
                break;
            cushion += 2m * excess;
        }
        if (cushion > 0m)
            assumptions.Insert(assumptions.Count - 1, $"The search kept {cushion} {request.Currency} aside to absorb solver rounding.");
        if (!solved.IsUsable)
        {
            var diagnostics = solved.Diagnostics.ToList();
            if (solved.Status == OptimizationStatus.Infeasible)
                diagnostics.Add("The quantity, cash, settlement, margin and exposure limits cannot all hold in whole increments. Relax a limit or add cash.");
            return Unusable(request, solved.Status, solved, portfolioValue, comparison, diagnostics, assumptions);
        }

        var plan = book.Evaluate(OptimizedMethod, lots);
        var rejected = plan.Breaches.ToList();
        // The solver stops within a relative gap, which exceeds a cent on very large tracking costs.
        var tie = request.MonetaryTolerance + plan.TrackingCost * (decimal)Math.Min(1.0, tolerances.MipRelativeGap);
        foreach (var method in comparison.Where(static m => m.Breaches.Count == 0))
            if (plan.TrackingCost > method.TrackingCost + tie)
                rejected.Add($"{method.Method} tracks at {method.TrackingCost} against the optimised {plan.TrackingCost}; the proposal is dominated.");
        // An almost-zero "order placed" switch could hide a fixed fee from the solver, so its objective must survive the decimal recount.
        if (plan.TrackingCost > (decimal)solved.Objective!.Value + tie + portfolioValue * 0.00000001m)
            rejected.Add($"The whole quantities cost {plan.TrackingCost}, more than the {solved.Objective.Value:0.####} the solver optimised.");
        return rejected.Count > 0
            ? Unusable(request, OptimizationStatus.VerificationFailed, solved, portfolioValue, comparison,
                ["The solver proposal failed Meridian's decimal re-verification.", .. rejected], assumptions)
            : new WholeUnitAllocationResult(OptimizationStatus.Optimal, solved, request.Currency, portfolioValue, plan, comparison, [], assumptions);
    }

    private static decimal UnitValue(WholeUnitAsset asset) => asset.Price * asset.Multiplier + asset.AccruedInterestPerUnit;
}
