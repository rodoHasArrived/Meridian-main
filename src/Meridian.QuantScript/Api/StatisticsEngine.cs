namespace Meridian.QuantScript.Api;

/// <summary>
/// Pure math utilities for return series statistics. No I/O, no DI.
/// </summary>
internal static class StatisticsEngine
{
    private const int TradingDaysPerYear = 252;

    internal static double Sharpe(IReadOnlyList<double> dailyReturns, double annualRfr)
    {
        if (dailyReturns.Count == 0)
            return 0;
        var dailyRfr = annualRfr / TradingDaysPerYear;
        var excess = dailyReturns.Select(r => r - dailyRfr).ToList();
        var mean = excess.Average();
        var vol = StdDev(excess);
        return vol == 0 ? 0 : mean * Math.Sqrt(TradingDaysPerYear) / vol;
    }

    internal static double Sortino(IReadOnlyList<double> dailyReturns, double annualRfr)
    {
        if (dailyReturns.Count == 0)
            return 0;
        var dailyRfr = annualRfr / TradingDaysPerYear;
        var excess = dailyReturns.Select(r => r - dailyRfr).ToList();
        var mean = excess.Average();
        var downside = excess.Where(r => r < 0).ToList();
        if (downside.Count == 0)
            return double.PositiveInfinity;
        var downsideDev = Math.Sqrt(downside.Select(r => r * r).Average());
        return downsideDev == 0 ? 0 : mean * Math.Sqrt(TradingDaysPerYear) / downsideDev;
    }

    internal static double AnnualizedVolatility(IReadOnlyList<double> dailyReturns)
    {
        if (dailyReturns.Count < 2)
            return 0;
        return StdDev(dailyReturns) * Math.Sqrt(TradingDaysPerYear);
    }

    internal static double MaxDrawdown(IReadOnlyList<double> dailyReturns)
    {
        if (dailyReturns.Count == 0)
            return 0;
        var dd = DrawdownSeries(dailyReturns);
        return dd.Count == 0 ? 0 : dd.Min();
    }

    internal static IReadOnlyList<double> DrawdownSeries(IReadOnlyList<double> dailyReturns)
    {
        var result = new double[dailyReturns.Count];
        double peak = 1.0;
        double cumulative = 1.0;
        for (var i = 0; i < dailyReturns.Count; i++)
        {
            cumulative *= (1.0 + dailyReturns[i]);
            if (cumulative > peak)
                peak = cumulative;
            result[i] = peak == 0 ? 0 : (cumulative - peak) / peak;
        }
        return result;
    }

    internal static double Beta(IReadOnlyList<double> returns, IReadOnlyList<double> benchmarkReturns)
    {
        if (returns.Count < 2)
            return 0;
        var varBenchmark = Variance(benchmarkReturns);
        if (varBenchmark == 0)
            return 0;
        return Covariance(returns, benchmarkReturns) / varBenchmark;
    }

    internal static double Alpha(IReadOnlyList<double> returns, IReadOnlyList<double> benchmarkReturns, double annualRfr)
    {
        if (returns.Count == 0)
            return 0;
        var dailyRfr = annualRfr / TradingDaysPerYear;
        var beta = Beta(returns, benchmarkReturns);
        var meanReturn = returns.Average() - dailyRfr;
        var meanBenchmark = benchmarkReturns.Average() - dailyRfr;
        return (meanReturn - beta * meanBenchmark) * TradingDaysPerYear;
    }

    internal static double Correlation(IReadOnlyList<double> a, IReadOnlyList<double> b)
    {
        if (a.Count < 2)
            return 0;
        var stdA = StdDev(a);
        var stdB = StdDev(b);
        if (stdA == 0 || stdB == 0)
            return 0;
        return Covariance(a, b) / (stdA * stdB);
    }

    internal static double Skewness(IReadOnlyList<double> values)
    {
        double n = values.Count;
        if (n < 3)
            return 0;

        var (m2, m3, _) = CentralSums(values);
        return m2 == 0 ? 0 : n * Math.Sqrt(n - 1) / (n - 2) * (m3 / (m2 * Math.Sqrt(m2)));
    }

    internal static double Kurtosis(IReadOnlyList<double> values)
    {
        double n = values.Count;
        if (n < 4)
            return 0;

        var (m2, _, m4) = CentralSums(values);
        if (m2 == 0)
            return 0;

        var excess = n * m4 / (m2 * m2) - 3;
        return (n - 1) / ((n - 2) * (n - 3)) * ((n + 1) * excess + 6);
    }

    // Standardized moments are invariant to translation and positive scaling.
    // Center relative to an observed value and scale before taking powers.
    private static (double M2, double M3, double M4) CentralSums(IReadOnlyList<double> values)
    {
        var origin = values[0];
        var scale = 0.0;
        foreach (var value in values)
            scale = Math.Max(scale, Math.Abs(value - origin));
        if (scale == 0)
            return default;

        if (double.IsInfinity(scale))
        {
            origin = 0;
            scale = double.MaxValue;
        }

        double sum = 0;
        foreach (var value in values)
            sum += (value - origin) / scale;
        var mean = sum / values.Count;
        double m2 = 0, m3 = 0, m4 = 0;
        foreach (var value in values)
        {
            var deviation = (value - origin) / scale - mean;
            var square = deviation * deviation;
            m2 += square;
            m3 += square * deviation;
            m4 += square * square;
        }

        return (m2, m3, m4);
    }

    internal static IReadOnlyList<double> RollingMean(IReadOnlyList<double> values, int window)
    {
        var result = new double[values.Count];
        for (var i = 0; i < values.Count; i++)
        {
            if (i < window - 1)
            { result[i] = double.NaN; continue; }
            result[i] = values.Skip(i - window + 1).Take(window).Average();
        }
        return result;
    }

    internal static IReadOnlyList<double> RollingSd(IReadOnlyList<double> values, int window)
    {
        var result = new double[values.Count];
        for (var i = 0; i < values.Count; i++)
        {
            if (i < window - 1)
            { result[i] = double.NaN; continue; }
            result[i] = StdDev(values.Skip(i - window + 1).Take(window).ToList());
        }
        return result;
    }

    internal static double[,] CorrelationMatrix(IReadOnlyList<IReadOnlyList<double>> returnStreams)
    {
        var matrix = CovarianceMatrix(returnStreams);
        var n = returnStreams.Count;
        var sd = Enumerable.Range(0, n).Select(i => Math.Sqrt(matrix[i, i])).ToArray();
        if (sd.Any(x => x == 0))
            throw new InvalidOperationException("Correlation is undefined for constant returns.");
        for (var i = 0; i < n; i++)
        {
            matrix[i, i] = 1;
            for (var j = i + 1; j < n; j++)
                matrix[i, j] = matrix[j, i] = Math.Clamp(matrix[i, j] / (sd[i] * sd[j]), -1, 1);
        }
        return matrix;
    }

    internal static double[,] CovarianceMatrix(IReadOnlyList<IReadOnlyList<double>> returnStreams)
    {
        var n = returnStreams.Count;
        if (n == 0 || returnStreams[0].Count < 2 || returnStreams.Any(r => r.Count != returnStreams[0].Count))
            throw new InvalidOperationException("Sample covariance requires at least two common return intervals.");

        // One centered observation matrix, one triangle of its Gram matrix.
        var count = returnStreams[0].Count;
        var centered = returnStreams.Select(r =>
        {
            var offset = r.Average(x => x - r[0]);
            return r.Select(x => (x - r[0]) - offset).ToArray();
        }).ToArray();
        var matrix = new double[n, n];
        for (var i = 0; i < n; i++)
        {
            for (var j = i; j < n; j++)
            {
                double sum = 0;
                for (var t = 0; t < count; t++)
                    sum += centered[i][t] * centered[j][t];
                matrix[i, j] = matrix[j, i] = sum / (count - 1);
            }
        }
        return matrix;
    }

    /// <summary>Aligns two series by DateOnly, returns matched pairs.</summary>
    internal static (IReadOnlyList<double> a, IReadOnlyList<double> b) AlignByDate(ReturnSeries a, ReturnSeries b)
    {
        var dictA = a.Points.ToDictionary(p => p.Date, p => p.Value);
        var dictB = b.Points.ToDictionary(p => p.Date, p => p.Value);
        var dates = dictA.Keys.Intersect(dictB.Keys).OrderBy(d => d).ToList();
        return ([.. dates.Select(d => dictA[d])], [.. dates.Select(d => dictB[d])]);
    }

    private static double StdDev(IEnumerable<double> values)
    {
        var list = values.ToList();
        if (list.Count < 2)
            return 0;
        var mean = list.Average();
        return Math.Sqrt(list.Sum(v => (v - mean) * (v - mean)) / (list.Count - 1));
    }

    private static double Variance(IReadOnlyList<double> values)
    {
        if (values.Count < 2)
            return 0;
        var mean = values.Average();
        return values.Sum(v => (v - mean) * (v - mean)) / (values.Count - 1);
    }

    private static double Covariance(IReadOnlyList<double> a, IReadOnlyList<double> b)
    {
        if (a.Count < 2 || b.Count < 2)
            return 0;
        var n = Math.Min(a.Count, b.Count);
        var meanA = a.Take(n).Average();
        var meanB = b.Take(n).Average();
        return Enumerable.Range(0, n).Sum(i => (a[i] - meanA) * (b[i] - meanB)) / (n - 1);
    }
}
