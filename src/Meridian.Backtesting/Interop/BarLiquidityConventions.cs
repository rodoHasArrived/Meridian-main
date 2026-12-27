namespace Meridian.Backtesting.Interop;

/// <summary>
/// Canonical values of <see cref="EngineAssumptionKeys.BarLiquidityConvention"/>: how much of an
/// order a bar can absorb at the price the fill rule picks, and what happens to the rest. OHLCV bars
/// carry only a total volume, so every convention is an assumption about liquidity the data does not
/// show. Naming them keeps a liquidity effect from being mistaken for a timing or price rule.
/// </summary>
/// <remarks>
/// Runs declare a liquidity convention only when it can change the outcome: when Meridian's native
/// engine caps participation, or when <see cref="EngineScenario.HasOrdersAboveQuarterBarVolume"/>
/// holds (a market order larger than its submission bar's last print, or a limit or stop order larger
/// than a quarter of a bar it could fill on). Otherwise all three conventions fill each order in full
/// at the rule's price, so declaring one would change no number and would alter earlier evidence hashes.
/// </remarks>
public static class BarLiquidityConventions
{
    /// <summary>
    /// The whole order fills at the price its fill rule picks, whatever the bar's volume, provided
    /// the bar traded at all. Meridian native with <c>MaxParticipationRate = 0</c> (set explicitly
    /// since the request default became 0.10) and the reference calculation's default.
    /// </summary>
    public const string Unlimited = "full-quantity-at-rule-price";

    /// <summary>
    /// Meridian native with <c>MaxParticipationRate &gt; 0</c>, market orders on daily bars: the bar
    /// after submission offers <c>floor(volume × rate)</c> shares in total, one budget per bar and
    /// symbol shared by every order filling on it (buys before sells, then in placement order), at
    /// that bar's open/close midpoint. The unfilled remainder of each market (day) order expires at
    /// that session's end. Declared with <see cref="EngineAssumptionKeys.ParticipationRate"/>.
    /// </summary>
    public const string NextBarParticipationCapRemainderExpires = "next-bar-participation-cap-remainder-expires";

    /// <summary>
    /// NautilusTrader 1.231.0 L1 bar execution with <c>liquidity_consumption=False</c>, market orders:
    /// the order fills at the submission bar's close for at most the size of the last trade print the
    /// bar produced, and the remainder fills one price increment worse (a buy higher, a sell lower).
    /// The engine replays a bar as open, high, low and close prints; open, high and low each carry
    /// <c>floor(volume / 4)</c> (at least one unit) and the close carries the rest. A print that does
    /// not move the price is skipped, so when the close equals the price before it the last print is a
    /// quarter print, and a flat bar at the previous price emits nothing and keeps the previous bar's
    /// size. Each order sees the full size; orders on one bar do not deplete each other. Source:
    /// <c>compute_bar_quarter_sizes</c> (<c>nautilus_trader/model/data.pxd</c>),
    /// <c>_process_trade_ticks_from_bar</c> and the "exhausted book volume" branch of
    /// <c>OrderMatchingEngine</c> (<c>nautilus_trader/backtest/engine.pyx</c>), confirmed by running the
    /// released wheel.
    /// </summary>
    public const string LastPrintSizeThenOneTickThrough = "last-print-size-at-close-remainder-one-tick-through";

    /// <summary>Every convention the reference calculation can evaluate.</summary>
    public static IReadOnlyList<string> All { get; } =
        [Unlimited, NextBarParticipationCapRemainderExpires, LastPrintSizeThenOneTickThrough];

    public static bool IsKnown(string? convention) => convention is not null && All.Contains(convention, StringComparer.Ordinal);

    /// <summary>
    /// NautilusTrader's per-print sizes for a bar volume, in whole units (size increment 1):
    /// <c>(quarter, close)</c>, as <c>compute_bar_quarter_sizes</c> computes them.
    /// </summary>
    public static (long Quarter, long Close) QuarterPrintSizes(long volume)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(volume);
        var quarter = Math.Max(volume / 4, 1);
        var close = quarter * 3 >= volume ? 1 : Math.Max(volume - quarter * 3, 1);
        return (quarter, close);
    }

    /// <summary>
    /// The size of the last trade print NautilusTrader's L1 bar execution leaves at the top of the
    /// book after each bar, replaying the bars in order exactly as the engine does with
    /// <c>bar_adaptive_high_low_ordering=False</c> (open, high, low, close; a print is skipped when it
    /// would not move the price).
    /// </summary>
    public static IReadOnlyList<long> LastPrintSizes(IReadOnlyList<ScenarioBar> bars)
    {
        ArgumentNullException.ThrowIfNull(bars);
        var sizes = new long[bars.Count];
        decimal? last = null;
        var lastSize = 0L;
        for (var i = 0; i < bars.Count; i++)
        {
            var bar = bars[i];
            var (quarter, close) = QuarterPrintSizes(bar.Volume);
            if (last is null || bar.Open != last)
            {
                last = bar.Open;
                lastSize = quarter;
            }

            if (bar.High > last)
            {
                last = bar.High;
                lastSize = quarter;
            }

            if (bar.Low < last)
            {
                last = bar.Low;
                lastSize = quarter;
            }

            if (bar.Close != last)
            {
                last = bar.Close;
                lastSize = close;
            }

            sizes[i] = lastSize;
        }

        return sizes;
    }

    /// <summary>
    /// Shares the native participation cap lets one order fill on a bar: <c>floor(volume × rate)</c>,
    /// matching <c>BarMidpointFillModel</c>'s truncation.
    /// </summary>
    public static long ParticipationCap(long volume, decimal participationRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(volume);
        if (participationRate is <= 0m or > 1m)
            throw new ArgumentOutOfRangeException(nameof(participationRate), participationRate, "A participation cap must be in (0, 1].");
        return (long)(volume * participationRate);
    }
}
