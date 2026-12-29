namespace Meridian.Optimization.Portfolio;

public sealed partial class WholeUnitAllocator
{
    /// <summary>Collects sparse rows and columns, then writes the engine's dense problem.</summary>
    private sealed class ModelBuilder
    {
        private readonly List<DecisionVariable> _variables = [];
        private readonly List<double> _costs = [];
        private readonly List<(string Name, Dictionary<int, double> Terms, double Lower, double Upper)> _rows = [];

        public int Integer(string name, decimal upper, decimal cost) => Add(new DecisionVariable(name, 0, (double)upper, IsInteger: true), cost);

        public int Amount(string name, decimal cost) => Add(new DecisionVariable(name, 0, double.PositiveInfinity), cost);

        public void AddCost(int column, decimal cost) => _costs[column] += (double)cost;

        public void Row(string name, IEnumerable<(int Column, decimal Coefficient)> terms, decimal? lower, decimal? upper)
        {
            var row = new Dictionary<int, double>();
            foreach (var (column, coefficient) in terms)
                row[column] = row.GetValueOrDefault(column) + (double)coefficient;
            _rows.Add((name, row, lower is { } l ? (double)l : double.NegativeInfinity, upper is { } u ? (double)u : double.PositiveInfinity));
        }

        public OptimizationProblem Build(string name) => new(name, _variables, [.. _costs], [.. _rows.Select(row =>
        {
            var dense = new double[_variables.Count];
            foreach (var (column, value) in row.Terms)
                dense[column] = value;
            return new LinearConstraint(row.Name, dense, row.Lower, row.Upper);
        })]);

        private int Add(DecisionVariable variable, decimal cost)
        {
            _variables.Add(variable);
            _costs.Add((double)cost);
            return _variables.Count - 1;
        }
    }

    /// <param name="cushion">Amount every cash and exposure limit is tightened by, to absorb solver rounding.</param>
    /// <summary>Columns 0..n-1 are buys and n..2n-1 sells, in whole increments.</summary>
    private static OptimizationProblem BuildProblem(Book book, decimal cushion)
    {
        var (request, terms) = (book.Request, book.Terms);
        var n = terms.Length;
        var model = new ModelBuilder();
        foreach (var t in terms)
            model.Integer($"buy:{t.Asset.AssetId}", t.MaxBuyLots, t.BuyOther);
        foreach (var t in terms)
            model.Integer($"sell:{t.Asset.AssetId}", t.MaxSellLots, t.SellOther);

        // Linear cash terms by asset: paid for purchases, and received (as a negative payment) for sales.
        var paid = new List<(int, decimal)>[n];
        var spend = new List<(int, decimal)>[n];
        (int, decimal)[] Change(int i, decimal sign = 1m) => [(i, sign * terms[i].LotValue), (n + i, -sign * terms[i].LotValue)];
        for (var i = 0; i < n; i++)
        {
            var t = terms[i];
            var id = t.Asset.AssetId;
            paid[i] = [(i, t.LotValue + t.BuyOther), .. Fee("buy", i, t.BuyFee, t.MaxBuyLots)];
            spend[i] = [.. paid[i], (n + i, t.SellOther - t.LotValue), .. Fee("sell", n + i, t.SellFee, t.MaxSellLots)];

            var gap = t.TargetValue - t.CurrentValue;
            var deviation = model.Amount($"deviation:{id}", 1m);
            model.Row($"above-target:{id}", Change(i).Append((deviation, -1m)), null, gap);
            model.Row($"below-target:{id}", Change(i).Append((deviation, 1m)), gap, null);
            // Limits in whole increments, so rounding a feasible solution cannot cross them.
            if (t.MinNetLots is not null || t.MaxNetLots is not null)
                model.Row($"quantity:{id}", [(i, 1m), (n + i, -1m)], t.MinNetLots, t.MaxNetLots);

            (int, decimal)[] Fee(string side, int trade, decimal perLot, decimal maximum)
            {
                if (!t.HasOrderSwitch || maximum == 0m)
                {
                    model.AddCost(trade, perLot);
                    return [(trade, perLot)];
                }
                // The switch is one whenever anything trades. The proportional fee is then at least the minimum.
                var placed = model.Integer($"{side}-order:{id}", 1m, t.Asset.FeePerOrder);
                var fee = model.Amount($"{side}-fee:{id}", 1m);
                model.Row($"{side}-placed:{id}", [(trade, 1m), (placed, -maximum)], null, 0m);
                model.Row($"{side}-fee-proportional:{id}", [(fee, 1m), (trade, -perLot)], 0m, null);
                model.Row($"{side}-fee-minimum:{id}", [(fee, 1m), (placed, -t.Asset.MinimumFee)], 0m, null);
                return [(fee, 1m), (placed, t.Asset.FeePerOrder)];
            }
        }

        var all = Enumerable.Range(0, n).ToArray();
        var invested = all.SelectMany(i => Change(i)).ToList();
        var cash = spend.SelectMany(static s => s).ToList();
        var exposure = invested.ToList();
        var shorts = new (int, decimal)?[n];
        if (request.AllowShortPositions)
            foreach (var i in all)
            {
                var shorted = model.Amount($"short:{terms[i].Asset.AssetId}", 0m);
                model.Row($"short-value:{terms[i].Asset.AssetId}", Change(i).Append((shorted, 1m)), -terms[i].CurrentValue, null);
                cash.Add((shorted, book.MarginRate));
                exposure.Add((shorted, 2m)); // |value| = value + 2 × short value.
                shorts[i] = (shorted, book.MarginRate);
            }
        if (request.MaximumGrossExposure is { } gross)
            model.Row("gross-exposure", exposure, null, gross * book.PortfolioValue - terms.Sum(static t => t.CurrentValue) - cushion);
        model.Row("cash-after-trading", cash, null, request.AvailableCash - request.MinimumCash - cushion);
        if (!request.SaleProceedsFundPurchases)
            model.Row("purchases-from-available-cash", paid.SelectMany(static p => p), null, Math.Max(0m, book.PurchaseBudget - cushion));
        foreach (var date in book.SettlementDates)
        {
            var settled = all.Where(i => terms[i].Asset.SettlesOn <= date).ToArray();
            // Margin moves with each short as it settles, so short proceeds are never free and covering one releases what it held.
            model.Row($"settled-by:{date:yyyy-MM-dd}", settled.SelectMany(i => shorts[i] is { } margin ? spend[i].Append(margin) : spend[i]), null,
                Math.Max(0m, book.SettlementBudget - cushion) + book.MarginRate * settled.Sum(i => terms[i].CurrentShort));
        }

        // Cash before costs = available − net invested. Costs are separate: were they inside the deviation, a portfolio with
        // spare cash would score better by buying and selling the same asset just to pay them.
        var cashDeviation = model.Amount("deviation:cash", 1m);
        var cashGap = request.AvailableCash - book.TargetCash;
        model.Row("cash-below-target", invested.Append((cashDeviation, -1m)), null, cashGap);
        model.Row("cash-above-target", invested.Append((cashDeviation, 1m)), cashGap, null);
        return model.Build("whole-unit-allocation");
    }
}
