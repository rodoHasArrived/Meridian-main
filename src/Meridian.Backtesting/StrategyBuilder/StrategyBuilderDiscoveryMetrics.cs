using Meridian.Contracts.Domain.Models;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>One stored daily bar as a screen reads it.</summary>
/// <param name="Date">Session date.</param>
/// <param name="Close">Close.</param>
/// <param name="Volume">The whole-share field retained for existing callers.</param>
public readonly record struct StrategyBuilderDiscoveryBar(DateOnly Date, double Close, long Volume)
{
    public VolumeAvailability VolumeStatus { get; init; }

    /// <summary>Volume reported with finer precision, when available.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? ExactVolume { get; init; }

    internal decimal Quantity => ExactVolume ?? Volume;
}

/// <summary>
/// The screening calculations, over bars that end on or before the screen date. Each needs a
/// minimum number of bars and answers null with a reason rather than a value from a shorter or
/// gapped history, so instruments with different histories are never compared on unlike windows.
/// </summary>
public static class StrategyBuilderDiscoveryMetrics
{
    /// <summary>Trading days in a year, used to annualise volatility.</summary>
    public const double TradingDaysPerYear = 252d;

    /// <summary>Longest window a metric may look back over, in bars.</summary>
    public const int MaxWindow = 1_260;

    /// <summary>
    /// Calculates <paramref name="metric"/> over the last bars of <paramref name="bars"/> (oldest
    /// first). Returns the value, or null and why not.
    /// </summary>
    public static (double? Value, string? Unavailable) Calculate(
        StrategyBuilderDiscoveryMetric metric, IReadOnlyList<StrategyBuilderDiscoveryBar> bars, int window)
    {
        ArgumentNullException.ThrowIfNull(bars);
        if (window is < 1 or > MaxWindow)
            return (null, $"The window must be between 1 and {MaxWindow} bars.");
        if (bars.Count == 0)
            return (null, "No stored bars.");

        switch (metric)
        {
            case StrategyBuilderDiscoveryMetric.LastClose:
                return (bars[^1].Close, null);

            case StrategyBuilderDiscoveryMetric.TotalReturn:
                {
                    if (Tail(bars, window + 1, out var tail) is { } reason)
                        return (null, reason);
                    return tail[0].Close <= 0d ? (null, "The first close in the window is not positive.") : (tail[^1].Close / tail[0].Close - 1d, null);
                }

            case StrategyBuilderDiscoveryMetric.AnnualizedVolatility:
                {
                    if (window < 2)
                        return (null, "Volatility needs a window of at least 2 bars.");
                    if (Tail(bars, window + 1, out var tail) is { } reason)
                        return (null, reason);
                    var returns = new double[window];
                    for (var i = 1; i < tail.Count; i++)
                    {
                        if (tail[i - 1].Close <= 0d)
                            return (null, "A close in the window is not positive.");
                        returns[i - 1] = tail[i].Close / tail[i - 1].Close - 1d;
                    }

                    // window >= 2 is checked above, so the sample variance is always defined here.
                    var variance = SelectionBiasStatistics.SampleVariance(returns)!.Value;
                    return (Math.Sqrt(variance) * Math.Sqrt(TradingDaysPerYear), null);
                }

            case StrategyBuilderDiscoveryMetric.MaxDrawdown:
                {
                    if (Tail(bars, window + 1, out var tail) is { } reason)
                        return (null, reason);
                    var peak = tail[0].Close;
                    var worst = 0d;
                    foreach (var bar in tail)
                    {
                        peak = Math.Max(peak, bar.Close);
                        if (peak > 0d)
                            worst = Math.Min(worst, bar.Close / peak - 1d);
                    }

                    return (worst, null);
                }

            case StrategyBuilderDiscoveryMetric.DistanceFromHigh:
                {
                    if (Tail(bars, window, out var tail) is { } reason)
                        return (null, reason);
                    var high = tail.Max(bar => bar.Close);
                    return high <= 0d ? (null, "No positive close in the window.") : (tail[^1].Close / high - 1d, null);
                }

            case StrategyBuilderDiscoveryMetric.MedianDollarVolume:
                {
                    if (Tail(bars, window, out var tail) is { } reason)
                        return (null, reason);
                    if (tail.Any(bar => bar.VolumeStatus != VolumeAvailability.Available))
                        return (null, "Trade volume is unavailable in the window.");
                    var sorted = tail.Select(bar => bar.Close * (double)bar.Quantity).Order().ToArray();
                    var middle = sorted.Length / 2;
                    return (sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2d, null);
                }

            case StrategyBuilderDiscoveryMetric.TradedDayShare:
                {
                    if (Tail(bars, window, out var tail) is { } reason)
                        return (null, reason);
                    if (tail.Any(bar => bar.VolumeStatus != VolumeAvailability.Available))
                        return (null, "Trade volume is unavailable in the window.");
                    return ((double)tail.Count(bar => bar.Quantity > 0) / tail.Count, null);
                }

            default:
                return (null, $"{metric} is not calculated from bars.");
        }
    }

    /// <summary>
    /// Confirmed cash distributions with an ex-date in the year to <paramref name="asOf"/>, over
    /// <paramref name="lastClose"/>. Null when no distribution is on record: that is unknown, not zero.
    /// </summary>
    public static (double? Value, string? Unavailable) TrailingDividendYield(
        IReadOnlyList<(DateOnly ExDate, decimal Amount)> distributions, DateOnly asOf, double lastClose)
    {
        ArgumentNullException.ThrowIfNull(distributions);
        if (lastClose <= 0d)
            return (null, "The latest close is not positive.");
        var from = asOf.AddYears(-1);
        var inYear = distributions.Where(d => d.ExDate > from && d.ExDate <= asOf).ToArray();
        if (inYear.Length == 0)
        {
            return (null,
                $"No confirmed cash distribution with an ex-date between {from.AddDays(1):yyyy-MM-dd} and {asOf:yyyy-MM-dd} is recorded; the Security Master does not say whether none was paid.");
        }

        return ((double)inYear.Sum(d => d.Amount) / lastClose, null);
    }

    /// <summary>
    /// The last <paramref name="count"/> bars, or why they cannot be used: too few, or spread over
    /// so many calendar days that the history has gaps a bar count would hide.
    /// </summary>
    private static string? Tail(IReadOnlyList<StrategyBuilderDiscoveryBar> bars, int count, out IReadOnlyList<StrategyBuilderDiscoveryBar> tail)
    {
        tail = [];
        if (bars.Count < count)
            return $"Needs {count} stored bars; {bars.Count} are stored up to the screen date.";

        var slice = new StrategyBuilderDiscoveryBar[count];
        for (var i = 0; i < count; i++)
            slice[i] = bars[bars.Count - count + i];

        // Five sessions a week, with half as much again for holidays and short outages.
        var span = slice[^1].Date.DayNumber - slice[0].Date.DayNumber;
        var allowed = (int)Math.Ceiling((count - 1) * 7d / 5d * 1.5d) + 10;
        if (span > allowed)
            return $"The last {count} stored bars span {span} calendar days, more than the {allowed} a gap-free history would; the history has gaps.";

        tail = slice;
        return null;
    }
}
