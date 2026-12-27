using System.Globalization;
using Meridian.FSharp.Trading;

namespace Meridian.Backtesting.Metrics;

/// <summary>
/// Aligns a strategy's day-end equity with a benchmark's daily closes on common dates and measures
/// the strategy against the benchmark with the shared F# <see cref="PerformanceSeries"/> analytics.
/// Missing, sparse or undefined inputs produce an <see cref="BenchmarkMetricsStatuses.Unavailable"/>
/// result with a reason; no figure is ever substituted.
/// </summary>
internal static class BenchmarkRelativeMetricsCalculator
{
    public static BenchmarkRelativeMetrics Compute(
        string benchmarkSymbol,
        IReadOnlyList<PortfolioSnapshot> snapshots,
        IReadOnlyDictionary<DateOnly, decimal> benchmarkCloses,
        double riskFreeRate,
        string? priceBasis = null,
        int minimumObservations = BenchmarkRelativeMetrics.DefaultMinimumObservations,
        int periodsPerYear = BenchmarkRelativeMetrics.DefaultPeriodsPerYear,
        IReadOnlyDictionary<DateOnly, double>? riskFreeRateSeries = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(benchmarkSymbol);
        ArgumentNullException.ThrowIfNull(snapshots);
        ArgumentNullException.ThrowIfNull(benchmarkCloses);
        ArgumentOutOfRangeException.ThrowIfLessThan(minimumObservations, 2);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(periodsPerYear);

        var hasSeries = riskFreeRateSeries is { Count: > 0 };
        BenchmarkRelativeMetrics Unavailable(string reason, int observations = 0, DateOnly? first = null, DateOnly? last = null) =>
            BenchmarkRelativeMetrics.Unavailable(benchmarkSymbol, reason, hasSeries ? double.NaN : riskFreeRate, observations, first, last,
                priceBasis, minimumObservations, periodsPerYear);

        if (!hasSeries && !double.IsFinite(riskFreeRate))
            return Unavailable("The risk-free rate used as the alpha hurdle is not a finite number.");
        if (snapshots.Count == 0)
            return Unavailable("The run produced no day-end equity to compare with the benchmark.");
        if (benchmarkCloses.Count == 0)
            return Unavailable($"No daily bars for {benchmarkSymbol} were found in the run's data source for the requested dates.");

        // The last day-end snapshot of a date is that date's equity.
        var equityByDate = new Dictionary<DateOnly, decimal>();
        foreach (var snapshot in snapshots)
            equityByDate[snapshot.Date] = snapshot.TotalEquity;

        var aligned = benchmarkCloses.Keys
            .Where(equityByDate.ContainsKey)
            .Order()
            .ToArray();
        if (aligned.Length < 2)
        {
            return Unavailable(
                $"Only {aligned.Length} date(s) have both strategy equity and a {benchmarkSymbol} close; at least {minimumObservations + 1} are required.",
                first: aligned.Length > 0 ? aligned[0] : null,
                last: aligned.Length > 0 ? aligned[^1] : null);
        }

        var observations = aligned.Length - 1;
        if (observations < minimumObservations)
        {
            return Unavailable(
                $"Only {observations} aligned return observation(s) are available; at least {minimumObservations} are required.",
                observations, aligned[0], aligned[^1]);
        }

        var pairs = new (double Strategy, double Benchmark)[observations];
        for (var i = 1; i < aligned.Length; i++)
        {
            var previousDate = aligned[i - 1];
            var date = aligned[i];
            var previousEquity = equityByDate[previousDate];
            var previousClose = benchmarkCloses[previousDate];
            var close = benchmarkCloses[date];
            if (previousEquity <= 0m)
            {
                return Unavailable(
                    $"Strategy equity was zero or negative on {Format(previousDate)}, so its simple returns are undefined.",
                    observations, aligned[0], aligned[^1]);
            }

            if (previousClose <= 0m || close <= 0m)
            {
                return Unavailable(
                    $"The {benchmarkSymbol} close on {Format(previousClose <= 0m ? previousDate : date)} is zero or negative.",
                    observations, aligned[0], aligned[^1]);
            }

            double strategyReturn;
            double benchmarkReturn;
            try
            {
                strategyReturn = (double)(equityByDate[date] / previousEquity - 1m);
                benchmarkReturn = (double)(close / previousClose - 1m);
            }
            catch (OverflowException)
            {
                return Unavailable($"The return ending {Format(date)} exceeds the numeric range.", observations, aligned[0], aligned[^1]);
            }

            if (strategyReturn < -1.0)
            {
                return Unavailable(
                    $"Strategy equity fell below zero on {Format(date)}, so its simple returns are undefined.",
                    observations, aligned[0], aligned[^1]);
            }

            pairs[i - 1] = (strategyReturn, benchmarkReturn);
        }

        // Alpha is linear in the per-period hurdle, so the mean of the dated hurdles gives the same
        // alpha as subtracting each date's hurdle from that date's returns.
        var hurdle = riskFreeRate;
        if (hasSeries)
        {
            var sum = 0.0;
            for (var i = 1; i < aligned.Length; i++)
                sum += riskFreeRateSeries!.GetValueOrDefault(aligned[i], riskFreeRate);
            hurdle = sum / observations;
        }

        if (!double.IsFinite(hurdle))
            return Unavailable("The risk-free rate used as the alpha hurdle is not a finite number.", observations, aligned[0], aligned[^1]);

        PerformanceSummary relative;
        PerformanceSummary benchmarkOnly;
        try
        {
            var series = new PerformanceSeries(periodsPerYear, hurdle);
            // Feeding the benchmark against itself reuses the same drawdown accumulator for it.
            var benchmark = new PerformanceSeries(periodsPerYear, 0.0);
            foreach (var (strategyReturn, benchmarkReturn) in pairs)
            {
                series.Add(strategyReturn, benchmarkReturn);
                benchmark.Add(benchmarkReturn, benchmarkReturn);
            }

            relative = series.Snapshot();
            benchmarkOnly = benchmark.Snapshot();
        }
        catch (Exception ex) when (ex is ArithmeticException or ArgumentException)
        {
            return Unavailable($"The aligned return series could not be measured: {ex.Message}", observations, aligned[0], aligned[^1]);
        }

        return new BenchmarkRelativeMetrics(
            benchmarkSymbol,
            BenchmarkMetricsStatuses.Available,
            UnavailableReason: null,
            AlignedObservations: relative.Count,
            MinimumObservations: minimumObservations,
            PeriodsPerYear: periodsPerYear,
            AlphaRiskFreeRate: hurdle,
            FirstAlignedDate: aligned[0],
            LastAlignedDate: aligned[^1],
            PriceBasis: priceBasis,
            Beta: relative.Beta,
            AnnualizedAlpha: relative.AnnualAlpha,
            Correlation: relative.Correlation,
            AnnualizedTrackingError: relative.AnnualTrackingError,
            InformationRatio: relative.InformationRatio,
            ActiveReturn: Finite(relative.ActiveReturn),
            StrategyAlignedReturn: Finite(relative.CumulativeReturn),
            BenchmarkTotalReturn: Finite(relative.BenchmarkReturn),
            BenchmarkMaxDrawdown: Finite(benchmarkOnly.MaxDrawdown));
    }

    private static double? Finite(double value) => double.IsFinite(value) ? value : null;

    private static string Format(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
