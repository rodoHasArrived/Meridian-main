using System.Text.Json.Serialization;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>A shared close, in the backtest's account units. Differences are second less first.</summary>
public sealed record StrategyBuilderEquityGap(
    [property: JsonRequired] DateOnly Date,
    [property: JsonRequired] decimal FirstEquity,
    [property: JsonRequired] decimal SecondEquity)
{
    public decimal Difference => SecondEquity - FirstEquity;
}

/// <summary>
/// Bounded observations from two completed source runs. Drawdowns are full-run fractions from
/// the engine. A null fill comparison means at least one list is missing or truncated.
/// </summary>
public sealed record StrategyBuilderProviderImpact(
    [property: JsonRequired] int SharedDates,
    [property: JsonRequired] int FirstOnlyDates,
    [property: JsonRequired] int SecondOnlyDates,
    [property: JsonRequired] int AmbiguousDates,
    [property: JsonRequired] int DifferentDates,
    [property: JsonRequired] StrategyBuilderEquityGap? FirstDifference,
    [property: JsonRequired] StrategyBuilderEquityGap? WidestDifference,
    [property: JsonRequired] StrategyBuilderEquityGap? LastShared,
    [property: JsonRequired] decimal? FirstMaxDrawdown,
    [property: JsonRequired] decimal? SecondMaxDrawdown,
    [property: JsonRequired] int FirstFillCount,
    [property: JsonRequired] int SecondFillCount,
    [property: JsonRequired] int? DifferentFillDates,
    [property: JsonRequired] DateOnly? FirstFillDifference,
    [property: JsonRequired] decimal CommissionDifference,
    [property: JsonRequired] decimal BeforeCommissionDifference)
{
    [JsonRequired]
    public bool FirstRepeatedSessions { get; init; }

    [JsonRequired]
    public bool SecondRepeatedSessions { get; init; }

    public bool Incomplete => FirstRepeatedSessions || SecondRepeatedSessions
        || SharedDates == 0 || FirstOnlyDates != 0 || SecondOnlyDates != 0
        || AmbiguousDates != 0 || DifferentFillDates is null || FirstMaxDrawdown is null || SecondMaxDrawdown is null;

    public bool NeedsReview => Incomplete || DifferentDates != 0 || DifferentFillDates > 0
        || FirstMaxDrawdown != SecondMaxDrawdown || CommissionDifference != 0m;

    internal static StrategyBuilderProviderImpact Measure(
        StrategyBuilderBacktestResponse first, StrategyBuilderBacktestResponse second, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var left = Index(first, ct, out var firstDrawdown);
        var right = Index(second, ct, out var secondDrawdown);
        var shared = 0;
        var firstOnly = 0;
        var secondOnly = 0;
        var ambiguous = 0;
        var different = 0;
        StrategyBuilderEquityGap? earliest = null, widest = null, last = null;
        foreach (var day in left.Keys.Union(right.Keys).Order())
        {
            ct.ThrowIfCancellationRequested();
            var hasFirst = left.TryGetValue(day, out var a);
            var hasSecond = right.TryGetValue(day, out var b);
            if ((hasFirst && a is null) || (hasSecond && b is null))
                ambiguous++;
            else if (!hasFirst)
                secondOnly++;
            else if (!hasSecond)
                firstOnly++;
            else
            {
                shared++;
                last = new(day, a!.Value, b!.Value);
                if (last.Difference == 0m)
                    continue;

                different++;
                earliest ??= last;
                if (widest is null || Math.Abs(last.Difference) > Math.Abs(widest.Difference))
                    widest = last;
            }
        }

        var aSummary = first.Summary!;
        var bSummary = second.Summary!;
        var fees = bSummary.TotalCommissions - aSummary.TotalCommissions;
        var (fillDays, firstFillDay) = CompareFills(first, second, ct);
        return new(shared, firstOnly, secondOnly, ambiguous, different, earliest, widest, last,
            firstDrawdown,
            secondDrawdown,
            aSummary.FillCount, bSummary.FillCount, fillDays, firstFillDay, fees,
            bSummary.NetPnl - aSummary.NetPnl + fees)
        {
            FirstRepeatedSessions = first.RepeatedSessions,
            SecondRepeatedSessions = second.RepeatedSessions
        };
    }

    // Engine snapshots also include calendar days without bars. Require an observed close for
    // every instrument and one unambiguous equity mark on that session. Never carry a mark forward.
    private static Dictionary<DateOnly, decimal?> Index(
        StrategyBuilderBacktestResponse run, CancellationToken ct, out decimal? drawdown)
    {
        drawdown = null;
        var sessions = new Dictionary<DateOnly, decimal?>();
        if (run.Daily is not { } daily)
            return sessions;

        var equity = new Dictionary<DateOnly, decimal?>();
        foreach (var point in run.Equity ?? [])
        {
            if (!equity.TryAdd(point.Date, point.Equity))
                equity[point.Date] = null;
        }

        if (equity.Count > 0 && !equity.ContainsValue(null))
            drawdown = run.Summary!.MaxDrawdownPercent;

        for (var i = 0; i < daily.Dates.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var date = daily.Dates[i];
            if (daily.Closes.Count == 0 || daily.Closes.Values.Any(column => column.Count <= i || column[i] is null)
                || !sessions.TryAdd(date, equity.GetValueOrDefault(date)))
                sessions[date] = null;
        }

        return sessions;
    }

    // Compare multisets, so a reordering within a day is harmless and repeated fills still count.
    // The Builder exposes date, symbol, quantity, price and commission, not an execution identity.
    private static (int? Days, DateOnly? First) CompareFills(
        StrategyBuilderBacktestResponse first, StrategyBuilderBacktestResponse second, CancellationToken ct)
    {
        if (first.Fills is not { } left || second.Fills is not { } right
            || left.Count != first.Summary!.FillCount || right.Count != second.Summary!.FillCount)
            return (null, null);

        var counts = new Dictionary<StrategyBuilderFill, int>();
        foreach (var fill in left)
            counts[fill] = counts.GetValueOrDefault(fill) + 1;
        foreach (var fill in right)
        {
            ct.ThrowIfCancellationRequested();
            counts[fill] = counts.GetValueOrDefault(fill) - 1;
        }

        var dates = counts.Where(pair => pair.Value != 0).Select(pair => pair.Key.Date).Distinct().ToArray();
        return (dates.Length, dates.Length == 0 ? null : dates.Min());
    }
}
