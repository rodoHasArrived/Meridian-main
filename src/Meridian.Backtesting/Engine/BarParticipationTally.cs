using Meridian.Contracts.Domain.Models;

namespace Meridian.Backtesting.Engine;

/// <summary>
/// Adds up, per symbol and bar, the shares the run filled against that bar, so the bias
/// disclosure can say how much of each bar's traded volume the simulation assumed it could take
/// (backtesting-009). Order-book fills are not counted: they consume visible depth, not bar volume.
/// </summary>
internal sealed class BarParticipationTally
{
    private readonly Dictionary<(string Symbol, DateTimeOffset Timestamp), (long Filled, decimal Volume)> _bars = new();

    public void Record(HistoricalBar bar, DateTimeOffset timestamp, long filledQuantity)
    {
        ArgumentNullException.ThrowIfNull(bar);
        if (filledQuantity == 0)
            return;

        var key = (bar.Symbol.ToUpperInvariant(), timestamp);
        var filled = _bars.TryGetValue(key, out var existing) ? existing.Filled : 0L;
        _bars[key] = (filled + Math.Abs(filledQuantity), bar.Quantity);
    }

    public BarParticipationSummary Summarize(decimal threshold)
    {
        var barsTraded = 0;
        var barsAboveThreshold = 0;
        var zeroVolumeBars = 0;
        decimal? largest = null;
        var exceedsRange = false;
        string? largestSymbol = null;
        DateTimeOffset? largestAt = null;

        // Ordered so the reported largest bar does not depend on dictionary order.
        foreach (var ((symbol, timestamp), (filled, volume)) in _bars
                     .OrderBy(static pair => pair.Key.Timestamp)
                     .ThenBy(static pair => pair.Key.Symbol, StringComparer.Ordinal))
        {
            barsTraded++;
            if (volume <= 0)
            {
                zeroVolumeBars++;
                continue;
            }

            // An uncapped fill against a tiny trade can exceed decimal range.
            // Still count the violation and disclose that no maximum fits.
            if (volume < 1m && filled > decimal.MaxValue * volume)
            {
                barsAboveThreshold++;
                exceedsRange = true;
                continue;
            }
            var participation = (decimal)filled / volume;
            if (participation > threshold)
                barsAboveThreshold++;
            if (largest is null || participation > largest)
            {
                largest = participation;
                largestSymbol = symbol;
                largestAt = timestamp;
            }
        }

        return exceedsRange
            ? new BarParticipationSummary(barsTraded, barsAboveThreshold, zeroVolumeBars, null, null, null) { ExceedsRange = true }
            : new BarParticipationSummary(barsTraded, barsAboveThreshold, zeroVolumeBars, largest, largestSymbol, largestAt);
    }
}

/// <summary>How much of the traded bars' volume a run's fills took.</summary>
/// <param name="BarsTraded">Bars, per symbol, that received at least one fill.</param>
/// <param name="BarsAboveThreshold">Of those, bars where the run filled more than the disclosure threshold of the bar's volume.</param>
/// <param name="ZeroVolumeBars">Bars with fills but no recorded volume; the engine refuses these, so a non-zero count means a model bypassed it.</param>
/// <param name="LargestParticipation">The largest share of one bar's volume the run filled, or null when nothing filled against bars.</param>
/// <param name="LargestSymbol">Symbol of that bar.</param>
/// <param name="LargestAt">Timestamp of that bar.</param>
internal sealed record BarParticipationSummary(
    int BarsTraded,
    int BarsAboveThreshold,
    int ZeroVolumeBars,
    decimal? LargestParticipation,
    string? LargestSymbol,
    DateTimeOffset? LargestAt)
{
    public bool ExceedsRange { get; init; }
}
