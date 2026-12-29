using Meridian.QuantScript.Plotting;

namespace Meridian.QuantScript.Api;

/// <summary>
/// Result of a portfolio construction operation.
/// Holds constituent weights and exposes return/risk analytics.
/// </summary>
public sealed class PortfolioResult
{
    private readonly IReadOnlyList<PriceSeries> _series;

    public IReadOnlyDictionary<string, double> Weights { get; }
    public IReadOnlyList<string> Symbols { get; }

    internal PortfolioResult(
        IReadOnlyDictionary<string, double> weights,
        IReadOnlyList<PriceSeries> series)
    {
        var symbols = series.Select(s => s.Symbol).ToArray();
        if (symbols.Length == 0 || symbols.Distinct().Count() != symbols.Length ||
            symbols.Length != weights.Count || symbols.Any(s => !weights.TryGetValue(s, out var w) || !double.IsFinite(w)))
            throw new ArgumentException("Each security must have exactly one finite weight.", nameof(weights));

        Symbols = Array.AsReadOnly(symbols);
        Weights = symbols.ToDictionary(s => s, s => weights[s]).AsReadOnly();
        _series = series.ToArray();
        _observations = new(() => PortfolioObservations.Align(_series));
    }

    private readonly Lazy<PortfolioObservations> _observations;

    public PortfolioCoverage Coverage => _observations.Value.Coverage;

    /// <summary>Weighted returns only for complete common intervals. Missing prices are never zero returns.</summary>
    public ReturnSeries Returns() => CalculateReturns(out _);

    private ReturnSeries CalculateReturns(out double maxGross)
    {
        maxGross = 0;
        var sample = _observations.Value;
        var points = new ReturnPoint[sample.Ends.Length];
        for (var t = 0; t < points.Length; t++)
        {
            double value = 0, gross = 0;
            for (var i = 0; i < Symbols.Count; i++)
            {
                var contribution = Weights[Symbols[i]] * sample.Streams[i][t];
                value += contribution;
                gross += Math.Abs(contribution);
            }
            maxGross = Math.Max(maxGross, gross);
            points[t] = new ReturnPoint(sample.Ends[t], value);
        }
        return new ReturnSeries("Portfolio", ReturnKind.Arithmetic, points);
    }

    /// <summary>In Symbols order. Requires two common returns and nonconstant returns for each security.</summary>
    public double[,] CorrelationMatrix() => StatisticsEngine.CorrelationMatrix(_observations.Value.Streams);

    /// <summary>In Symbols order. Requires two common returns.</summary>
    public double[,] CovarianceMatrix() => StatisticsEngine.CovarianceMatrix(_observations.Value.Streams);

    /// <summary>Requires variation distinguishable from rounding on the common portfolio intervals.</summary>
    public double SharpeRatio(double riskFreeRate = 0.04)
    {
        var returns = CalculateReturns(out var maxGross);
        var volatility = returns.AnnualizedVolatility();
        // Bound rounding in both endpoints of the observed range, allowing for
        // conversion, multiplication and one addition per security. Scale by
        // gross contributions so offsetting positions cannot hide the error.
        var tolerance = 2 * (Symbols.Count + 4d) * Math.ScaleB(maxGross, -52);
        if (volatility == 0 || !double.IsFinite(volatility) ||
            returns.Points.Max(p => p.Value) - returns.Points.Min(p => p.Value) <= tolerance)
            throw new InvalidOperationException("Portfolio Sharpe requires at least two common returns with measurable variation.");
        return (returns.Points.Average(p => p.Value) * StatisticsEngine.TradingDaysPerYear - riskFreeRate) / volatility;
    }

    public IReadOnlyList<ReturnPoint> Drawdowns() =>
        Coverage.HasInternalGaps
            ? throw new InvalidOperationException("Drawdowns require a continuous sequence of common return intervals.")
            : Returns().DrawdownSeries();

    /// <summary>Enqueues a correlation heatmap chart.</summary>
    public void PlotHeatmap(string? title = null)
    {
        var matrix = CorrelationMatrix();
        var n = Symbols.Count;
        var data = new double[n][];
        for (var i = 0; i < n; i++)
        {
            data[i] = new double[n];
            for (var j = 0; j < n; j++)
                data[i][j] = matrix[i, j];
        }
        ScriptContext.PlotQueue?.Enqueue(new PlotRequest(
            title ?? "Correlation Heatmap",
            PlotType.Heatmap,
            HeatmapData: data,
            HeatmapLabels: [.. Symbols]));
    }

    /// <summary>Enqueues a cumulative return overlay for all constituent series.</summary>
    public void PlotCumulative(string? title = null)
    {
        var multiSeries = _series
            .Select(s =>
            {
                var cum = s.CumulativeReturns();
                return (s.Symbol, (IReadOnlyList<(DateOnly, double)>)[.. cum.Points.Select(p => (p.Date, p.Value))]);
            })
            .ToList();

        ScriptContext.PlotQueue?.Enqueue(new PlotRequest(
            title ?? "Portfolio Cumulative Returns",
            PlotType.MultiLine,
            MultiSeries: multiSeries));
    }
}

/// <summary>
/// Factory for constructing portfolio weighting schemes.
/// </summary>
public static partial class PortfolioBuilder
{
    /// <summary>Equal-weight portfolio across all provided series.</summary>
    public static PortfolioResult EqualWeight(params PriceSeries[] series)
    {
        ArgumentNullException.ThrowIfNull(series);
        if (series.Length == 0)
            throw new ArgumentException("At least one series is required", nameof(series));
        var w = 1.0 / series.Length;
        var weights = series.ToDictionary(s => s.Symbol, _ => w);
        return new PortfolioResult(weights, series);
    }

    /// <summary>Custom weight portfolio. Weights must sum to ~1.0; keys are symbols.</summary>
    public static PortfolioResult CustomWeight(
        IReadOnlyDictionary<string, double> weights, params PriceSeries[] series)
    {
        ArgumentNullException.ThrowIfNull(weights);
        ArgumentNullException.ThrowIfNull(series);
        if (Math.Abs(weights.Values.Sum() - 1) > 1e-8)
            throw new ArgumentException("Portfolio weights must sum to one.", nameof(weights));
        return new PortfolioResult(weights, series);
    }

    /// <summary>
    /// Compatibility entry point for the verified, fully invested minimum-variance portfolio.
    /// Use <see cref="MinimumVariance"/> to inspect feasibility and diagnostics as a result.
    /// </summary>
    /// <exception cref="PortfolioOptimizationException">No verified portfolio is available.</exception>
    public static PortfolioResult EfficientFrontier(
        EfficientFrontierConstraints constraints, params PriceSeries[] series)
    {
        ArgumentNullException.ThrowIfNull(constraints);
        var report = MinimumVariance(new()
        {
            TargetReturn = double.IsNegativeInfinity(constraints.TargetReturn) ? null : constraints.TargetReturn,
            MinWeight = constraints.MinWeight ?? 0.0,
            MaxWeight = constraints.MaxWeight ?? 1.0
        }, series);
        return report.IsUsable ? report.Portfolio! : throw new PortfolioOptimizationException(report);
    }
}
