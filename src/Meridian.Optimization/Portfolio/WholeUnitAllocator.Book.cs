namespace Meridian.Optimization.Portfolio;

public sealed partial class WholeUnitAllocator
{
    /// <summary>Exact decimal economics of one asset, per quantity increment unless stated.</summary>
    private sealed record Terms(WholeUnitAsset Asset, decimal LotValue, decimal CurrentValue, decimal TargetValue,
        decimal BuyFee, decimal SellFee, decimal BuyOther, decimal SellOther,
        decimal MaxBuyLots, decimal MaxSellLots, decimal? MinNetLots, decimal? MaxNetLots)
    {
        public decimal CurrentShort => Math.Max(0m, -CurrentValue);
        public bool HasOrderSwitch => Asset.MinimumFee > 0m || Asset.FeePerOrder > 0m;

        public static Terms From(WholeUnitAsset asset, WholeUnitAllocationRequest request, decimal portfolioValue)
        {
            var increment = asset.QuantityIncrement;
            var lotValue = increment * UnitValue(asset);
            if (lotValue <= 0m)
                throw new OverflowException("The value of one quantity increment is below decimal precision.");
            var askTrade = increment * (asset.Ask ?? asset.Price) * asset.Multiplier;
            var bidTrade = increment * (asset.Bid ?? asset.Price) * asset.Multiplier;
            var midTrade = increment * asset.Price * asset.Multiplier;
            var gainTax = asset.CostPrice is { } cost ? Math.Max(0m, bidTrade - increment * cost * asset.Multiplier) * asset.GainTaxRate : 0m;

            var current = asset.CurrentQuantity * UnitValue(asset);
            var target = (request.AllowShortPositions ? asset.TargetWeight : Math.Max(0m, asset.TargetWeight)) * portfolioValue;
            decimal? minNet = asset.MinQuantity is { } min ? decimal.Ceiling((min - asset.CurrentQuantity) / increment) : null;

            // Buying past the increment that crosses the target never helps, except to cover a short or reach a minimum.
            var buyLots = new[] { 0m, decimal.Ceiling((target - current) / lotValue), minNet ?? 0m, decimal.Ceiling(-asset.CurrentQuantity / increment) }.Max();
            // A maximum further away than that is not binding; dividing by the increment could then only overflow.
            decimal? maxNet = asset.MaxQuantity is not { } max || max - asset.CurrentQuantity >= buyLots * increment ? null
                : decimal.Floor((max - asset.CurrentQuantity) / increment);
            // Sales may also raise cash, so a long holding can go to zero. Only a short target or a negative maximum goes below it.
            var sellLots = request.AllowSales ? Math.Max(0m, decimal.Floor(asset.CurrentQuantity / increment)) : 0m;
            if (request.AllowShortPositions && asset.GainTaxRate == 0m)
                // Rounded up: the lot that crosses zero can still raise needed cash from an odd-lot holding.
                sellLots = new[] { decimal.Ceiling(Math.Max(0m, asset.CurrentQuantity) / increment), decimal.Ceiling((current - target) / lotValue), -(maxNet ?? 0m) }.Max();
            return new(asset, lotValue, current, target,
                increment * asset.FeePerUnit + askTrade * asset.FeeRate, increment * asset.FeePerUnit + bidTrade * asset.FeeRate,
                askTrade - midTrade + askTrade * asset.PurchaseTaxRate, midTrade - bidTrade + gainTax,
                Math.Max(0m, Math.Min(buyLots, maxNet ?? buyLots)), sellLots, minNet, maxNet);
        }

        /// <summary>Everything one signed trade does to value, cash and cost.</summary>
        public Leg Trade(decimal lots)
        {
            var (count, buying) = (Math.Abs(lots), lots > 0m);
            var fee = count == 0m ? 0m : Math.Max(Asset.MinimumFee, count * (buying ? BuyFee : SellFee)) + Asset.FeePerOrder;
            var spread = count * Asset.QuantityIncrement * Asset.Multiplier
                * (buying ? (Asset.Ask ?? Asset.Price) - Asset.Price : Asset.Price - (Asset.Bid ?? Asset.Price));
            var value = CurrentValue + lots * LotValue;
            return new(lots * LotValue, value, Math.Abs(value - TargetValue), fee, spread, count * (buying ? BuyOther : SellOther) - spread);
        }
    }

    /// <param name="Invested">Signed traded value at the valuation price.</param>
    private readonly record struct Leg(decimal Invested, decimal Value, decimal Deviation, decimal Fee, decimal Spread, decimal Tax)
    {
        public decimal Costs => Fee + Spread + Tax;
        public decimal Paid => Invested > 0m ? Invested + Costs : 0m;
        public decimal Received => Invested < 0m ? -Invested - Costs : 0m;
        public decimal Short => Math.Max(0m, -Value);
    }

    /// <summary>One request with its derived terms: the decimal rules every method is judged by.</summary>
    private sealed record Book(WholeUnitAllocationRequest Request, decimal PortfolioValue, Terms[] Terms)
    {
        public decimal TargetCash { get; } = PortfolioValue - Terms.Sum(static t => t.TargetValue);

        /// <summary>Cash that may be spent without sale proceeds: none, not a negative amount, while the reserve itself is short.</summary>
        public decimal PurchaseBudget { get; } = Math.Max(0m, Request.AvailableCash - Request.MinimumCash);

        public decimal MarginRate => Request.ShortMarginRate ?? 0m;

        /// <summary>Settlement dates, in order. Empty when none were given and everything settles together.</summary>
        public DateOnly[] SettlementDates { get; } = [.. Request.Assets.Where(static a => a.SettlesOn is not null).Select(static a => a.SettlesOn!.Value).Distinct().Order()];

        /// <summary>
        /// Cash above the reserve and the margin on today's shorts: what trades settled so far may use, net of margin they release. Zero when
        /// the account starts below that level, so that no settlement date leaves it further below.
        /// </summary>
        public decimal SettlementBudget { get; } = Math.Max(0m, Request.AvailableCash - Request.MinimumCash
            - (Request.ShortMarginRate ?? 0m) * Terms.Sum(static t => t.CurrentShort));

        private decimal Score(decimal invested, decimal deviation, decimal costs)
            => deviation + Math.Abs(Request.AvailableCash - invested - TargetCash) + costs;

        private decimal EndingCash(Leg[] legs) => Request.AvailableCash - legs.Sum(static l => l.Paid) + legs.Sum(static l => l.Received);

        /// <summary>How far whole quantities miss the cash and exposure limits, in currency.</summary>
        public decimal Excess(decimal[] lots)
        {
            CashBreaches([.. lots.Select((count, i) => Terms[i].Trade(count))], out var excess);
            return excess;
        }

        public WholeUnitPlan Evaluate(string method, decimal[] lots)
        {
            var legs = lots.Select((count, i) => Terms[i].Trade(count)).ToArray();
            var breaches = CashBreaches(legs);
            var lines = new WholeUnitLine[legs.Length];
            for (var i = 0; i < legs.Length; i++)
            {
                var (asset, leg) = (Terms[i].Asset, legs[i]);
                var trade = lots[i] * asset.QuantityIncrement;
                var final = asset.CurrentQuantity + trade;
                lines[i] = new(asset.AssetId, asset.CurrentQuantity, trade, final, Terms[i].TargetValue, leg.Value,
                    asset.TargetWeight, leg.Value / PortfolioValue, leg.Fee, leg.Spread, leg.Tax);
                if (final < 0m && !Request.AllowShortPositions)
                    breaches.Add($"'{asset.AssetId}' would be sold short.");
                if (trade < 0m && !Request.AllowSales)
                    breaches.Add($"'{asset.AssetId}' would be sold, but sales are not allowed.");
                if (final < asset.MinQuantity)
                    breaches.Add($"'{asset.AssetId}' holds {final}, below its minimum {asset.MinQuantity}.");
                if (final > asset.MaxQuantity)
                    breaches.Add($"'{asset.AssetId}' holds {final}, above its maximum {asset.MaxQuantity}.");
            }
            return new(method, lines, legs.Sum(static l => l.Paid), legs.Sum(static l => l.Received), legs.Sum(static l => l.Fee),
                legs.Sum(static l => l.Spread), legs.Sum(static l => l.Tax), EndingCash(legs), TargetCash,
                MarginRate * legs.Sum(static l => l.Short), legs.Sum(static l => Math.Abs(l.Value)) / PortfolioValue,
                Score(legs.Sum(static l => l.Invested), legs.Sum(static l => l.Deviation), legs.Sum(static l => l.Costs)), breaches);
        }

        private List<string> CashBreaches(Leg[] legs) => CashBreaches(legs, out _);

        /// <param name="excess">The largest amount any cash or exposure limit is missed by.</param>
        private List<string> CashBreaches(Leg[] legs, out decimal excess)
        {
            var breaches = new List<string>();
            var worst = 0m;
            void Require(bool holds, decimal by, string breach)
            {
                if (holds)
                    return;
                breaches.Add(breach);
                worst = Math.Max(worst, by);
            }

            var ending = EndingCash(legs);
            var margin = MarginRate * legs.Sum(static l => l.Short);
            Require(ending >= Request.MinimumCash + margin, Request.MinimumCash + margin - ending,
                $"Ending cash {ending} is below the required {Request.MinimumCash}{(margin > 0m ? $" plus {margin} short margin" : string.Empty)}.");
            var paid = legs.Sum(static l => l.Paid);
            Require(Request.SaleProceedsFundPurchases || paid <= PurchaseBudget, paid - PurchaseBudget, $"Purchases cost {paid}, more than the {PurchaseBudget} available without sale proceeds.");
            var settled = new decimal[SettlementDates.Length];
            for (var i = 0; i < legs.Length && settled.Length > 0; i++)
                settled[Array.BinarySearch(SettlementDates, Terms[i].Asset.SettlesOn!.Value)] +=
                    legs[i].Paid - legs[i].Received + MarginRate * (legs[i].Short - Terms[i].CurrentShort);
            var used = 0m;
            for (var d = 0; d < settled.Length; d++)
            {
                used += settled[d];
                Require(used <= SettlementBudget, used - SettlementBudget,
                    $"Trades settling by {SettlementDates[d]:yyyy-MM-dd} use {used} after margin, more than the {SettlementBudget} available by then.");
            }
            var gross = legs.Sum(static l => Math.Abs(l.Value));
            if (Request.MaximumGrossExposure is { } limit)
                Require(gross <= limit * PortfolioValue, gross - limit * PortfolioValue, $"Gross exposure {gross} is above {limit} of portfolio value.");
            excess = worst;
            return breaches;
        }

        /// <summary>
        /// Conventional rounding: move each asset toward its target in whole increments without passing it, sales first and then the
        /// largest gap, as far as cash allows. Greedy then keeps buying the one affordable increment that most reduces tracking cost.
        /// </summary>
        public decimal[] Round(bool greedy, CancellationToken ct)
        {
            var n = Terms.Length;
            var lots = new decimal[n];
            var legs = new Leg[n];
            decimal Wanted(int i) => decimal.Truncate((Terms[i].TargetValue - Terms[i].CurrentValue) / Terms[i].LotValue);
            for (var i = 0; i < n; i++)
            {
                lots[i] = -Math.Min(Terms[i].MaxSellLots, Math.Max(0m, -Wanted(i)));
                legs[i] = Terms[i].Trade(lots[i]);
            }

            bool Affordable(int i, decimal count)
            {
                var kept = legs[i];
                legs[i] = Terms[i].Trade(count);
                var fits = CashBreaches(legs).Count == 0;
                legs[i] = kept;
                return fits;
            }

            foreach (var i in Enumerable.Range(0, n).OrderByDescending(i => Terms[i].TargetValue - Terms[i].CurrentValue).ThenBy(static i => i))
            {
                if (ct.IsCancellationRequested)
                    return lots;
                decimal low = 0m, high = Math.Min(Terms[i].MaxBuyLots, Math.Max(0m, Wanted(i)));
                if (high == 0m)
                    continue;
                if (Affordable(i, high))
                    low = high;
                while (high - low > 1m)
                {
                    var middle = decimal.Floor((low + high) / 2m);
                    if (Affordable(i, middle))
                        low = middle;
                    else
                        high = middle;
                }
                lots[i] = low;
                legs[i] = Terms[i].Trade(low);
            }

            // Every pass strictly improves and an asset gains at most one increment past its target, so 2n passes are ample.
            for (var pass = 0; greedy && pass < 2 * n && !ct.IsCancellationRequested; pass++)
            {
                var (invested, deviation, costs) = (legs.Sum(static l => l.Invested), legs.Sum(static l => l.Deviation), legs.Sum(static l => l.Costs));
                var (best, score) = (-1, Score(invested, deviation, costs));
                for (var i = 0; i < n; i++)
                {
                    if (lots[i] < 0m || lots[i] + 1m > Terms[i].MaxBuyLots)
                        continue;
                    var next = Terms[i].Trade(lots[i] + 1m);
                    var candidate = Score(invested - legs[i].Invested + next.Invested, deviation - legs[i].Deviation + next.Deviation, costs - legs[i].Costs + next.Costs);
                    if (candidate < score && Affordable(i, lots[i] + 1m))
                        (best, score) = (i, candidate);
                }
                if (best < 0)
                    break;
                lots[best] += 1m;
                legs[best] = Terms[best].Trade(lots[best]);
            }
            return lots;
        }
    }
}
