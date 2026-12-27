using Meridian.FSharp.Trading;

namespace Meridian.QuantScript.Api;

public sealed record ReturnPoint(DateOnly Date, double Value);

public enum ReturnKind { Arithmetic, Log, Cumulative, Rolling, DrawdownSeries, RollingStat }

/// <summary>Matched observations only. Null ratios have insufficient data or an undefined denominator.</summary>
public sealed record PerformanceComparison(
    int Count, double ArithmeticMean, double GeometricMean, double CumulativeReturn, double? Cagr,
    double? AnnualVolatility, double? Sharpe, double? Sortino, double DownsideDeviation, double? Omega,
    double MaxDrawdown, int LongestUnderwaterPeriods, int? RecoveryPeriods, double UlcerIndex, double? Calmar,
    double BenchmarkReturn, double ActiveReturn, double? AnnualTrackingError, double? InformationRatio,
    double? Beta, double? AnnualAlpha, double? Correlation);

public sealed record RollingComparisonPoint(
    DateOnly Date, double CumulativeReturn, double BenchmarkReturn, double? Correlation);

/// <summary>
/// An ordered series of per-period returns (arithmetic or log).
/// Produced by PriceSeries extension methods; all statistical methods are instance methods here.
/// </summary>
public sealed class ReturnSeries
{
    public string Symbol { get; }
    public ReturnKind Kind { get; }
    public IReadOnlyList<ReturnPoint> Points { get; }
    public int Count => Points.Count;

    public ReturnSeries(string symbol, ReturnKind kind, IReadOnlyList<ReturnPoint> points)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        ArgumentNullException.ThrowIfNull(points);
        Symbol = symbol;
        Kind = kind;
        Points = points;
    }

    private IReadOnlyList<double> Values => [.. Points.Select(p => p.Value)];

    /// <summary>Annualised Sharpe ratio (252 trading days). Risk-free rate in decimal (e.g. 0.04).</summary>
    public double SharpeRatio(double riskFreeRate = 0.04) =>
        StatisticsEngine.Sharpe(Values, riskFreeRate);

    /// <summary>Annualised Sortino ratio using downside deviation.</summary>
    public double SortinoRatio(double riskFreeRate = 0.04) =>
        StatisticsEngine.Sortino(Values, riskFreeRate);

    /// <summary>Annualised volatility (std dev of daily returns × √252).</summary>
    public double AnnualizedVolatility() =>
        StatisticsEngine.AnnualizedVolatility(Values);

    /// <summary>Maximum peak-to-trough drawdown as a fraction (e.g. 0.25 = 25%).</summary>
    public double MaxDrawdown() =>
        StatisticsEngine.MaxDrawdown(Values);

    /// <summary>Full drawdown series for every period.</summary>
    public IReadOnlyList<ReturnPoint> DrawdownSeries()
    {
        var dd = StatisticsEngine.DrawdownSeries(Values);
        return Points.Select((p, i) => new ReturnPoint(p.Date, dd[i])).ToList();
    }

    /// <summary>Beta relative to a benchmark return series.</summary>
    public double Beta(ReturnSeries benchmark)
    {
        var (a, b) = StatisticsEngine.AlignByDate(this, benchmark);
        return StatisticsEngine.Beta(a, b);
    }

    /// <summary>Jensen's Alpha relative to a benchmark return series (annualised).</summary>
    public double Alpha(ReturnSeries benchmark, double riskFreeRate = 0.04)
    {
        var (a, b) = StatisticsEngine.AlignByDate(this, benchmark);
        return StatisticsEngine.Alpha(a, b, riskFreeRate);
    }

    /// <summary>Pearson correlation with another return series (aligned by date).</summary>
    public double Correlation(ReturnSeries other)
    {
        var (a, b) = StatisticsEngine.AlignByDate(this, other);
        return StatisticsEngine.Correlation(a, b);
    }

    /// <summary>
    /// Compound simple returns on a common ordered calendar. Drawdown is a positive loss fraction.
    /// Requiring equal dates prevents silently dropping a loss from either compounded path.
    /// </summary>
    public PerformanceComparison CompareWith(ReturnSeries benchmark, int periodsPerYear = 252, double annualHurdle = 0)
    {
        var series = new PerformanceSeries(periodsPerYear, annualHurdle);
        foreach (var (point, other) in MatchedPeriods(benchmark))
            series.Add(point.Value, other);
        var s = series.Snapshot();
        return new(s.Count, s.ArithmeticMean, s.GeometricMean, s.CumulativeReturn, s.Cagr, s.AnnualVolatility,
            s.Sharpe, s.Sortino, s.DownsideDeviation, s.Omega, s.MaxDrawdown, s.LongestUnderwaterPeriods,
            s.RecoveryPeriods, s.UlcerIndex, s.Calmar, s.BenchmarkReturn, s.ActiveReturn, s.AnnualTrackingError,
            s.InformationRatio, s.Beta, s.AnnualAlpha, s.Correlation);
    }

    /// <summary>Trailing compounded returns and correlation for every complete matched window.</summary>
    public IReadOnlyList<RollingComparisonPoint> RollingComparison(ReturnSeries benchmark, int window)
    {
        if (window < 1 || window > Count)
            throw new ArgumentOutOfRangeException(nameof(window));
        var rolling = new RollingPerformance(window);
        var results = new List<RollingComparisonPoint>(Count - window + 1);
        foreach (var (point, other) in MatchedPeriods(benchmark))
        {
            if (rolling.Add(point.Value, other) is { } value)
                results.Add(new(point.Date, value.CumulativeReturn, value.BenchmarkReturn, value.Correlation));
        }
        return results;
    }

    private IEnumerable<(ReturnPoint Point, double Other)> MatchedPeriods(ReturnSeries benchmark)
    {
        ArgumentNullException.ThrowIfNull(benchmark);
        if (Kind != ReturnKind.Arithmetic || benchmark.Kind != ReturnKind.Arithmetic || Count != benchmark.Count)
            throw new ArgumentException("Use equally sized arithmetic return series.", nameof(benchmark));
        for (var i = 0; i < Count; i++)
        {
            if (Points[i].Date != benchmark.Points[i].Date || (i > 0 && Points[i].Date <= Points[i - 1].Date))
                throw new ArgumentException("Expected identical, strictly increasing period dates.", nameof(benchmark));
            yield return (Points[i], benchmark.Points[i].Value);
        }
    }

    /// <summary>Sample skewness.</summary>
    public double Skewness() => StatisticsEngine.Skewness(Values);

    /// <summary>Excess kurtosis (normal = 0).</summary>
    public double Kurtosis() => StatisticsEngine.Kurtosis(Values);

    /// <summary>Rolling arithmetic mean over <paramref name="window"/> periods.</summary>
    public ReturnSeries RollingMean(int window)
    {
        var result = StatisticsEngine.RollingMean(Values, window);
        return new ReturnSeries(Symbol, ReturnKind.RollingStat, Points.Select((p, i) => new ReturnPoint(p.Date, result[i])).ToList());
    }

    /// <summary>Rolling sample standard deviation over <paramref name="window"/> periods.</summary>
    public ReturnSeries RollingSd(int window)
    {
        var result = StatisticsEngine.RollingSd(Values, window);
        return new ReturnSeries(Symbol, ReturnKind.RollingStat, Points.Select((p, i) => new ReturnPoint(p.Date, result[i])).ToList());
    }

    /// <summary>Cumulative return series (compounded).</summary>
    public ReturnSeries Cumulative()
    {
        double running = 1.0;
        var pts = Points.Select(p => { running *= (1.0 + p.Value); return new ReturnPoint(p.Date, running - 1.0); }).ToList();
        return new ReturnSeries(Symbol, ReturnKind.Cumulative, pts);
    }

    // ── Plot terminals ──────────────────────────────────────────────────────

    /// <summary>Enqueues a line chart of this return series to the results panel.</summary>
    public void Plot(string? title = null) =>
        EnqueuePlot(new Plotting.PlotRequest(
            title ?? $"{Symbol} Returns",
            Plotting.PlotType.Line,
            Series: [.. Points.Select(p => (p.Date, p.Value))]));

    /// <summary>Enqueues a cumulative return chart.</summary>
    public void PlotCumulative(string? title = null)
    {
        var cum = Cumulative();
        EnqueuePlot(new Plotting.PlotRequest(
            title ?? $"{Symbol} Cumulative Return",
            Plotting.PlotType.CumulativeReturn,
            Series: [.. cum.Points.Select(p => (p.Date, p.Value))]));
    }

    /// <summary>Enqueues an underwater (drawdown) chart.</summary>
    public void PlotDrawdown(string? title = null)
    {
        var dd = DrawdownSeries();
        EnqueuePlot(new Plotting.PlotRequest(
            title ?? $"{Symbol} Drawdown",
            Plotting.PlotType.Drawdown,
            Series: [.. dd.Select(p => (p.Date, p.Value))]));
    }

    private void EnqueuePlot(Plotting.PlotRequest request) =>
        ScriptContext.PlotQueue?.Enqueue(request);
}
