namespace Meridian.Backtesting.Interop;

/// <summary>What kind of difference two engine runs show.</summary>
public enum EngineDiscrepancyCategory
{
    /// <summary>The runs declared different effective assumptions.</summary>
    AssumptionMismatch,

    /// <summary>The left run has a fill the right run lacks.</summary>
    MissingFill,

    /// <summary>The right run has a fill the left run lacks.</summary>
    ExtraFill,
    FillQuantity,
    FillPrice,
    FillTime,
    Fee,
    FeeCurrency,
    EndingCash,
    Position
}

/// <summary>
/// One difference between two runs. <paramref name="AttributedTo"/> names the declared assumption
/// that explains it, or is null when no declared difference does: an unattributed discrepancy is
/// a genuine disagreement to investigate.
/// </summary>
public sealed record EngineDiscrepancy(
    EngineDiscrepancyCategory Category,
    string Subject,
    string? Left,
    string? Right,
    decimal? Difference,
    string? AttributedTo);

/// <summary>Outcome of comparing two engine runs of the same scenario.</summary>
public sealed record CrossEngineReconciliation(
    EngineIdentity Left,
    EngineIdentity Right,
    bool BothCompleted,
    bool AssumptionsComparable,
    IReadOnlyList<EngineDiscrepancy> Discrepancies)
{
    /// <summary>Largest per-unit price difference the comparison treated as equal; 0 is an exact match.</summary>
    public decimal PriceTolerance { get; init; }

    /// <summary>Largest fee or cash difference the comparison treated as equal; 0 is an exact match.</summary>
    public decimal CashTolerance { get; init; }

    /// <summary>Discrepancies no declared assumption difference explains.</summary>
    public IReadOnlyList<EngineDiscrepancy> Unexplained
        => Discrepancies.Where(d => d.Category != EngineDiscrepancyCategory.AssumptionMismatch && d.AttributedTo is null).ToList();

    /// <summary>
    /// True only when both runs completed under the same declared assumptions and produced the same
    /// numbers within tolerance. Agreement is consistency, not proof of correctness: check each run
    /// against <see cref="ReferenceScenarioCalculator"/> as well.
    /// </summary>
    public bool Agrees => BothCompleted && AssumptionsComparable && Discrepancies.Count == 0;
}

/// <summary>
/// Compares two engines' runs of one scenario fill by fill, then cash and positions, and attributes
/// each difference to a declared assumption difference when one explains it.
/// </summary>
public static class CrossEngineReconciler
{
    /// <summary>
    /// A bar's liquidity decides how much of a market order fills, where its remainder fills, and so
    /// the order's fee total and average price. Listed after the timing and price keys, so a
    /// difference both explain is attributed to timing first.
    /// </summary>
    private static readonly string[] Liquidity = [EngineAssumptionKeys.BarLiquidityConvention, EngineAssumptionKeys.ParticipationRate];

    /// <summary>Time-in-force conventions decide whether a day or immediate order is still working when its price is reached.</summary>
    private static readonly string[] TimeInForce = [EngineAssumptionKeys.DayTimeInForceConvention, EngineAssumptionKeys.ImmediateOrCancelConvention];

    private static readonly IReadOnlyDictionary<EngineDiscrepancyCategory, string[]> ExplainedBy =
        new Dictionary<EngineDiscrepancyCategory, string[]>
        {
            [EngineDiscrepancyCategory.FillPrice] = [EngineAssumptionKeys.FillConvention, EngineAssumptionKeys.SlippageBps, .. Liquidity],
            [EngineDiscrepancyCategory.FillTime] = [EngineAssumptionKeys.FillConvention],
            [EngineDiscrepancyCategory.MissingFill] = [EngineAssumptionKeys.FillConvention, .. Liquidity],
            [EngineDiscrepancyCategory.ExtraFill] = [EngineAssumptionKeys.FillConvention, .. Liquidity],
            [EngineDiscrepancyCategory.Fee] = [EngineAssumptionKeys.FeePerUnit, .. Liquidity],
            [EngineDiscrepancyCategory.FeeCurrency] = [EngineAssumptionKeys.Currency],
            [EngineDiscrepancyCategory.Position] =
            [
                EngineAssumptionKeys.FillConvention, EngineAssumptionKeys.LimitFillConvention,
                EngineAssumptionKeys.StopMarketFillConvention, EngineAssumptionKeys.StopLimitFillConvention, .. TimeInForce, .. Liquidity
            ],
            [EngineDiscrepancyCategory.EndingCash] =
            [
                EngineAssumptionKeys.FillConvention, EngineAssumptionKeys.LimitFillConvention,
                EngineAssumptionKeys.StopMarketFillConvention, EngineAssumptionKeys.StopLimitFillConvention, .. TimeInForce,
                EngineAssumptionKeys.FeePerUnit, EngineAssumptionKeys.SlippageBps, EngineAssumptionKeys.Currency, .. Liquidity
            ],
            // Only a participation cap changes how much of a market order fills; the last-print rule
            // moves the remainder's price, never the quantity, so it explains no shortfall.
            [EngineDiscrepancyCategory.FillQuantity] = [EngineAssumptionKeys.ParticipationRate]
        };

    /// <summary>
    /// For a limit order's fills, timing and price follow the limit convention instead of the
    /// market-order convention; a limit price takes no slippage.
    /// </summary>
    private static readonly IReadOnlyDictionary<EngineDiscrepancyCategory, string[]> LimitOrderExplainedBy = OrderLevel(EngineAssumptionKeys.LimitFillConvention);

    /// <summary>A stop order's timing and price follow its own stop convention (stop-market slippage is zero in scenarios).</summary>
    private static readonly IReadOnlyDictionary<EngineDiscrepancyCategory, string[]> StopMarketOrderExplainedBy = OrderLevel(EngineAssumptionKeys.StopMarketFillConvention);

    private static readonly IReadOnlyDictionary<EngineDiscrepancyCategory, string[]> StopLimitOrderExplainedBy = OrderLevel(EngineAssumptionKeys.StopLimitFillConvention);

    /// <summary>
    /// For a day or immediate-or-cancel order, whether and when it fills follows its time-in-force
    /// convention first (it decides which bars the order works on) and the price rule second; the
    /// price on a bar both runs filled on follows the price rule first.
    /// </summary>
    private static Dictionary<EngineDiscrepancyCategory, string[]> WithTimeInForce(IReadOnlyDictionary<EngineDiscrepancyCategory, string[]> priceRule,
        string timeInForceKey) => new()
        {
            [EngineDiscrepancyCategory.FillPrice] = [.. priceRule[EngineDiscrepancyCategory.FillPrice], timeInForceKey],
            [EngineDiscrepancyCategory.FillTime] = [timeInForceKey, .. priceRule[EngineDiscrepancyCategory.FillTime]],
            [EngineDiscrepancyCategory.MissingFill] = [timeInForceKey, .. priceRule[EngineDiscrepancyCategory.MissingFill]],
            [EngineDiscrepancyCategory.ExtraFill] = [timeInForceKey, .. priceRule[EngineDiscrepancyCategory.ExtraFill]]
        };

    private static Dictionary<EngineDiscrepancyCategory, string[]> OrderLevel(string key) => new()
    {
        [EngineDiscrepancyCategory.FillPrice] = [key],
        [EngineDiscrepancyCategory.FillTime] = [key],
        [EngineDiscrepancyCategory.MissingFill] = [key],
        [EngineDiscrepancyCategory.ExtraFill] = [key]
    };

    /// <param name="left">Run treated as the baseline.</param>
    /// <param name="right">Run compared against it.</param>
    /// <param name="priceTolerance">Largest per-unit price difference treated as equal.</param>
    /// <param name="cashTolerance">Largest fee or cash difference treated as equal.</param>
    public static CrossEngineReconciliation Reconcile(
        EngineRunResult left,
        EngineRunResult right,
        decimal priceTolerance = 0m,
        decimal cashTolerance = 0m)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        if (priceTolerance < 0 || cashTolerance < 0)
            throw new ArgumentOutOfRangeException(nameof(priceTolerance), "Tolerances cannot be negative.");

        var bothCompleted = left.Status == EngineRunStatus.Completed && right.Status == EngineRunStatus.Completed;
        var discrepancies = new List<EngineDiscrepancy>();

        var differingAssumptions = new HashSet<string>(StringComparer.Ordinal);
        var compared = EngineAssumptionKeys.Comparable.Concat(EngineAssumptionKeys.ComparableWhenDeclared.Where(key =>
            left.EffectiveAssumptions.ContainsKey(key) || right.EffectiveAssumptions.ContainsKey(key)));
        foreach (var key in compared)
        {
            left.EffectiveAssumptions.TryGetValue(key, out var leftValue);
            right.EffectiveAssumptions.TryGetValue(key, out var rightValue);
            if (leftValue is null || rightValue is null || !string.Equals(leftValue, rightValue, StringComparison.Ordinal))
            {
                // An undeclared assumption is never presumed equal to a declared one.
                differingAssumptions.Add(key);
                discrepancies.Add(new EngineDiscrepancy(EngineDiscrepancyCategory.AssumptionMismatch, key,
                    leftValue ?? "(not declared)", rightValue ?? "(not declared)", null, key));
            }
        }

        if (!bothCompleted)
        {
            return new CrossEngineReconciliation(left.Engine, right.Engine, false, differingAssumptions.Count == 0, discrepancies)
            {
                PriceTolerance = priceTolerance,
                CashTolerance = cashTolerance
            };
        }

        var orderType = ScenarioOrderType.Market;
        var timeInForce = ScenarioTimeInForce.GoodTilCancelled;

        string? Attribute(EngineDiscrepancyCategory category)
        {
            var specific = orderType switch
            {
                ScenarioOrderType.Limit => LimitOrderExplainedBy,
                ScenarioOrderType.StopMarket => StopMarketOrderExplainedBy,
                ScenarioOrderType.StopLimit => StopLimitOrderExplainedBy,
                _ => null
            };
            if (specific is not null && timeInForce != ScenarioTimeInForce.GoodTilCancelled && specific.ContainsKey(category))
            {
                specific = WithTimeInForce(specific, timeInForce == ScenarioTimeInForce.Day
                    ? EngineAssumptionKeys.DayTimeInForceConvention
                    : EngineAssumptionKeys.ImmediateOrCancelConvention);
            }

            if (specific is not null && specific.TryGetValue(category, out var keys))
                return keys.FirstOrDefault(differingAssumptions.Contains);
            // Liquidity conventions are characterised for market orders only; they never explain a
            // limit or stop order's difference.
            return ExplainedBy[category]
                .Where(key => orderType == ScenarioOrderType.Market || !Liquidity.Contains(key))
                .FirstOrDefault(differingAssumptions.Contains);
        }

        void Add(EngineDiscrepancyCategory category, string subject, string? l, string? r, decimal? difference)
            => discrepancies.Add(new EngineDiscrepancy(category, subject, l, r, difference, Attribute(category)));

        var leftFills = Group(left.Fills);
        var rightFills = Group(right.Fills);
        foreach (var key in leftFills.Keys.Union(rightFills.Keys).OrderBy(k => k.BarIndex).ThenBy(k => k.Side).ThenBy(k => k.Type).ThenBy(k => k.LimitPrice).ThenBy(k => k.StopPrice).ThenBy(k => k.TimeInForce))
        {
            orderType = key.Type;
            timeInForce = key.TimeInForce;
            var subject = key.Type == ScenarioOrderType.Market
                ? $"order at bar {key.BarIndex} ({key.Side.ToString().ToLowerInvariant()})"
                : $"{TifLabel(key.TimeInForce)}{TypeLabel(key.Type)} {key.Side.ToString().ToLowerInvariant()}"
                  + (key.StopPrice is { } stop ? $" stop {Format(stop)}" : string.Empty)
                  + (key.LimitPrice is { } limit ? $" @ {Format(limit)}" : string.Empty)
                  + $" submitted at bar {key.BarIndex}";
            var hasLeft = leftFills.TryGetValue(key, out var l);
            var hasRight = rightFills.TryGetValue(key, out var r);
            if (!hasRight)
            {
                Add(EngineDiscrepancyCategory.MissingFill, subject, Describe(l!), null, null);
                continue;
            }

            if (!hasLeft)
            {
                Add(EngineDiscrepancyCategory.ExtraFill, subject, null, Describe(r!), null);
                continue;
            }

            if (l!.Quantity != r!.Quantity)
                Add(EngineDiscrepancyCategory.FillQuantity, subject, Format(l.Quantity), Format(r.Quantity), r.Quantity - l.Quantity);
            if (Math.Abs(l.AveragePrice - r.AveragePrice) > priceTolerance)
                Add(EngineDiscrepancyCategory.FillPrice, subject, Format(l.AveragePrice), Format(r.AveragePrice), r.AveragePrice - l.AveragePrice);
            if (l.LastEventTimeUtc is { } lt && r.LastEventTimeUtc is { } rt && lt != rt)
                Add(EngineDiscrepancyCategory.FillTime, subject, lt.ToString("O"), rt.ToString("O"), null);
            if (!string.Equals(l.FeeCurrency, r.FeeCurrency, StringComparison.OrdinalIgnoreCase))
                Add(EngineDiscrepancyCategory.FeeCurrency, subject, l.FeeCurrency, r.FeeCurrency, null);
            else if (Math.Abs(l.Fee - r.Fee) > cashTolerance)
                Add(EngineDiscrepancyCategory.Fee, subject, Format(l.Fee), Format(r.Fee), r.Fee - l.Fee);
        }

        orderType = ScenarioOrderType.Market;
        timeInForce = ScenarioTimeInForce.GoodTilCancelled;
        foreach (var currency in left.EndingCash.Keys.Union(right.EndingCash.Keys, StringComparer.OrdinalIgnoreCase)
                     .Select(c => c.ToUpperInvariant()).Distinct().Order(StringComparer.Ordinal))
        {
            // Each currency is compared only with itself; balances are never converted or summed across currencies.
            var hasLeft = TryGet(left.EndingCash, currency, out var lc);
            var hasRight = TryGet(right.EndingCash, currency, out var rc);
            if (!hasLeft || !hasRight || Math.Abs(lc - rc) > cashTolerance)
            {
                Add(EngineDiscrepancyCategory.EndingCash, $"cash {currency}",
                    hasLeft ? Format(lc) : "(missing)", hasRight ? Format(rc) : "(missing)",
                    hasLeft && hasRight ? rc - lc : null);
            }
        }

        foreach (var symbol in left.Positions.Keys.Union(right.Positions.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            left.Positions.TryGetValue(symbol, out var lp);
            right.Positions.TryGetValue(symbol, out var rp);
            if (lp != rp)
                Add(EngineDiscrepancyCategory.Position, $"position {symbol}", Format(lp), Format(rp), rp - lp);
        }

        return new CrossEngineReconciliation(left.Engine, right.Engine, true, differingAssumptions.Count == 0, discrepancies)
        {
            PriceTolerance = priceTolerance,
            CashTolerance = cashTolerance
        };
    }

    private sealed record FillGroup(decimal Quantity, decimal AveragePrice, decimal Fee, string FeeCurrency, DateTimeOffset? LastEventTimeUtc);

    private static string TypeLabel(ScenarioOrderType type) => type switch
    {
        ScenarioOrderType.StopMarket => "stop-market",
        ScenarioOrderType.StopLimit => "stop-limit",
        _ => type.ToString().ToLowerInvariant()
    };

    private static string TifLabel(ScenarioTimeInForce timeInForce) => timeInForce switch
    {
        ScenarioTimeInForce.Day => "day ",
        ScenarioTimeInForce.ImmediateOrCancel => "immediate-or-cancel ",
        _ => string.Empty
    };

    private static Dictionary<(int BarIndex, ScenarioOrderSide Side, ScenarioOrderType Type, decimal? LimitPrice, decimal? StopPrice, ScenarioTimeInForce TimeInForce), FillGroup> Group(
        IReadOnlyList<NormalizedFill> fills)
        => fills
            .GroupBy(f => (f.SubmittedBarIndex, f.Side, f.OrderType, f.LimitPrice, f.StopPrice, f.TimeInForce))
            .ToDictionary(
                g => g.Key,
                g =>
                {
                    var quantity = g.Sum(f => f.Quantity);
                    var average = quantity == 0 ? 0m : g.Sum(f => f.Quantity * f.Price) / quantity;
                    var currencies = g.Select(f => f.FeeCurrency.ToUpperInvariant()).Distinct().ToList();
                    return new FillGroup(quantity, average, g.Sum(f => f.Fee),
                        currencies.Count == 1 ? currencies[0] : string.Join("+", currencies),
                        g.Max(f => f.EventTimeUtc));
                });

    private static bool TryGet(IReadOnlyDictionary<string, decimal> cash, string currency, out decimal amount)
    {
        foreach (var (key, value) in cash)
        {
            if (string.Equals(key, currency, StringComparison.OrdinalIgnoreCase))
            {
                amount = value;
                return true;
            }
        }

        amount = 0m;
        return false;
    }

    private static string Describe(FillGroup group) => $"{Format(group.Quantity)} @ {Format(group.AveragePrice)}";

    private static string Format(decimal value) => CanonicalDecimal.Format(value);
}
