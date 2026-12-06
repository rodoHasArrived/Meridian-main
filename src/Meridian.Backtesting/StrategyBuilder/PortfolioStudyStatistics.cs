using System.Globalization;
using Meridian.Backtesting.Sdk.Strategies.Composed;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>
/// Arithmetic behind the period and combination studies: splitting one equity series by calendar
/// period, and adding several equity series into one portfolio.
/// </summary>
/// <remarks>
/// Everything here describes series that were already simulated. Sleeves are added as they ran:
/// no cash moves between them, no orders are netted and no weights are rebalanced.
/// </remarks>
public static class PortfolioStudyStatistics
{
    /// <summary>
    /// Days a period's first or last value may fall short of the calendar period before it counts
    /// as partial: a year whose first session follows New Year is still a whole year. A month
    /// allows less, since a week is a quarter of it.
    /// </summary>
    public static int PartialToleranceDays(StrategyBuilderPeriodLength length) =>
        length == StrategyBuilderPeriodLength.Month ? 4 : 7;

    /// <summary>Splits a run's equity series and closed trades by calendar period.</summary>
    /// <param name="equity">The run's value per day, with the rules-off baseline when one was run.</param>
    /// <param name="trades">The run's trades.</param>
    /// <param name="initialCapital">Starting cash, which opens the first period.</param>
    /// <param name="from">First day the run had bars for, or of its window.</param>
    /// <param name="to">Last day the run had bars for, or of its window.</param>
    /// <param name="length">Length of each period.</param>
    /// <returns>The periods in date order; empty when there is no equity.</returns>
    public static IReadOnlyList<StrategyBuilderPeriodResult> SplitByPeriod(
        IReadOnlyList<StrategyBuilderEquityPoint> equity,
        IReadOnlyList<ComposedTrade> trades,
        decimal initialCapital,
        DateOnly from,
        DateOnly to,
        StrategyBuilderPeriodLength length)
    {
        ArgumentNullException.ThrowIfNull(equity);
        ArgumentNullException.ThrowIfNull(trades);
        var hasBaseline = equity.Count > 0 && equity.All(point => point.BaselineEquity is not null);
        var closed = trades
            .Where(trade => trade is { Status: ComposedTradeStatus.Closed, RelativePnl: not null, ClosedDate: not null })
            .ToLookup(trade => PeriodStart(trade.ClosedDate!.Value, length));

        var periods = new List<StrategyBuilderPeriodResult>();
        var startEquity = initialCapital;
        var startBaseline = initialCapital;
        foreach (var group in equity.OrderBy(point => point.Date).GroupBy(point => PeriodStart(point.Date, length)))
        {
            var points = group.ToArray();
            var end = points[^1];
            var peak = startEquity;
            var drawdown = 0d;
            foreach (var point in points)
            {
                peak = Math.Max(peak, point.Equity);
                if (peak > 0m)
                    drawdown = Math.Max(drawdown, (double)((peak - point.Equity) / peak));
            }

            var netPnl = end.Equity - startEquity;
            decimal? baselineNetPnl = hasBaseline ? end.BaselineEquity!.Value - startBaseline : null;
            var periodTrades = closed[group.Key].ToArray();
            periods.Add(new StrategyBuilderPeriodResult(
                Label(group.Key, length),
                points[0].Date,
                end.Date,
                // Judged on the days the run has values for, which the window bounds: a window
                // that opens in January over bars that start in November is still a partial year.
                Math.Max(from.DayNumber, points[0].Date.DayNumber) - group.Key.DayNumber > PartialToleranceDays(length)
                    || PeriodEnd(group.Key, length).DayNumber - Math.Min(to.DayNumber, end.Date.DayNumber) > PartialToleranceDays(length),
                startEquity,
                end.Equity,
                netPnl,
                startEquity > 0m ? (double)(netPnl / startEquity) : null,
                baselineNetPnl,
                netPnl - baselineNetPnl,
                drawdown,
                periodTrades.Length,
                periodTrades.Count(trade => trade.RelativePnl > 0m),
                periodTrades.Sum(trade => trade.RelativePnl!.Value)));

            startEquity = end.Equity;
            if (hasBaseline)
                startBaseline = end.BaselineEquity!.Value;
        }

        return periods;
    }

    /// <summary>How a run's result is spread across <paramref name="periods"/>; null when there are none.</summary>
    public static StrategyBuilderPeriodConcentration? Concentrate(IReadOnlyList<StrategyBuilderPeriodResult> periods)
    {
        ArgumentNullException.ThrowIfNull(periods);
        if (periods.Count == 0)
            return null;

        var measure = periods.All(period => period.RuleContribution is not null)
            ? StrategyBuilderPeriodMeasure.RuleContribution
            : StrategyBuilderPeriodMeasure.NetPnl;
        var values = periods
            .Select(period => measure == StrategyBuilderPeriodMeasure.RuleContribution ? period.RuleContribution!.Value : period.NetPnl)
            .ToArray();
        int best = 0, worst = 0;
        for (var i = 1; i < values.Length; i++)
        {
            // The earliest period wins a tie so the answer is repeatable.
            if (values[i] > values[best])
                best = i;
            if (values[i] < values[worst])
                worst = i;
        }

        var total = values.Sum();
        var gains = values.Where(value => value > 0m).Sum();
        return new StrategyBuilderPeriodConcentration(
            measure,
            total,
            values.Count(value => value > 0m),
            best,
            worst,
            total - values[best],
            gains > 0m ? (double)(values[best] / gains) : null);
    }

    /// <summary>
    /// Puts several equity series on one set of dates: every date any of them has. A series with
    /// no value on a date keeps its previous one, and its starting capital before its first.
    /// </summary>
    /// <param name="sleeves">Each sleeve's starting capital and value per day.</param>
    /// <returns>The dates in order, each sleeve's value on every date, and how many values each sleeve had carried.</returns>
    public static (IReadOnlyList<DateOnly> Dates, decimal[][] Values, int[] Carried) Align(
        IReadOnlyList<(decimal Capital, IReadOnlyList<(DateOnly Date, decimal Equity)> Equity)> sleeves)
    {
        ArgumentNullException.ThrowIfNull(sleeves);
        var dates = sleeves.SelectMany(sleeve => sleeve.Equity.Select(point => point.Date)).Distinct().Order().ToArray();
        var values = new decimal[sleeves.Count][];
        var carried = new int[sleeves.Count];
        for (var s = 0; s < sleeves.Count; s++)
        {
            var own = new Dictionary<DateOnly, decimal>();
            foreach (var (date, equity) in sleeves[s].Equity)
                own[date] = equity;

            var last = sleeves[s].Capital;
            values[s] = new decimal[dates.Length];
            for (var t = 0; t < dates.Length; t++)
            {
                if (own.TryGetValue(dates[t], out var value))
                    last = value;
                else
                    carried[s]++;
                values[s][t] = last;
            }
        }

        return (dates, values, carried);
    }

    /// <summary>Largest fall from a running high, counting <paramref name="start"/> as the first high.</summary>
    /// <returns>The fall in money, and the largest fall as a fraction of the high it fell from.</returns>
    public static (decimal Amount, double Percent) MaxDrawdown(decimal start, IEnumerable<decimal> equity)
    {
        ArgumentNullException.ThrowIfNull(equity);
        var peak = start;
        var amount = 0m;
        var percent = 0d;
        foreach (var value in equity)
        {
            peak = Math.Max(peak, value);
            amount = Math.Max(amount, peak - value);
            if (peak > 0m)
                percent = Math.Max(percent, (double)((peak - value) / peak));
        }

        return (amount, percent);
    }

    /// <summary>Sample standard deviation; null for fewer than two values or a value that is not finite.</summary>
    public static double? StandardDeviation(IReadOnlyList<double> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Any(value => !double.IsFinite(value)))
            return null;
        return SelectionBiasStatistics.SampleVariance(values) is { } variance ? Math.Sqrt(variance) : null;
    }

    /// <summary>Pearson correlation of two equally long series.</summary>
    /// <returns>Null when they differ in length, have fewer than two values, or either does not vary.</returns>
    public static double? Correlation(IReadOnlyList<double> first, IReadOnlyList<double> second)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        if (first.Count != second.Count || first.Count < 2)
            return null;

        var meanFirst = first.Average();
        var meanSecond = second.Average();
        double cross = 0d, squaresFirst = 0d, squaresSecond = 0d;
        for (var i = 0; i < first.Count; i++)
        {
            var a = first[i] - meanFirst;
            var b = second[i] - meanSecond;
            cross += a * b;
            squaresFirst += a * a;
            squaresSecond += b * b;
        }

        var scale = Math.Sqrt(squaresFirst) * Math.Sqrt(squaresSecond);
        if (!(scale > 1e-24) || !double.IsFinite(scale))
            return null;
        return Math.Clamp(cross / scale, -1d, 1d);
    }

    /// <summary>
    /// Each sleeve's share of the variance of the combined return. A sleeve's contribution on a
    /// day is its change in value over the combined value the day before, so the contributions
    /// add up to the combined return and the shares add up to one.
    /// </summary>
    /// <param name="values">Each sleeve's value on the same dates.</param>
    /// <returns>Null when there are fewer than three dates, the combined value is not positive, or the combined return does not vary.</returns>
    public static double[]? RiskShares(IReadOnlyList<IReadOnlyList<decimal>> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count == 0 || values[0].Count < 3 || values.Any(series => series.Count != values[0].Count))
            return null;

        var periods = values[0].Count - 1;
        var combined = new double[periods];
        var contributions = new double[values.Count][];
        for (var s = 0; s < values.Count; s++)
            contributions[s] = new double[periods];

        for (var t = 1; t <= periods; t++)
        {
            var before = values.Sum(series => series[t - 1]);
            if (before <= 0m)
                return null;
            for (var s = 0; s < values.Count; s++)
            {
                contributions[s][t - 1] = (double)((values[s][t] - values[s][t - 1]) / before);
                combined[t - 1] += contributions[s][t - 1];
            }
        }

        var mean = combined.Average();
        var variance = combined.Sum(value => (value - mean) * (value - mean));
        if (!(variance > 1e-24) || !double.IsFinite(variance))
            return null;

        return
        [
            .. contributions.Select(series =>
            {
                var own = series.Average();
                return series.Select((value, t) => (value - own) * (combined[t] - mean)).Sum() / variance;
            })
        ];
    }

    /// <summary>
    /// Shares one sleeve bought while another sold, per symbol. Within a day each sleeve's fills
    /// in a symbol are netted first, so a sleeve trading against itself is not counted.
    /// </summary>
    /// <param name="fills">Each sleeve's fills, in sleeve order.</param>
    /// <returns>Per symbol: the days it happened, the shares, and those shares at the day's average fill price.</returns>
    public static IReadOnlyDictionary<string, (int Days, long Shares, decimal Notional)> OffsettingTrades(
        IReadOnlyList<IReadOnlyList<StrategyBuilderFill>> fills)
    {
        ArgumentNullException.ThrowIfNull(fills);
        var totals = new Dictionary<string, (int Days, long Shares, decimal Notional)>(StringComparer.OrdinalIgnoreCase);
        var days = fills
            .SelectMany((sleeveFills, sleeve) => sleeveFills.Select(fill => (sleeve, fill)))
            .GroupBy(item => (item.fill.Date, Symbol: item.fill.Symbol.ToUpperInvariant()));
        foreach (var day in days)
        {
            long bought = 0, sold = 0;
            foreach (var net in day.GroupBy(item => item.sleeve).Select(group => group.Sum(item => item.fill.Quantity)))
            {
                if (net > 0)
                    bought += net;
                else
                    sold -= net;
            }

            var offset = Math.Min(bought, sold);
            if (offset <= 0)
                continue;

            var traded = day.Sum(item => Math.Abs(item.fill.Quantity));
            var averagePrice = traded > 0 ? day.Sum(item => Math.Abs(item.fill.Quantity) * item.fill.Price) / traded : 0m;
            var current = totals.GetValueOrDefault(day.Key.Symbol);
            totals[day.Key.Symbol] = (current.Days + 1, current.Shares + offset, current.Notional + offset * averagePrice);
        }

        return totals;
    }

    private static DateOnly PeriodStart(DateOnly date, StrategyBuilderPeriodLength length) => length switch
    {
        StrategyBuilderPeriodLength.Month => new DateOnly(date.Year, date.Month, 1),
        StrategyBuilderPeriodLength.Quarter => new DateOnly(date.Year, (date.Month - 1) / 3 * 3 + 1, 1),
        _ => new DateOnly(date.Year, 1, 1)
    };

    private static DateOnly PeriodEnd(DateOnly start, StrategyBuilderPeriodLength length) => length switch
    {
        StrategyBuilderPeriodLength.Month => start.AddMonths(1).AddDays(-1),
        StrategyBuilderPeriodLength.Quarter => start.AddMonths(3).AddDays(-1),
        _ => new DateOnly(start.Year, 12, 31)
    };

    private static string Label(DateOnly start, StrategyBuilderPeriodLength length) => length switch
    {
        StrategyBuilderPeriodLength.Month => start.ToString("yyyy-MM", CultureInfo.InvariantCulture),
        StrategyBuilderPeriodLength.Quarter => string.Create(CultureInfo.InvariantCulture, $"{start.Year}-Q{(start.Month - 1) / 3 + 1}"),
        _ => start.Year.ToString(CultureInfo.InvariantCulture)
    };
}
