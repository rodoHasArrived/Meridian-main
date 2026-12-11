namespace Meridian.Backtesting.Interop;

/// <summary>
/// Canonical values of <see cref="EngineAssumptionKeys.StopMarketFillConvention"/> and
/// <see cref="EngineAssumptionKeys.StopLimitFillConvention"/>: when a good-til-cancelled stop
/// triggers against OHLC bars and what it fills at. As with limits, bars do not record the intrabar
/// path, so each convention is an assumption the data cannot settle; runs must name theirs. A stop is
/// evaluated from the bar after submission; a stop already through the market at submission is
/// refused by <see cref="EngineScenario.Validate"/>.
/// </summary>
public static class StopFillConventions
{
    /// <summary>
    /// Stop-market: a buy triggers when the high reaches the stop and fills at the stop, or at the
    /// open when the bar opens at or through it (sells mirror). QuantConnect LEAN
    /// <c>EquityFillModel</c> (ported), Meridian native <c>Conservative</c>, and NautilusTrader 1.231.0
    /// L1 bar execution (observed) all use this rule.
    /// </summary>
    public const string TouchAtStopGapAtOpen = "next-bar-touch-at-stop-gap-at-open";

    /// <summary>
    /// Stop-market, Meridian native <c>Optimistic</c>: triggers on a touch and fills at the trigger
    /// bar's (open + close) / 2, which can be better than the stop.
    /// </summary>
    public const string TouchTriggerBarMidpoint = "next-bar-touch-trigger-bar-open-close-midpoint";

    /// <summary>
    /// Stop-limit, QuantConnect LEAN <c>EquityFillModel</c> (ported): a buy triggers when the high is
    /// strictly above the stop; on the trigger bar it fills only if the close is below the limit, at
    /// min(high, limit); later bars use <see cref="LimitFillConventions.TradeThroughGapAtOpen"/>.
    /// </summary>
    public const string StrictTriggerCloseInsideLimitThenTradeThrough = "strict-trigger-close-inside-limit-then-trade-through-gap-at-open";

    /// <summary>
    /// Stop-limit, Meridian native <c>Conservative</c>: a buy triggers when the high reaches the stop;
    /// on the trigger bar the trigger price is max(stop, open), and if the limit is at or above it the
    /// order fills at min(limit, high), the worst in-range price the limit allows; otherwise it waits.
    /// Later bars use <see cref="LimitFillConventions.OpenAtOrThroughElseTradeThrough"/>.
    /// </summary>
    public const string TouchTriggerWorstInLimitThenOpenOrTradeThrough = "touch-trigger-worst-in-limit-then-open-at-or-through-else-trade-through";

    /// <summary>
    /// Stop-limit, Meridian native <c>Optimistic</c>: triggers on a touch; from the trigger bar on, a
    /// buy fills at the limit as soon as the low reaches it (<see cref="LimitFillConventions.TouchAtLimit"/>).
    /// </summary>
    public const string TouchTriggerThenTouchAtLimit = "touch-trigger-then-touch-at-limit";

    public static IReadOnlyList<string> StopMarket { get; } = [TouchAtStopGapAtOpen, TouchTriggerBarMidpoint];

    public static IReadOnlyList<string> StopLimit { get; } =
        [StrictTriggerCloseInsideLimitThenTradeThrough, TouchTriggerWorstInLimitThenOpenOrTradeThrough, TouchTriggerThenTouchAtLimit];

    public static bool IsKnownStopMarket(string? convention) => convention is not null && StopMarket.Contains(convention, StringComparer.Ordinal);

    public static bool IsKnownStopLimit(string? convention) => convention is not null && StopLimit.Contains(convention, StringComparer.Ordinal);

    /// <summary>Evaluates a working stop-market order against one bar after its submission.</summary>
    public static bool TryFillStopMarket(string convention, ScenarioOrderSide side, decimal stopPrice, ScenarioBar bar, out decimal fillPrice)
    {
        switch (convention)
        {
            case TouchAtStopGapAtOpen:
                return LeanEquityStopFillRule.TryFillStopMarket(side, stopPrice, bar, out fillPrice);
            case TouchTriggerBarMidpoint:
                fillPrice = 0m;
                if (!TouchTriggers(side, stopPrice, bar))
                    return false;
                fillPrice = (bar.Open + bar.Close) / 2m;
                return true;
            default:
                throw new ArgumentOutOfRangeException(nameof(convention), convention, "Unknown stop-market fill convention.");
        }
    }

    /// <summary>
    /// Evaluates a working stop-limit order against one bar after its submission.
    /// <paramref name="triggered"/> carries the order's trigger state from bar to bar.
    /// </summary>
    public static bool TryFillStopLimit(string convention, ScenarioOrderSide side, decimal stopPrice, decimal limitPrice,
        ScenarioBar bar, ref bool triggered, out decimal fillPrice)
    {
        fillPrice = 0m;
        var isBuy = side == ScenarioOrderSide.Buy;
        switch (convention)
        {
            case StrictTriggerCloseInsideLimitThenTradeThrough:
                if (triggered)
                    return LimitFillConventions.TryFillWorkingOrder(LimitFillConventions.TradeThroughGapAtOpen, side, limitPrice, bar, out fillPrice);
                triggered = LeanEquityStopFillRule.TriggerStopLimit(side, stopPrice, limitPrice, bar, out var filled, out fillPrice);
                return filled;

            case TouchTriggerWorstInLimitThenOpenOrTradeThrough:
                if (triggered)
                    return LimitFillConventions.TryFillWorkingOrder(LimitFillConventions.OpenAtOrThroughElseTradeThrough, side, limitPrice, bar, out fillPrice);
                if (!TouchTriggers(side, stopPrice, bar))
                    return false;
                triggered = true;
                var triggerPrice = isBuy ? Math.Max(stopPrice, bar.Open) : Math.Min(stopPrice, bar.Open);
                if (isBuy ? limitPrice < triggerPrice : limitPrice > triggerPrice)
                    return false;
                fillPrice = isBuy ? Math.Min(limitPrice, bar.High) : Math.Max(limitPrice, bar.Low);
                return true;

            case TouchTriggerThenTouchAtLimit:
                if (!triggered && !TouchTriggers(side, stopPrice, bar))
                    return false;
                triggered = true;
                return LimitFillConventions.TryFillWorkingOrder(LimitFillConventions.TouchAtLimit, side, limitPrice, bar, out fillPrice);

            default:
                throw new ArgumentOutOfRangeException(nameof(convention), convention, "Unknown stop-limit fill convention.");
        }
    }

    private static bool TouchTriggers(ScenarioOrderSide side, decimal stopPrice, ScenarioBar bar)
        => side == ScenarioOrderSide.Buy ? bar.High >= stopPrice : bar.Low <= stopPrice;
}
