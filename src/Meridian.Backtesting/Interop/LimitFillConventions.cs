namespace Meridian.Backtesting.Interop;

/// <summary>
/// Canonical values of <see cref="EngineAssumptionKeys.LimitFillConvention"/>: when and at what
/// price a good-til-cancelled limit order fills against OHLC bars. Bars carry no queue position or
/// intrabar path, so every convention is an assumption about information the data does not hold;
/// naming them lets runs under different assumptions be told apart instead of silently compared.
/// </summary>
public static class LimitFillConventions
{
    /// <summary>
    /// QuantConnect LEAN <c>EquityFillModel</c>: works from the bar after submission; a buy fills
    /// only when the low is strictly below the limit, at the open if the bar opened below the limit,
    /// otherwise at the limit (sells symmetric). A touch does not fill.
    /// </summary>
    public const string TradeThroughGapAtOpen = "next-bar-trade-through-gap-at-open";

    /// <summary>
    /// Meridian native, <c>FillConservatism.Conservative</c> (the default): works from the bar after
    /// submission; a buy fills at the open when the bar opens at or below the limit, otherwise when
    /// the low is strictly below the limit, at the limit (sells symmetric).
    /// </summary>
    public const string OpenAtOrThroughElseTradeThrough = "next-bar-open-at-or-through-else-trade-through";

    /// <summary>
    /// Meridian native, <c>FillConservatism.Optimistic</c>: works from the bar after submission; a
    /// buy fills at the limit as soon as the low reaches it, gaps included (sells symmetric).
    /// </summary>
    public const string TouchAtLimit = "next-bar-touch-at-limit";

    /// <summary>
    /// NautilusTrader 1.231.0 L1 bar execution with <c>prob_fill_on_limit=1</c>: a limit that is
    /// marketable at the submission bar's close fills there at the close (taker); otherwise it rests
    /// and fills at the limit as soon as the bar's price path reaches it, gaps included (maker).
    /// Observed against the released wheel; see the interop assessment.
    /// </summary>
    public const string MarketableAtSubmissionElseTouchAtLimit = "submission-close-if-marketable-else-touch-at-limit";

    /// <summary>Every convention the reference calculation can evaluate.</summary>
    public static IReadOnlyList<string> All { get; } =
        [TradeThroughGapAtOpen, OpenAtOrThroughElseTradeThrough, TouchAtLimit, MarketableAtSubmissionElseTouchAtLimit];

    public static bool IsKnown(string? convention) => convention is not null && All.Contains(convention, StringComparer.Ordinal);

    /// <summary>
    /// Whether the convention lets a limit that is marketable at the submission bar's close fill on
    /// that bar, at the close.
    /// </summary>
    public static bool FillsMarketableAtSubmission(string convention)
        => convention == MarketableAtSubmissionElseTouchAtLimit;

    /// <summary>
    /// Whether a limit order is marketable at a price: a buy at or above it, a sell at or below it.
    /// </summary>
    public static bool IsMarketable(ScenarioOrderSide side, decimal limitPrice, decimal price)
        => side == ScenarioOrderSide.Buy ? price <= limitPrice : price >= limitPrice;

    /// <summary>
    /// Evaluates a working limit order against one bar that closes after its submission. Returns
    /// true and the fill price when the convention fills it on this bar. A fill is never at a price
    /// worse than the limit.
    /// </summary>
    public static bool TryFillWorkingOrder(string convention, ScenarioOrderSide side, decimal limitPrice, ScenarioBar bar, out decimal fillPrice)
    {
        fillPrice = 0m;
        var isBuy = side == ScenarioOrderSide.Buy;
        switch (convention)
        {
            case TradeThroughGapAtOpen:
                return LeanEquityLimitFillRule.TryFill(side, limitPrice, bar, out fillPrice);

            case OpenAtOrThroughElseTradeThrough:
                if (isBuy ? bar.Open <= limitPrice : bar.Open >= limitPrice)
                {
                    fillPrice = bar.Open;
                    return true;
                }

                if (isBuy ? bar.Low < limitPrice : bar.High > limitPrice)
                {
                    fillPrice = limitPrice;
                    return true;
                }

                return false;

            case TouchAtLimit:
            case MarketableAtSubmissionElseTouchAtLimit:
                if (isBuy ? bar.Low <= limitPrice : bar.High >= limitPrice)
                {
                    fillPrice = limitPrice;
                    return true;
                }

                return false;

            default:
                throw new ArgumentOutOfRangeException(nameof(convention), convention, "Unknown limit fill convention.");
        }
    }
}
