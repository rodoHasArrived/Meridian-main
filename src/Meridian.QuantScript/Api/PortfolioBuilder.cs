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
    /// Minimum-variance portfolio on the efficient frontier meeting the specified return target,
    /// subject to per-asset weight bounds.
    /// <para>
    /// Uses projected gradient descent with an augmented Lagrangian penalty for the return
    /// constraint. All arithmetic is pure .NET — no external optimisation library is required.
    /// Falls back to equal-weight when the input has fewer than two assets or degenerate
    /// (zero-variance) return streams.
    /// </para>
    /// <para>
    /// This approximate solver never reports infeasibility. Prefer <see cref="MinimumVariance"/>,
    /// which solves the same problem exactly with HiGHS and verifies every constraint.
    /// </para>
    /// </summary>
    public static PortfolioResult EfficientFrontier(
        EfficientFrontierConstraints constraints, params PriceSeries[] series)
    {
        ArgumentNullException.ThrowIfNull(constraints);
        ArgumentNullException.ThrowIfNull(series);
        if (series.Length == 0)
            throw new ArgumentException("At least one series is required", nameof(series));

        if (series.Length == 1)
            return new PortfolioResult(new Dictionary<string, double> { [series[0].Symbol] = 1.0 }, series);

        var returnStreams = PortfolioObservations.Align(series).Streams;
        var mu = returnStreams.Select(static r => r.Length > 0 ? r.Average() : 0.0).ToArray();
        var sigma = StatisticsEngine.CovarianceMatrix(returnStreams);

        // Degenerate covariance — fall back to equal weight.
        var sigmaTrace = 0.0;
        for (var i = 0; i < series.Length; i++)
            sigmaTrace += sigma[i, i];
        if (sigmaTrace < 1e-14)
            return EqualWeight(series);

        var minW = constraints.MinWeight ?? 0.0;
        var maxW = constraints.MaxWeight ?? 1.0;

        var rawWeights = MvOptimizer.Optimize(mu, sigma, constraints.TargetReturn, minW, maxW);

        var weights = series
            .Zip(rawWeights, static (s, w) => (s.Symbol, w))
            .ToDictionary(static t => t.Symbol, static t => t.w);

        return new PortfolioResult(weights, series);
    }
}

/// <summary>
/// Internal mean-variance portfolio optimiser.
/// Minimises portfolio variance subject to:
///   · sum(w) = 1
///   · minWeight ≤ w_i ≤ maxWeight
///   · μ'w ≥ targetReturn  (enforced via augmented Lagrangian)
/// Uses projected gradient descent; all operations are O(n²) per iteration.
/// </summary>
internal static class MvOptimizer
{
    private const int MaxIterations = 1000;
    private const double Tolerance = 1e-9;

    internal static double[] Optimize(
        double[] mu,
        double[,] sigma,
        double targetReturn,
        double minWeight,
        double maxWeight)
    {
        var n = mu.Length;
        if (n == 0)
            return [];
        if (n == 1)
            return [1.0];

        // Step size: proportional to the inverse of the operator norm (estimated by trace / n).
        var sigmaTrace = 0.0;
        for (var i = 0; i < n; i++)
            sigmaTrace += sigma[i, i];
        // Step size: 1/(2·L) where L ≈ trace(Σ) is an upper bound on the Lipschitz
        // constant of ∇f = Σw.  The factor of 2 provides a safety margin for convergence.
        var step = sigmaTrace > 0 ? 1.0 / (2.0 * sigmaTrace) : 0.01;

        var w = InitializeFeasible(n, minWeight, maxWeight);

        // Dual variable for the soft return constraint:  λ ≥ 0, active when μ'w < targetReturn.
        var lambda = 0.0;
        // rho is the augmented Lagrangian penalty weight.  A value of 50 is empirically
        // effective for typical daily return magnitudes in [-0.05, 0.05]; increase if
        // the return constraint is repeatedly violated at convergence.
        const double rho = 50.0;

        for (var iter = 0; iter < MaxIterations; iter++)
        {
            // Gradient of 0.5·w'Σw = Σw.
            var grad = MatVec(sigma, w);

            // Augmented Lagrangian gradient contribution for the return constraint.
            var portReturn = Dot(mu, w);
            var violation = targetReturn - portReturn;
            var penaltyMult = lambda + rho * Math.Max(0.0, violation);
            if (penaltyMult > 0.0)
                for (var i = 0; i < n; i++)
                    grad[i] -= penaltyMult * mu[i];

            // Projected gradient step onto the budget + box feasible set.
            var wNew = ProjectBudgetBox(Axpy(-step, grad, w), minWeight, maxWeight);

            // Dual variable update.
            lambda = Math.Max(0.0, lambda + rho * violation);

            if (Dist(wNew, w) < Tolerance)
            {
                w = wNew;
                break;
            }

            w = wNew;
        }

        return w;
    }

    /// <summary>
    /// Projects <paramref name="v"/> onto {w : sum(w)=1, lb ≤ w_i ≤ ub} using binary search on
    /// the Lagrange multiplier θ such that Σ clip(v_i − θ, lb, ub) = 1.
    /// </summary>
    private static double[] ProjectBudgetBox(double[] v, double lb, double ub)
    {
        var n = v.Length;
        if (n == 0)
            return v;

        var totalMin = lb * n;
        var totalMax = ub * n;

        // Constraints are infeasible — return equal weight as a safe fallback.
        if (totalMin > 1.0 + 1e-10 || totalMax < 1.0 - 1e-10)
            return Enumerable.Repeat(1.0 / n, n).ToArray();

        // Binary search: find θ so that sum(clip(v_i − θ, lb, ub)) = 1.
        var lo = double.MaxValue;
        var hi = double.MinValue;
        for (var i = 0; i < n; i++)
        {
            if (v[i] - ub < lo)
                lo = v[i] - ub;
            if (v[i] - lb > hi)
                hi = v[i] - lb;
        }

        for (var k = 0; k < 200; k++)
        {
            var mid = (lo + hi) * 0.5;
            var s = 0.0;
            for (var i = 0; i < n; i++)
                s += Math.Clamp(v[i] - mid, lb, ub);
            if (s > 1.0)
                lo = mid;
            else
                hi = mid;
        }

        var theta = (lo + hi) * 0.5;
        var result = new double[n];
        for (var i = 0; i < n; i++)
            result[i] = Math.Clamp(v[i] - theta, lb, ub);
        return result;
    }

    private static double[] InitializeFeasible(int n, double lb, double ub)
    {
        // Equal weight, projected onto the feasible box+budget set.
        var w = new double[n];
        var eq = 1.0 / n;
        for (var i = 0; i < n; i++)
            w[i] = Math.Clamp(eq, lb, ub);
        return ProjectBudgetBox(w, lb, ub);
    }

    private static double[] MatVec(double[,] a, double[] x)
    {
        var n = x.Length;
        var result = new double[n];
        for (var i = 0; i < n; i++)
            for (var j = 0; j < n; j++)
                result[i] += a[i, j] * x[j];
        return result;
    }

    /// <summary>Returns alpha*x + y (BLAS Axpy).</summary>
    private static double[] Axpy(double alpha, double[] x, double[] y)
    {
        var n = x.Length;
        var result = new double[n];
        for (var i = 0; i < n; i++)
            result[i] = alpha * x[i] + y[i];
        return result;
    }

    private static double Dot(double[] a, double[] b)
    {
        var s = 0.0;
        for (var i = 0; i < Math.Min(a.Length, b.Length); i++)
            s += a[i] * b[i];
        return s;
    }

    private static double Dist(double[] a, double[] b)
    {
        var s = 0.0;
        for (var i = 0; i < a.Length; i++)
        {
            var d = a[i] - b[i];
            s += d * d;
        }
        return Math.Sqrt(s);
    }
}
