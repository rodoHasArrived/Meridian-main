using System.Globalization;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>One leg of a trade in a placebo comparison.</summary>
/// <param name="Instrument">Key of the instrument's closes.</param>
/// <param name="Weight">
/// The leg's entry notional over the trade's base notional. The weights of a one-sided trade add
/// to one; a trade that both buys and sells carries more than one in total.
/// </param>
/// <param name="Sign">+1 for a bought leg, -1 for a sold one.</param>
public readonly record struct PlaceboLeg(string Instrument, double Weight, int Sign);

/// <summary>One trade in a placebo comparison, placed on the session axis.</summary>
/// <param name="EntryIndex">First session the position is held from.</param>
/// <param name="Holding">Sessions held; at least one.</param>
/// <param name="Legs">What the trade bought and sold.</param>
public sealed record PlaceboTrade(int EntryIndex, int Holding, IReadOnlyList<PlaceboLeg> Legs);

/// <summary>Outcome of <see cref="PlaceboStatistics.Run"/>: figures, or why there are none.</summary>
/// <param name="Result">The figures; null when the comparison could not be made.</param>
/// <param name="Error">Why it could not be made.</param>
public sealed record PlaceboComputation(StrategyBuilderPlaceboResult? Result, string? Error = null);

/// <summary>
/// Arithmetic of the placebo (random-timing) study: would entering the same instruments on
/// random dates, for the same holding lengths, have returned as much per trade?
/// </summary>
/// <remarks>
/// <para>
/// A trade's return over sessions [i, j] is the sum over its legs of weight × sign ×
/// (close[j] / close[i] − 1). The actual statistic is the mean of that over the trades at their
/// real sessions. One draw moves every trade to a start session chosen uniformly from those that
/// leave room for its holding length, and takes the same mean. Instruments, sides, leg weights
/// and holding lengths never change: only the entry date does.
/// </para>
/// <para>
/// Both sides are priced at closes and before costs so that they are comparable. Capital limits
/// and overlapping positions are ignored and trades are treated as independent. The result is
/// evidence about past timing in one sample, not a forecast.
/// </para>
/// </remarks>
public static class PlaceboStatistics
{
    /// <summary>Fewest draws a study takes.</summary>
    public const int MinDraws = 100;

    /// <summary>Most draws a study takes.</summary>
    public const int MaxDraws = 5_000;

    /// <summary>Draws when the request names none.</summary>
    public const int DefaultDraws = 1_000;

    /// <summary>Seed when the request names none.</summary>
    public const int DefaultSeed = 20_261_220;

    /// <summary>Fewest trades for a mean per trade to be worth comparing.</summary>
    public const int MinTrades = 10;

    /// <summary>Fewest sessions for random entry dates to have room to differ.</summary>
    public const int MinSessions = 30;

    /// <summary>Bins of the histogram when the draws vary.</summary>
    public const int HistogramBins = 20;

    /// <summary>A one-sided p-value at or below this reads as a difference from random timing.</summary>
    public const double ReadingThreshold = 0.05;

    /// <summary>
    /// Two means closer than this, relative to the larger of one and the actual mean's size,
    /// count as equal. Means of identical windows summed in a different order differ in the last
    /// few bits; without the allowance a tie would read as a win or a loss at random.
    /// </summary>
    public const double TieTolerance = 1e-12;

    /// <summary>Why <paramref name="draws"/> cannot be used; null when it can.</summary>
    public static string? CheckDraws(int draws) =>
        draws is < MinDraws or > MaxDraws ? $"Draws must be between {MinDraws} and {MaxDraws}." : null;

    /// <summary>
    /// The value at <paramref name="percentile"/> (0 to 100) of ascending <paramref name="sorted"/>
    /// by nearest rank: the value at position ceil(percentile / 100 × n), counting from one. It is
    /// always one of the values; nothing is interpolated. The median of an even count is
    /// therefore the lower of the two middle values.
    /// </summary>
    public static double NearestRank(IReadOnlyList<double> sorted, double percentile)
    {
        ArgumentNullException.ThrowIfNull(sorted);
        if (sorted.Count == 0)
            throw new ArgumentException("At least one value is required.", nameof(sorted));
        var rank = (int)Math.Ceiling(percentile / 100d * sorted.Count);
        return sorted[Math.Clamp(rank, 1, sorted.Count) - 1];
    }

    /// <summary>Close-to-close return of <paramref name="trade"/> entered at <paramref name="start"/>.</summary>
    public static double TradeReturn(IReadOnlyDictionary<string, double[]> closes, PlaceboTrade trade, int start)
    {
        ArgumentNullException.ThrowIfNull(closes);
        ArgumentNullException.ThrowIfNull(trade);
        var total = 0d;
        foreach (var leg in trade.Legs)
        {
            var series = closes[leg.Instrument];
            total += leg.Weight * leg.Sign * (series[start + trade.Holding] / series[start] - 1d);
        }

        return total;
    }

    /// <summary>Compares the trades' real timing with random timing.</summary>
    /// <param name="closes">Each instrument's close on every session of the axis; all the same length.</param>
    /// <param name="trades">The trades, on that axis.</param>
    /// <param name="draws">Random-timing portfolios to draw.</param>
    /// <param name="seed">
    /// Seed of the single <see cref="Random"/> the draws consume in a fixed order: draw by draw and,
    /// inside a draw, trade by trade in the order given. A seeded <see cref="Random"/> produces
    /// the same sequence on every runtime, so the same inputs always give the same figures.
    /// </param>
    /// <returns>The figures, or the reason there are none. Nothing is reported as zero for want of data.</returns>
    public static PlaceboComputation Run(
        IReadOnlyDictionary<string, double[]> closes,
        IReadOnlyList<PlaceboTrade> trades,
        int draws = DefaultDraws,
        int seed = DefaultSeed)
    {
        ArgumentNullException.ThrowIfNull(closes);
        ArgumentNullException.ThrowIfNull(trades);
        if (CheckDraws(draws) is { } drawsError)
            return new PlaceboComputation(null, drawsError);
        if (trades.Count < MinTrades)
            return new PlaceboComputation(null, $"A placebo comparison needs at least {MinTrades} closed trades; {trades.Count} can be compared.");

        var sessions = closes.Count == 0 ? 0 : closes.Values.First().Length;
        if (closes.Values.Any(series => series.Length != sessions))
            return new PlaceboComputation(null, "The instruments' closes do not cover the same sessions.");
        if (sessions < MinSessions)
            return new PlaceboComputation(null, $"A placebo comparison needs at least {MinSessions} sessions on which every traded instrument has a close; there are {sessions}.");
        if (closes.Values.Any(series => series.Any(close => !double.IsFinite(close) || close <= 0d)))
            return new PlaceboComputation(null, "Every close must be a positive number: a return cannot be measured from a price of zero or less.");

        foreach (var trade in trades)
        {
            if (trade is null || trade.Legs is not { Count: > 0 } || trade.Legs.Any(leg => !closes.ContainsKey(leg.Instrument)))
                return new PlaceboComputation(null, "Every trade needs at least one leg, and every leg an instrument with closes.");
            if (trade.Holding < 1 || trade.EntryIndex < 0 || trade.EntryIndex + trade.Holding > sessions - 1)
                return new PlaceboComputation(null, "Every trade must be held for at least one session and lie inside the sessions.");
        }

        var actual = trades.Average(trade => TradeReturn(closes, trade, trade.EntryIndex));

        var random = new Random(seed);
        var statistics = new double[draws];
        for (var draw = 0; draw < draws; draw++)
        {
            var sum = 0d;
            foreach (var trade in trades)
                sum += TradeReturn(closes, trade, random.Next(sessions - trade.Holding));
            statistics[draw] = sum / trades.Count;
        }

        var tolerance = TieTolerance * Math.Max(1d, Math.Abs(actual));
        var atOrAbove = statistics.Count(value => value >= actual - tolerance);
        var atOrBelow = statistics.Count(value => value <= actual + tolerance);
        var pValue = (atOrAbove + 1d) / (draws + 1d);
        var lowerTail = (atOrBelow + 1d) / (draws + 1d);

        var sorted = statistics.Order().ToArray();
        var mean = statistics.Average();
        var deviation = Math.Sqrt(statistics.Sum(value => (value - mean) * (value - mean)) / (draws - 1));
        var (histogram, position, actualBin) = Bin(sorted, actual, tolerance);

        // Ties count on both sides, so the two tails add to more than one and cannot both be small.
        var reading = pValue <= ReadingThreshold ? StrategyBuilderPlaceboReading.BeatsRandomTiming
            : lowerTail <= ReadingThreshold ? StrategyBuilderPlaceboReading.WorseThanRandomTiming
            : StrategyBuilderPlaceboReading.Inconclusive;

        return new PlaceboComputation(new StrategyBuilderPlaceboResult(
            trades.Count,
            ExcludedTrades: 0,
            sessions,
            draws,
            seed,
            actual,
            RealizedNetMeanReturn: null,
            mean,
            NearestRank(sorted, 50d),
            NearestRank(sorted, 5d),
            NearestRank(sorted, 95d),
            deviation,
            actual - mean,
            atOrAbove,
            atOrBelow,
            pValue,
            lowerTail,
            histogram,
            position,
            actualBin,
            reading,
            Describe(reading, trades.Count, draws, actual, mean, atOrAbove, atOrBelow, pValue, lowerTail)));
    }

    private static (IReadOnlyList<StrategyBuilderPlaceboBin> Bins, StrategyBuilderPlaceboActualPosition Position, int? ActualBin) Bin(
        double[] sorted, double actual, double tolerance)
    {
        var (min, max) = (sorted[0], sorted[^1]);
        var position = actual < min - tolerance ? StrategyBuilderPlaceboActualPosition.BelowRange
            : actual > max + tolerance ? StrategyBuilderPlaceboActualPosition.AboveRange
            : StrategyBuilderPlaceboActualPosition.WithinRange;
        var within = position == StrategyBuilderPlaceboActualPosition.WithinRange;

        // Draws that differ only by rounding are one value, not twenty bins a few bits wide.
        if (max - min <= tolerance)
            return ([new StrategyBuilderPlaceboBin(min, max, sorted.Length)], position, within ? 0 : null);

        var width = (max - min) / HistogramBins;
        int IndexOf(double value) => Math.Clamp((int)Math.Floor((value - min) / width), 0, HistogramBins - 1);

        var counts = new int[HistogramBins];
        foreach (var value in sorted)
            counts[IndexOf(value)]++;

        // Each bin's upper edge is the next one's lower edge, computed the same way, so the bins
        // are contiguous exactly and the last ends at the highest draw.
        double Edge(int index) => index == HistogramBins ? max : min + index * width;
        var bins = new StrategyBuilderPlaceboBin[HistogramBins];
        for (var index = 0; index < HistogramBins; index++)
            bins[index] = new StrategyBuilderPlaceboBin(Edge(index), Edge(index + 1), counts[index]);

        return (bins, position, within ? IndexOf(actual) : null);
    }

    private static string Describe(
        StrategyBuilderPlaceboReading reading, int trades, int draws, double actual, double mean,
        int atOrAbove, int atOrBelow, double pValue, double lowerTail)
    {
        var figures = string.Create(CultureInfo.InvariantCulture,
            $"The {trades} trades returned {actual * 100d:0.00}% each on average from close to close; the same trades entered on random dates returned {mean * 100d:0.00}%.");
        return reading switch
        {
            StrategyBuilderPlaceboReading.BeatsRandomTiming => string.Create(CultureInfo.InvariantCulture,
                $"{figures} {atOrAbove} of {draws} random-timing draws did as well (one-sided p = {pValue:0.####}), so in this sample the entry dates did better than chance would usually give. That describes these past trades, not the next ones."),
            StrategyBuilderPlaceboReading.WorseThanRandomTiming => string.Create(CultureInfo.InvariantCulture,
                $"{figures} Only {atOrBelow} of {draws} random-timing draws did as badly (lower-tail p = {lowerTail:0.####}), so in this sample the entry dates did worse than chance would usually give."),
            _ => string.Create(CultureInfo.InvariantCulture,
                $"{figures} {atOrAbove} of {draws} random-timing draws did at least as well (one-sided p = {pValue:0.####}), so in this sample the entry dates cannot be told apart from random ones.")
        };
    }
}
