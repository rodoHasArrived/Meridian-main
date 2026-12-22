namespace Meridian.Optimization.Portfolio;

/// <summary>
/// Converts target weights into whole tradable quantities within available cash, as a mixed-integer program
/// solved by the reviewed HiGHS release: minimise Σ|final value − target value| over assets and cash, plus fees. The
/// absolute-deviation formulation follows PyPortfolioOpt's <c>DiscreteAllocation.lp_portfolio</c> (MIT, reference
/// only; no code is copied). The output is a proposal: it carries no order authority and changes no portfolio record.
/// </summary>
public sealed class WholeUnitAllocator
{
    public const string OptimizedMethod = "Optimized";
    public const string RoundDownMethod = "RoundDown";
    public const string GreedyMethod = "Greedy";

    /// <summary>Accepted excess of Σ weights over one, and of a weight below zero, from upstream solver tolerance.</summary>
    public const decimal WeightTolerance = 0.000001m;

    // Above these the binary64 model can no longer resolve a cent, or integer steps, reliably.
    private const decimal MaxPortfolioValue = 1_000_000_000_000m;
    private const decimal MaxLots = 1_000_000_000m;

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
        var portfolioValue = request.AvailableCash + request.Assets.Sum(static a => a.CurrentQuantity * a.Price * a.Multiplier);
        if (portfolioValue is <= 0m or > MaxPortfolioValue)
            return Refused(request, tolerances, portfolioValue, [$"Total portfolio value must be positive and at most {MaxPortfolioValue}."]);
        Terms[] terms = [.. request.Assets.Select(asset => Terms.From(asset, request, portfolioValue))];
        foreach (var term in terms.Where(static t => t.MaxBuyLots > MaxLots || t.MaxSellLots > MaxLots))
            issues.Add($"'{term.Asset.AssetId}' could trade more than {MaxLots} increments; use a larger quantity increment or a maximum quantity.");
        if (issues.Count > 0)
            return Refused(request, tolerances, portfolioValue, issues);
        var assumptions = Assumptions(request);

        var targetCash = portfolioValue - terms.Sum(static t => t.TargetValue);
        WholeUnitPlan[] comparison =
        [
            Evaluate(RoundDownMethod, request, terms, portfolioValue, targetCash, Round(request, terms, targetCash, greedy: false)),
            Evaluate(GreedyMethod, request, terms, portfolioValue, targetCash, Round(request, terms, targetCash, greedy: true)),
        ];

        var unreachable = terms.Where(static t => t.MinNetLots > t.MaxNetLots)
            .Select(static t => $"'{t.Asset.AssetId}' has no whole increment between its minimum and maximum quantity.").ToList();
        if (unreachable.Count > 0)
            return Unusable(request, OptimizationStatus.Infeasible, WithoutSolver(OptimizationStatus.Infeasible, tolerances, unreachable),
                portfolioValue, comparison, unreachable, assumptions);

        var solved = _engine.Solve(BuildProblem(request, terms, targetCash), tolerances, cancellationToken);
        if (!solved.IsUsable)
        {
            var diagnostics = solved.Diagnostics.ToList();
            if (solved.Status == OptimizationStatus.Infeasible)
                diagnostics.Add("The quantity limits, cash reserve and available cash cannot all hold in whole increments. Relax a limit or add cash.");
            return Unusable(request, solved.Status, solved, portfolioValue, comparison, diagnostics, assumptions);
        }

        // Publish whole increments only. Buying and selling the same asset nets to one trade, which never costs more.
        var n = terms.Length;
        var lots = new decimal[n];
        for (var i = 0; i < n; i++)
            lots[i] = Math.Round((decimal)solved.Solution![i]) - Math.Round((decimal)solved.Solution[n + i]);
        var plan = Evaluate(OptimizedMethod, request, terms, portfolioValue, targetCash, lots);
        var rejected = plan.Breaches.ToList();
        // The solver stops within a relative gap, which exceeds a cent on very large tracking costs.
        var tie = request.MonetaryTolerance + plan.TrackingCost * (decimal)Math.Min(1.0, tolerances.MipRelativeGap);
        foreach (var method in comparison.Where(static m => m.Breaches.Count == 0))
            if (plan.TrackingCost > method.TrackingCost + tie)
                rejected.Add($"{method.Method} tracks at {method.TrackingCost} against the optimised {plan.TrackingCost}; the proposal is dominated.");
        return rejected.Count > 0
            ? Unusable(request, OptimizationStatus.VerificationFailed, solved, portfolioValue, comparison,
                ["The solver proposal failed Meridian's decimal re-verification.", .. rejected], assumptions)
            : new WholeUnitAllocationResult(OptimizationStatus.Optimal, solved, request.Currency, portfolioValue, plan, comparison, [], assumptions);
    }

    /// <summary>Exact decimal economics of one asset, per quantity increment where stated.</summary>
    private sealed record Terms(WholeUnitAsset Asset, decimal LotValue, decimal LotFee, decimal CurrentValue, decimal TargetValue,
        decimal MaxBuyLots, decimal MaxSellLots, decimal? MinNetLots, decimal? MaxNetLots)
    {
        public static Terms From(WholeUnitAsset asset, WholeUnitAllocationRequest request, decimal portfolioValue)
        {
            var lotValue = asset.QuantityIncrement * asset.Price * asset.Multiplier;
            var lotFee = asset.QuantityIncrement * asset.FeePerUnit + lotValue * asset.FeeRate;
            // No purchase can use more than all cash plus everything the portfolio could be sold for.
            if (lotValue <= 0m)
                throw new OverflowException("The value of one quantity increment is below decimal precision.");
            var spendable = (request.SaleProceedsFundPurchases ? portfolioValue : request.AvailableCash) - request.MinimumCash;
            var buyLots = Math.Max(0m, decimal.Floor(spendable / (lotValue + lotFee)));
            // A maximum further away than cash can reach is not binding; dividing by the increment could then only overflow.
            decimal? maxNet = asset.MaxQuantity is not { } max || max - asset.CurrentQuantity >= buyLots * asset.QuantityIncrement ? null
                : decimal.Floor((max - asset.CurrentQuantity) / asset.QuantityIncrement);
            decimal? minNet = asset.MinQuantity is { } min ? decimal.Ceiling((min - asset.CurrentQuantity) / asset.QuantityIncrement) : null;
            return new(asset, lotValue, lotFee, asset.CurrentQuantity * asset.Price * asset.Multiplier,
                Math.Max(0m, asset.TargetWeight) * portfolioValue,
                Math.Max(0m, Math.Min(buyLots, maxNet ?? buyLots)),
                request.AllowSales ? decimal.Floor(asset.CurrentQuantity / asset.QuantityIncrement) : 0m, minNet, maxNet);
        }
    }

    /// <summary>Cash that may be spent without sale proceeds: none, not a negative amount, while the reserve itself is short.</summary>
    private static decimal PurchaseBudget(WholeUnitAllocationRequest request) => Math.Max(0m, request.AvailableCash - request.MinimumCash);

    private static OptimizationProblem BuildProblem(WholeUnitAllocationRequest request, Terms[] terms, decimal targetCash)
    {
        // Columns: buys, sells (whole increments), asset deviations, cash deviation.
        var n = terms.Length;
        var width = 3 * n + 1;
        var variables = new List<DecisionVariable>(width);
        variables.AddRange(terms.Select(static t => new DecisionVariable($"buy:{t.Asset.AssetId}", 0, (double)t.MaxBuyLots, IsInteger: true)));
        variables.AddRange(terms.Select(static t => new DecisionVariable($"sell:{t.Asset.AssetId}", 0, (double)t.MaxSellLots, IsInteger: true)));
        variables.AddRange(terms.Select(static t => new DecisionVariable($"deviation:{t.Asset.AssetId}", 0, double.PositiveInfinity)));
        variables.Add(new DecisionVariable("deviation:cash", 0, double.PositiveInfinity));
        var objective = new double[width];
        Array.Fill(objective, 1.0, 2 * n, n + 1);
        for (var i = 0; i < n; i++)
            objective[i] = objective[n + i] = (double)terms[i].LotFee;

        var rows = new List<LinearConstraint>();
        var purchases = new double[width];
        var spend = new double[width];
        var invested = new double[width];
        for (var i = 0; i < n; i++)
        {
            var term = terms[i];
            purchases[i] = spend[i] = (double)(term.LotValue + term.LotFee);
            spend[n + i] = -(double)(term.LotValue - term.LotFee);
            invested[i] = (double)term.LotValue;
            invested[n + i] = -(double)term.LotValue;

            var above = new double[width];
            above[i] = (double)term.LotValue;
            above[n + i] = -(double)term.LotValue;
            var below = (double[])above.Clone();
            above[2 * n + i] = -1.0;
            below[2 * n + i] = 1.0;
            var gap = (double)(term.TargetValue - term.CurrentValue);
            rows.Add(LinearConstraint.AtMost($"above-target:{term.Asset.AssetId}", above, gap));
            rows.Add(LinearConstraint.AtLeast($"below-target:{term.Asset.AssetId}", below, gap));

            if (term.MinNetLots is not null || term.MaxNetLots is not null)
            {
                // Limits in whole increments, so rounding a feasible solution cannot cross them.
                var net = new double[width];
                net[i] = 1.0;
                net[n + i] = -1.0;
                rows.Add(new LinearConstraint($"quantity:{term.Asset.AssetId}", net,
                    term.MinNetLots is { } min ? (double)min : double.NegativeInfinity,
                    term.MaxNetLots is { } max ? (double)max : double.PositiveInfinity));
            }
        }

        var spendable = (double)(request.AvailableCash - request.MinimumCash);
        rows.Add(LinearConstraint.AtMost("cash-after-trading", spend, spendable));
        if (!request.SaleProceedsFundPurchases)
            rows.Add(LinearConstraint.AtMost("purchases-from-available-cash", purchases, (double)PurchaseBudget(request)));
        // Cash before fees = available − net invested. Fees are a separate cost: were they inside the deviation, a portfolio
        // with spare cash would score better by buying and selling the same asset just to pay them.
        var cashLow = (double[])invested.Clone();
        var cashHigh = (double[])invested.Clone();
        cashLow[^1] = -1.0;
        cashHigh[^1] = 1.0;
        var cashGap = (double)(request.AvailableCash - targetCash);
        rows.Add(LinearConstraint.AtMost("cash-below-target", cashLow, cashGap));
        rows.Add(LinearConstraint.AtLeast("cash-above-target", cashHigh, cashGap));
        return new OptimizationProblem("whole-unit-allocation", variables, objective, rows);
    }

    /// <summary>Decimal recomputation of signed increments per asset, independent of the solver.</summary>
    private static WholeUnitPlan Evaluate(string method, WholeUnitAllocationRequest request, Terms[] terms, decimal portfolioValue,
        decimal targetCash, decimal[] lots)
    {
        var lines = new List<WholeUnitLine>(terms.Length);
        var breaches = new List<string>();
        decimal purchases = 0m, proceeds = 0m, purchaseFees = 0m, saleFees = 0m, deviation = 0m;
        for (var i = 0; i < terms.Length; i++)
        {
            var (asset, trade) = (terms[i].Asset, lots[i] * terms[i].Asset.QuantityIncrement);
            var tradeValue = trade * asset.Price * asset.Multiplier;
            var fee = Math.Abs(trade) * asset.FeePerUnit + Math.Abs(tradeValue) * asset.FeeRate;
            var quantity = asset.CurrentQuantity + trade;
            var value = quantity * asset.Price * asset.Multiplier;
            if (trade > 0m)
            {
                purchases += tradeValue;
                purchaseFees += fee;
            }
            else
            {
                proceeds -= tradeValue;
                saleFees += fee;
            }
            deviation += Math.Abs(value - terms[i].TargetValue);
            lines.Add(new(asset.AssetId, asset.CurrentQuantity, trade, quantity, terms[i].TargetValue, value, asset.TargetWeight, value / portfolioValue, fee));

            if (quantity < 0m)
                breaches.Add($"'{asset.AssetId}' would be sold short.");
            if (trade < 0m && !request.AllowSales)
                breaches.Add($"'{asset.AssetId}' would be sold, but sales are not allowed.");
            if (quantity < asset.MinQuantity)
                breaches.Add($"'{asset.AssetId}' holds {quantity}, below its minimum {asset.MinQuantity}.");
            if (quantity > asset.MaxQuantity)
                breaches.Add($"'{asset.AssetId}' holds {quantity}, above its maximum {asset.MaxQuantity}.");
        }

        var ending = request.AvailableCash - purchases - purchaseFees + proceeds - saleFees;
        if (ending < request.MinimumCash)
            breaches.Add($"Ending cash {ending} is below the required {request.MinimumCash}.");
        if (!request.SaleProceedsFundPurchases && purchases + purchaseFees > PurchaseBudget(request))
            breaches.Add($"Purchases cost {purchases + purchaseFees}, more than the {PurchaseBudget(request)} available without sale proceeds.");
        return new(method, lines, purchases, proceeds, purchaseFees + saleFees, ending, targetCash,
            deviation + Math.Abs(request.AvailableCash - purchases + proceeds - targetCash) + purchaseFees + saleFees, breaches);
    }

    /// <summary>
    /// Conventional rounding: move each asset toward its target in whole increments without passing it, largest gap first,
    /// while cash lasts. Greedy then keeps adding the one affordable increment that most reduces tracking cost.
    /// </summary>
    private static decimal[] Round(WholeUnitAllocationRequest request, Terms[] terms, decimal targetCash, bool greedy)
    {
        var lots = new decimal[terms.Length];
        var budget = request.AvailableCash - request.MinimumCash;
        var cashBeforeFees = request.AvailableCash;
        for (var i = 0; i < terms.Length; i++)
        {
            var excess = terms[i].CurrentValue - terms[i].TargetValue;
            if (excess <= 0m || terms[i].MaxSellLots == 0m)
                continue;
            var sold = Math.Min(terms[i].MaxSellLots, decimal.Floor(excess / terms[i].LotValue));
            lots[i] = -sold;
            var proceeds = sold * (terms[i].LotValue - terms[i].LotFee);
            cashBeforeFees += sold * terms[i].LotValue;
            if (request.SaleProceedsFundPurchases || proceeds < 0m)
                budget += proceeds;
        }

        void Buy(int i, decimal count)
        {
            var cost = count * (terms[i].LotValue + terms[i].LotFee);
            lots[i] += count;
            budget -= cost;
            cashBeforeFees -= count * terms[i].LotValue;
        }

        foreach (var i in Enumerable.Range(0, terms.Length).OrderByDescending(i => terms[i].TargetValue - terms[i].CurrentValue).ThenBy(static i => i))
        {
            var gap = terms[i].TargetValue - terms[i].CurrentValue;
            var count = gap <= 0m || budget <= 0m ? 0m
                : Math.Min(decimal.Floor(gap / terms[i].LotValue), decimal.Floor(budget / (terms[i].LotValue + terms[i].LotFee)));
            Buy(i, count);
        }

        // Every pass strictly improves and an asset gains at most one increment past its target, so 2n passes are ample.
        for (var pass = 0; greedy && pass < 2 * terms.Length; pass++)
        {
            var (best, improvement) = (-1, 0m);
            for (var i = 0; i < terms.Length; i++)
            {
                var cost = terms[i].LotValue + terms[i].LotFee;
                if (lots[i] < 0m || cost > budget)
                    continue;
                var off = terms[i].CurrentValue + lots[i] * terms[i].LotValue - terms[i].TargetValue;
                var gain = Math.Abs(off) - Math.Abs(off + terms[i].LotValue) + Math.Abs(cashBeforeFees - targetCash)
                    - Math.Abs(cashBeforeFees - terms[i].LotValue - targetCash) - terms[i].LotFee;
                if (gain > improvement)
                    (best, improvement) = (i, gain);
            }
            if (best < 0)
                break;
            Buy(best, 1m);
        }
        return lots;
    }

    private static List<string> Validate(WholeUnitAllocationRequest request)
    {
        var issues = new List<string>();
        if (string.IsNullOrWhiteSpace(request.Currency))
            issues.Add("A request currency is required.");
        if (request.AvailableCash < 0m)
            issues.Add("Available cash must not be negative.");
        if (request.MinimumCash < 0m)
            issues.Add("The cash reserve must not be negative.");
        if (request.MonetaryTolerance < 0m)
            issues.Add("The monetary tolerance must not be negative.");
        if (request.SaleProceedsFundPurchases && !request.AllowSales)
            issues.Add("Sale proceeds cannot fund purchases when sales are not allowed.");
        if (request.Assets is null || request.Assets.Count == 0)
        {
            issues.Add("At least one target asset is required.");
            return issues;
        }
        if (request.Assets.Any(static a => a is null))
        {
            issues.Add("Target assets must not contain an empty entry.");
            return issues;
        }
        foreach (var duplicate in request.Assets.GroupBy(static a => a.AssetId, StringComparer.Ordinal).Where(static g => g.Count() > 1))
            issues.Add($"Asset '{duplicate.Key}' is listed more than once.");
        foreach (var asset in request.Assets)
        {
            var id = asset.AssetId;
            if (string.IsNullOrWhiteSpace(id))
                issues.Add("Every asset needs an id.");
            if (!string.Equals(asset.Currency, request.Currency, StringComparison.Ordinal))
                issues.Add($"'{id}' is in {asset.Currency}, not {request.Currency}; supply FX-converted prices explicitly.");
            if (asset.Price <= 0m || asset.Multiplier <= 0m || asset.QuantityIncrement <= 0m)
                issues.Add($"'{id}' needs a positive price, multiplier and quantity increment.");
            if (asset.TargetWeight < -WeightTolerance || asset.TargetWeight > 1m + WeightTolerance)
                issues.Add($"'{id}' has target weight {asset.TargetWeight}; long-only weights between 0 and 1 are supported.");
            if (asset.CurrentQuantity < 0m)
                issues.Add($"'{id}' is held short; short positions are not supported.");
            if (asset.FeePerUnit < 0m || asset.FeeRate is < 0m or >= 1m)
                issues.Add($"'{id}' needs a nonnegative unit fee and a fee rate of at least 0 and below 1.");
            if (asset.MinQuantity < 0m || asset.MinQuantity > asset.MaxQuantity || asset.MaxQuantity < 0m)
                issues.Add($"'{id}' has contradictory or negative quantity limits.");
        }
        var total = request.Assets.Sum(static a => a.TargetWeight);
        if (total > 1m + WeightTolerance)
            issues.Add($"Target weights sum to {total}, above 1; they are not rescaled.");
        return issues;
    }

    private static List<string> Assumptions(WholeUnitAllocationRequest request) =>
    [
        $"All amounts are in {request.Currency}; other currencies are rejected, never converted.",
        "Weights are fractions of cash plus current holdings at the supplied prices. Any remainder below 1 is the cash target; weights are not rescaled.",
        "Objective: minimise the sum of absolute differences between final and target value across every asset and cash (before fees), plus fees. The solver stops within its relative gap (1e-9 by default) of the proven bound.",
        "Fees are per unit and proportional, unrounded. Minimum or per-order fees, taxes, accrued interest, spreads and price moves are not modelled.",
        !request.AllowSales ? "Existing holdings are never reduced."
            : request.SaleProceedsFundPurchases ? "Sale proceeds may fund purchases; settlement timing is not modelled."
            : "Purchases use available cash only; sale proceeds are left in cash.",
        $"Prices: {(string.IsNullOrWhiteSpace(request.PriceSource) ? "source not supplied" : request.PriceSource)}, {(request.PricesAsOf is { } at ? $"observed {at:O}" : "observation time not supplied")}. Freshness is not checked.",
        "This is a proposal. It places no order and changes no portfolio or accounting record.",
    ];

    private static OptimizationResult WithoutSolver(OptimizationStatus status, OptimizationTolerances tolerances, IReadOnlyList<string> reasons) =>
        new("whole-unit-allocation", status, null, null, null, null, null, null, tolerances, reasons, 0, TimeSpan.Zero);

    private static WholeUnitAllocationResult Refused(WholeUnitAllocationRequest request, OptimizationTolerances tolerances, decimal portfolioValue, IReadOnlyList<string> issues) =>
        Unusable(request, OptimizationStatus.InvalidProblem, WithoutSolver(OptimizationStatus.InvalidProblem, tolerances, issues), portfolioValue, [], issues, Assumptions(request));

    private static WholeUnitAllocationResult Unusable(WholeUnitAllocationRequest request, OptimizationStatus status, OptimizationResult optimization,
        decimal portfolioValue, IReadOnlyList<WholeUnitPlan> comparison, IReadOnlyList<string> diagnostics, IReadOnlyList<string> assumptions) =>
        new(status, optimization, request.Currency ?? string.Empty, portfolioValue, null, comparison, diagnostics, assumptions);
}
