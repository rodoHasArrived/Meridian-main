namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>
/// Statistics that discount a backtest's Sharpe ratio for sample length, non-normal returns and
/// the number of alternatives it was chosen from, after Bailey and López de Prado, "The Deflated
/// Sharpe Ratio" (Journal of Portfolio Management, 2014).
/// </summary>
/// <remarks>
/// Everything here is arithmetic on a return series. A high probability says the observed Sharpe
/// ratio is unlikely to be a product of sampling noise and selection alone under the stated
/// assumptions; it says nothing about whether the strategy will make money later.
/// </remarks>
public static class SelectionBiasStatistics
{
    /// <summary>Weekday closes in a year, used to express a per-period Sharpe ratio per year.</summary>
    public const int PeriodsPerYear = 261;

    /// <summary>Fewest returns from which a probabilistic Sharpe ratio is reported.</summary>
    public const int MinimumObservations = 30;

    private const double EulerMascheroni = 0.5772156649015329;

    /// <summary>
    /// Simple returns between consecutive weekday closes of an equity series. Saturdays and
    /// Sundays are left out because the simulator carries equity across them unchanged, and
    /// counting those days as observations would overstate how much evidence the series holds.
    /// </summary>
    /// <returns>The returns, or an empty list when a close is not positive.</returns>
    public static IReadOnlyList<double> WeekdayReturns(IEnumerable<(DateOnly Date, decimal Equity)> equity)
    {
        ArgumentNullException.ThrowIfNull(equity);
        var closes = equity
            .Where(point => point.Date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            .OrderBy(point => point.Date)
            .Select(point => (double)point.Equity)
            .ToArray();
        if (closes.Length < 2 || closes.Any(close => !(close > 0d)))
            return [];

        var returns = new double[closes.Length - 1];
        for (var i = 1; i < closes.Length; i++)
            returns[i - 1] = closes[i] / closes[i - 1] - 1d;
        return returns;
    }

    /// <summary>
    /// Per-period Sharpe ratio (mean over sample standard deviation, no risk-free deduction) with
    /// the skewness and kurtosis its sampling error depends on.
    /// </summary>
    /// <returns>Null when there are fewer than two returns or they do not vary.</returns>
    public static StrategyBuilderReturnStatistics? Describe(IReadOnlyList<double> returns)
    {
        ArgumentNullException.ThrowIfNull(returns);
        var n = returns.Count;
        if (n < 2 || returns.Any(value => !double.IsFinite(value)))
            return null;

        var mean = returns.Average();
        double m2 = 0d, m3 = 0d, m4 = 0d;
        foreach (var value in returns)
        {
            var d = value - mean;
            m2 += d * d;
            m3 += d * d * d;
            m4 += d * d * d * d;
        }

        var sampleDeviation = Math.Sqrt(m2 / (n - 1));
        m2 /= n;
        if (!(sampleDeviation > 1e-12) || !(m2 > 0d))
            return null;

        var sharpe = mean / sampleDeviation;
        var skewness = m3 / n / Math.Pow(m2, 1.5);
        var kurtosis = m4 / n / (m2 * m2);
        return new StrategyBuilderReturnStatistics(
            n,
            sharpe,
            sharpe * Math.Sqrt(PeriodsPerYear),
            skewness,
            kurtosis,
            n >= MinimumObservations ? ProbabilisticSharpe(sharpe, 0d, n, skewness, kurtosis) : null);
    }

    /// <summary>
    /// Probability that the Sharpe ratio behind an observed one exceeds
    /// <paramref name="benchmarkSharpe"/>, allowing for the sample length and the returns' skewness
    /// and kurtosis. Both ratios are per period.
    /// </summary>
    /// <returns>Null when the estimate's variance is not positive, so no probability is defined.</returns>
    public static double? ProbabilisticSharpe(double sharpe, double benchmarkSharpe, int observations, double skewness, double kurtosis)
    {
        if (observations < 2)
            return null;
        var variance = 1d - skewness * sharpe + (kurtosis - 1d) / 4d * sharpe * sharpe;
        if (!(variance > 0d) || !double.IsFinite(variance))
            return null;
        return NormalCdf((sharpe - benchmarkSharpe) * Math.Sqrt(observations - 1) / Math.Sqrt(variance));
    }

    /// <summary>
    /// The highest per-period Sharpe ratio expected among <paramref name="trials"/> independent
    /// strategies that have no edge at all, when Sharpe ratios vary across trials with
    /// <paramref name="sharpeVariance"/>.
    /// </summary>
    /// <returns>Null for fewer than two trials or a variance that is not positive.</returns>
    public static double? ExpectedMaximumSharpe(int trials, double sharpeVariance)
    {
        if (trials < 2 || !(sharpeVariance > 0d) || !double.IsFinite(sharpeVariance))
            return null;
        return Math.Sqrt(sharpeVariance) *
            ((1d - EulerMascheroni) * NormalQuantile(1d - 1d / trials) +
             EulerMascheroni * NormalQuantile(1d - 1d / (trials * Math.E)));
    }

    /// <summary>Unbiased sample variance; null for fewer than two values.</summary>
    public static double? SampleVariance(IReadOnlyList<double> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count < 2)
            return null;
        var mean = values.Average();
        return values.Sum(value => (value - mean) * (value - mean)) / (values.Count - 1);
    }

    /// <summary>Most partitions a backtest-overfitting estimate splits the returns into.</summary>
    public const int MaximumOverfittingPartitions = 16;

    /// <summary>Fewest returns each partition of a backtest-overfitting estimate must hold.</summary>
    public const int MinimumReturnsPerPartition = 10;

    /// <summary>
    /// The largest even number of partitions, at most <see cref="MaximumOverfittingPartitions"/>,
    /// that leaves every partition at least <see cref="MinimumReturnsPerPartition"/> returns.
    /// </summary>
    /// <returns>Null when even four partitions would be too short.</returns>
    public static int? OverfittingPartitions(int observations)
    {
        for (var partitions = MaximumOverfittingPartitions; partitions >= 4; partitions -= 2)
        {
            if (observations / partitions >= MinimumReturnsPerPartition)
                return partitions;
        }

        return null;
    }

    /// <summary>
    /// Probability of backtest overfitting by combinatorially symmetric cross-validation, after
    /// Bailey, Borwein, López de Prado and Zhu, "The Probability of Backtest Overfitting"
    /// (Journal of Computational Finance, 2017).
    /// </summary>
    /// <param name="returns">
    /// One series per trial, all of the same length and measured over the same periods.
    /// </param>
    /// <param name="partitions">
    /// Even number of contiguous blocks the periods are cut into. When the length does not divide
    /// evenly, the earliest periods are left out so every block is the same size.
    /// </param>
    /// <remarks>
    /// Every way of choosing half the blocks is used once as the in-sample half, with the other
    /// half out of sample. The trial with the highest in-sample Sharpe ratio (the earliest on a
    /// tie) is located among all trials' out-of-sample Sharpe ratios by its relative rank
    /// <c>w = rank / (trials + 1)</c>, tied ranks being averaged, and the logit
    /// <c>ln(w / (1 - w))</c> is recorded. The probability is the share of splits whose logit is
    /// zero or below, that is, where the in-sample choice did no better than the median out of
    /// sample. A series that does not vary within a half has a Sharpe ratio of zero there.
    /// </remarks>
    /// <returns>Null for fewer than two trials, unequal lengths, an odd or too small partition count, or too few periods.</returns>
    public static BacktestOverfittingEstimate? ProbabilityOfBacktestOverfitting(IReadOnlyList<IReadOnlyList<double>> returns, int partitions)
    {
        ArgumentNullException.ThrowIfNull(returns);
        var trials = returns.Count;
        if (trials < 2 || partitions < 2 || partitions % 2 != 0 || partitions > MaximumOverfittingPartitions)
            return null;
        var length = returns[0].Count;
        if (returns.Any(series => series is null || series.Count != length || series.Any(value => !double.IsFinite(value))))
            return null;
        var blockSize = length / partitions;
        if (blockSize < 1)
            return null;
        var skip = length - blockSize * partitions;

        // Per block and trial: count is the block size, so only the sum and sum of squares are kept.
        var sums = new double[partitions, trials];
        var squares = new double[partitions, trials];
        for (var trial = 0; trial < trials; trial++)
        {
            var series = returns[trial];
            for (var block = 0; block < partitions; block++)
            {
                double sum = 0d, square = 0d;
                for (var i = skip + block * blockSize; i < skip + (block + 1) * blockSize; i++)
                {
                    sum += series[i];
                    square += series[i] * series[i];
                }

                sums[block, trial] = sum;
                squares[block, trial] = square;
            }
        }

        var half = partitions / 2;
        var halfLength = half * blockSize;
        var logits = new List<double>();
        var chosenInSample = new List<double>();
        var chosenOutOfSample = new List<double>();
        var inSample = new double[trials];
        var outOfSample = new double[trials];
        foreach (var training in Combinations(partitions, half))
        {
            var isTraining = new bool[partitions];
            foreach (var block in training)
                isTraining[block] = true;
            for (var trial = 0; trial < trials; trial++)
            {
                double inSum = 0d, inSquare = 0d, outSum = 0d, outSquare = 0d;
                for (var block = 0; block < partitions; block++)
                {
                    if (isTraining[block])
                    {
                        inSum += sums[block, trial];
                        inSquare += squares[block, trial];
                    }
                    else
                    {
                        outSum += sums[block, trial];
                        outSquare += squares[block, trial];
                    }
                }

                inSample[trial] = SharpeFromSums(inSum, inSquare, halfLength);
                outOfSample[trial] = SharpeFromSums(outSum, outSquare, halfLength);
            }

            var chosen = 0;
            for (var trial = 1; trial < trials; trial++)
            {
                if (inSample[trial] > inSample[chosen])
                    chosen = trial;
            }

            int below = 0, level = 0;
            for (var trial = 0; trial < trials; trial++)
            {
                if (outOfSample[trial] < outOfSample[chosen])
                    below++;
                else if (outOfSample[trial] == outOfSample[chosen])
                    level++;
            }

            var rank = below + (level + 1) / 2d;
            var relative = rank / (trials + 1d);
            logits.Add(Math.Log(relative / (1d - relative)));
            chosenInSample.Add(inSample[chosen]);
            chosenOutOfSample.Add(outOfSample[chosen]);
        }

        var ordered = logits.Order().ToArray();
        var middle = ordered.Length / 2;
        var median = ordered.Length % 2 == 1 ? ordered[middle] : 0.5 * (ordered[middle - 1] + ordered[middle]);
        return new BacktestOverfittingEstimate(
            trials,
            partitions,
            blockSize * partitions,
            skip,
            logits.Count,
            logits.Count(logit => logit <= 0d) / (double)logits.Count,
            chosenOutOfSample.Count(sharpe => sharpe < 0d) / (double)chosenOutOfSample.Count,
            median,
            chosenInSample.Average(),
            chosenOutOfSample.Average());
    }

    /// <summary>Per-period Sharpe ratio of <paramref name="count"/> values from their sum and sum of squares; zero when they do not vary.</summary>
    private static double SharpeFromSums(double sum, double square, int count)
    {
        if (count < 2)
            return 0d;
        var mean = sum / count;
        var variance = (square - sum * mean) / (count - 1);
        return variance > 1e-24 ? mean / Math.Sqrt(variance) : 0d;
    }

    /// <summary>Every choice of <paramref name="size"/> of the indices 0..<paramref name="count"/>-1, in lexicographic order.</summary>
    private static IEnumerable<int[]> Combinations(int count, int size)
    {
        var indices = Enumerable.Range(0, size).ToArray();
        while (true)
        {
            yield return (int[])indices.Clone();
            var position = size - 1;
            while (position >= 0 && indices[position] == count - size + position)
                position--;
            if (position < 0)
                yield break;
            indices[position]++;
            for (var next = position + 1; next < size; next++)
                indices[next] = indices[next - 1] + 1;
        }
    }

    /// <summary>Standard normal cumulative distribution.</summary>
    public static double NormalCdf(double x)
    {
        if (double.IsNaN(x))
            return double.NaN;
        var z = Math.Abs(x) / Math.Sqrt(2d);
        if (z > 6d)
            return x > 0d ? 1d : 0d;

        // erf(z) = 2/sqrt(pi) * exp(-z^2) * sum_{n>=0} 2^n z^(2n+1) / (1*3*...*(2n+1)): every
        // term is positive, so nothing cancels.
        var term = z;
        var sum = z;
        for (var n = 1; n < 500 && term > sum * 1e-17; n++)
        {
            term *= 2d * z * z / (2 * n + 1);
            sum += term;
        }

        var erf = 2d / Math.Sqrt(Math.PI) * Math.Exp(-z * z) * sum;
        return x >= 0d ? 0.5 * (1d + erf) : 0.5 * (1d - erf);
    }

    /// <summary>Inverse of <see cref="NormalCdf"/> for a probability strictly between 0 and 1.</summary>
    public static double NormalQuantile(double probability)
    {
        if (!(probability > 0d && probability < 1d))
            throw new ArgumentOutOfRangeException(nameof(probability), probability, "A probability strictly between 0 and 1 is required.");

        // The distribution is monotone, so bisection cannot fail; speed is irrelevant here.
        double low = -8.5, high = 8.5;
        for (var i = 0; i < 200 && high - low > 1e-14; i++)
        {
            var mid = 0.5 * (low + high);
            if (NormalCdf(mid) < probability)
                low = mid;
            else
                high = mid;
        }

        return 0.5 * (low + high);
    }
}
