using Meridian.FSharp.Pricing;
using Meridian.FSharp.Trading;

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
        if (ResearchStatistics.Describe(returns) is not { } statistics)
            return null;
        var sharpe = statistics.Sharpe;
        return new StrategyBuilderReturnStatistics(
            returns.Count, sharpe, sharpe * Math.Sqrt(PeriodsPerYear), statistics.Skewness, statistics.Kurtosis,
            returns.Count >= MinimumObservations
                ? ProbabilisticSharpe(sharpe, 0d, returns.Count, statistics.Skewness, statistics.Kurtosis) : null);
    }

    /// <summary>
    /// Percentile interval for the mean per-period return and a two-sided centered test of zero mean.
    /// Use contiguous circular blocks longer than one for serially dependent observations.
    /// </summary>
    public static MeanInference BootstrapMean(IReadOnlyList<double> returns, double confidence = 0.95,
        int replications = 2000, int blockLength = 1, int seed = 20261221, CancellationToken ct = default)
        => ResearchStatistics.BootstrapMean(returns, confidence, replications, blockLength, seed, ct);

    /// <summary>
    /// Probability that the Sharpe ratio behind an observed one exceeds
    /// <paramref name="benchmarkSharpe"/>, allowing for the sample length and the returns' skewness
    /// and kurtosis. Both ratios are per period.
    /// </summary>
    /// <returns>Null when the estimate's variance is not positive, so no probability is defined.</returns>
    public static double? ProbabilisticSharpe(double sharpe, double benchmarkSharpe, int observations, double skewness, double kurtosis)
        => ResearchStatistics.ProbabilisticSharpe(sharpe, benchmarkSharpe, observations, skewness, kurtosis);

    /// <summary>
    /// The highest per-period Sharpe ratio expected among <paramref name="trials"/> independent
    /// strategies that have no edge at all, when Sharpe ratios vary across trials with
    /// <paramref name="sharpeVariance"/>.
    /// </summary>
    /// <returns>Null for fewer than two trials or a variance that is not positive.</returns>
    public static double? ExpectedMaximumSharpe(int trials, double sharpeVariance)
        => ResearchStatistics.ExpectedMaximumSharpe(trials, sharpeVariance);

    /// <summary>Unbiased sample variance; null for fewer than two values.</summary>
    public static double? SampleVariance(IReadOnlyList<double> values)
        => ResearchStatistics.SampleVariance(values);

    /// <summary>Most partitions a backtest-overfitting estimate splits the returns into.</summary>
    public const int MaximumOverfittingPartitions = ResearchStatistics.MaxPartitions;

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
        if (ResearchStatistics.Overfitting(returns, partitions) is not { } estimate)
            return null;
        return new BacktestOverfittingEstimate(returns.Count, partitions, estimate.Used, estimate.Skipped,
            estimate.Splits, estimate.Probability, estimate.LossProbability, estimate.MedianLogit,
            estimate.TrainingSharpe, estimate.TestSharpe);
    }

    /// <summary>Standard normal cumulative distribution.</summary>
    public static double NormalCdf(double x)
        => Normal.Cdf(x);

    /// <summary>Inverse of <see cref="NormalCdf"/> for a probability strictly between 0 and 1.</summary>
    public static double NormalQuantile(double probability)
        => Normal.Quantile(probability);
}
