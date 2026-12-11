namespace Meridian.Backtesting.Sdk.Strategies.PreferredLiquidity;

/// <summary>Price and size arithmetic for the preferred ladder, kept pure for testing.</summary>
public static class LadderPricing
{
    /// <summary>Rounds a buy limit down to the tick grid.</summary>
    public static decimal FloorToTick(decimal price, decimal tick) => Math.Floor(price / tick) * tick;

    /// <summary>Rounds a sell limit up to the tick grid.</summary>
    public static decimal CeilingToTick(decimal price, decimal tick) => Math.Ceiling(price / tick) * tick;

    /// <summary>
    /// Buy limit for a rung: the reference less the rung's offset, spacing and inventory step,
    /// rounded down to the tick.
    /// </summary>
    public static decimal RungLimit(decimal reference, int rungIndex, int heldLots, PreferredLiquidityHarvestingParameters p)
    {
        var offsetBps = p.FirstRungOffsetBps + rungIndex * p.RungSpacingBps + heldLots * p.InventoryStepUpBps;
        return FloorToTick(reference * (1m - offsetBps / 10_000m), p.TickSize);
    }

    /// <summary>Whole shares a rung's notional buys at <paramref name="limit"/> including the buy-side cost.</summary>
    public static long RungQuantity(decimal limit, PreferredLiquidityHarvestingParameters p) =>
        limit <= 0m ? 0L : (long)Math.Floor(p.RungNotional / (limit * (1m + p.CostRate)));

    /// <summary>
    /// Whole shares a rung buys when <paramref name="heldLots"/> trading lots are already held:
    /// the notional shrinks by <see cref="PreferredLiquidityHarvestingParameters.InventorySizeStepDown"/> per lot.
    /// </summary>
    public static long RungQuantity(decimal limit, int heldLots, PreferredLiquidityHarvestingParameters p)
    {
        var scale = Math.Max(0m, 1m - heldLots * p.InventorySizeStepDown);
        return limit <= 0m ? 0L : (long)Math.Floor(p.RungNotional * scale / (limit * (1m + p.CostRate)));
    }

    /// <summary>Cash a buy can consume if it fills completely at its limit, including the cost rate.</summary>
    public static decimal Commitment(long quantity, decimal limit, decimal costRate) =>
        quantity * limit * (1m + costRate);

    /// <summary>
    /// Exit limit that returns <see cref="PreferredLiquidityHarvestingParameters.ExitTargetNetReturn"/>
    /// on the lot's acquisition cost after costs on both sides:
    /// <c>entry × (1 + c) × (1 + target) / (1 − c)</c>, rounded up to the tick.
    /// </summary>
    public static decimal ExitLimit(decimal entryPrice, PreferredLiquidityHarvestingParameters p) =>
        CeilingToTick(entryPrice * (1m + p.CostRate) * (1m + p.ExitTargetNetReturn) / (1m - p.CostRate), p.TickSize);

    /// <summary>
    /// Exit limit for a lot whose actual acquisition cost per share, fees included, is
    /// <paramref name="costPerShare"/>: <c>cost × (1 + target) / (1 − c)</c>, rounded up to the tick.
    /// </summary>
    public static decimal ExitLimitForCost(decimal costPerShare, PreferredLiquidityHarvestingParameters p) =>
        CeilingToTick(costPerShare * (1m + p.ExitTargetNetReturn) / (1m - p.CostRate), p.TickSize);
}
