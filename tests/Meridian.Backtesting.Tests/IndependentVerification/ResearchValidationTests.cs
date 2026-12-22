using FluentAssertions;
using FsCheck.Xunit;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.FSharp.Trading;

namespace Meridian.Backtesting.Tests.IndependentVerification;

public sealed class ResearchValidationTests
{
    // Independent inverse-normal values from Python statistics.NormalDist.inv_cdf.
    [Theory]
    [InlineData(double.Epsilon, -38.46740561714434)]
    [InlineData(1e-200, -30.205594179579634)]
    [InlineData(1e-20, -9.262340089798405)]
    [InlineData(1.279812543885835e-12, -7)]
    [InlineData(0.999999999999999, 7.941444487415977)]
    public void Quantiles_keep_distinct_small_probabilities_in_both_tails(double probability, double expected)
    {
        var quantile = SelectionBiasStatistics.NormalQuantile(probability);
        quantile.Should().BeApproximately(expected, 1e-13);
        var tail = Math.Min(probability, 1 - probability);
        (SelectionBiasStatistics.NormalCdf(-Math.Abs(quantile)) / tail).Should().BeApproximately(1, 1e-12);
    }

    [Fact]
    public void Bootstrap_mean_matches_enumerable_two_observation_distribution_and_does_not_modify_input()
    {
        double[] returns = [-1, 1];
        var result = SelectionBiasStatistics.BootstrapMean(returns, 0.95, 1000);
        result.Mean.Should().Be(0);
        result.Lower.Should().Be(-1);
        result.Upper.Should().Be(1);
        result.TwoSidedPValue.Should().Be(1);
        returns.Should().Equal(-1, 1);
    }

    [Fact]
    public void Seeded_moving_blocks_preserve_pairs_and_refuse_incomplete_series()
    {
        double[] alternating = [-2, 2, -2, 2, -2, 2];
        var paired = SelectionBiasStatistics.BootstrapMean(alternating, blockLength: 2);
        paired.Lower.Should().Be(0);
        paired.Upper.Should().Be(0);
        var independent = SelectionBiasStatistics.BootstrapMean(alternating);
        independent.Upper.Should().BePositive();
        independent.Should().Be(SelectionBiasStatistics.BootstrapMean(alternating));
        var gain = SelectionBiasStatistics.BootstrapMean([1.0, 1.0, 1.0], replications: 999);
        gain.TwoSidedPValue.Should().BeApproximately(0.001, 1e-12);
        Assert.Throws<ArgumentException>(() => SelectionBiasStatistics.BootstrapMean([double.NaN, 1]));
        Assert.Throws<ArgumentException>(() => SelectionBiasStatistics.BootstrapMean(alternating, blockLength: 6));
        Assert.Throws<OperationCanceledException>(() =>
            SelectionBiasStatistics.BootstrapMean(alternating, ct: new CancellationToken(true)));
    }

    [Fact]
    public void Invalid_inputs_do_not_poison_incremental_returns()
    {
        var moments = new ReturnMoments();
        moments.Add(0.25);
        Assert.Throws<ArgumentException>(() => moments.Add(double.PositiveInfinity));
        Assert.Throws<ArgumentException>(() => moments.Add(double.NaN));
        Assert.Throws<ArgumentException>(() => moments.AnnualizedRatios(0, true));
        moments.Add(-0.25);
        moments.Count.Should().Be(2);
        moments.Mean.Should().Be(0);
        moments.SampleDeviation.Should().BeApproximately(Math.Sqrt(0.125), 1e-14);
        Assert.Throws<ArgumentException>(() => new OutOfSampleSeries(double.NaN));
    }

    [Fact]
    public void Testing_rejects_leakage_repeated_dates_and_overlapping_windows()
    {
        var series = new OutOfSampleSeries(0);
        var start = new DateOnly(2024, 1, 1);
        Assert.Throws<ArgumentException>(() => series.BeginWindow(start, start.AddDays(4), start.AddDays(4), start.AddDays(6)));
        series.BeginWindow(start, start.AddDays(4), start.AddDays(5), start.AddDays(8));
        Assert.Throws<ArgumentException>(() => series.Add(start, 1));
        series.Add(start.AddDays(5), -0.1);
        Assert.Throws<ArgumentException>(() => series.Add(start.AddDays(5), 1));
        Assert.Throws<ArgumentException>(() => series.Add(start.AddDays(9), 1));
        Assert.Throws<ArgumentException>(() => series.BeginWindow(start, start.AddDays(6), start.AddDays(7), start.AddDays(10)));
        series.Count.Should().Be(1);
        series.TotalReturn.Should().BeApproximately(-0.1, 1e-12);
    }

    [Fact]
    public void Stitching_rejects_insolvent_windows_and_zero_wealth_cannot_recover_without_capital()
    {
        var series = new OutOfSampleSeries(0);
        var day = new DateOnly(2025, 1, 2);
        series.BeginWindow(day.AddDays(-1), day.AddDays(-1), day, day);
        Assert.Throws<ArgumentException>(() => series.Add(day, -2.5));
        series.Count.Should().Be(0);
        series.Add(day, -1);
        series.BeginWindow(day, day, day.AddDays(1), day.AddDays(1));
        Assert.Throws<ArgumentException>(() => series.Add(day.AddDays(1), -2.5));
        series.Add(day.AddDays(1), 1);
        series.TotalReturn.Should().Be(-1);
        series.MaxDrawdown.Should().Be(1);
    }

    [Property(MaxTest = 1000, Replay = "20261221,401")]
    public void Training_choice_matches_a_full_stable_ranking_with_missing_values_and_ties(int seed)
    {
        var random = new Random(seed);
        var grid = Enumerable.Range(0, 15)
            .Select(i => (Index: i, Score: i % 4 == 0 ? double.NaN : random.Next(-4, 5)))
            .OrderBy(_ => random.Next()).ToArray();
        var best = grid.Where(x => !double.IsNaN(x.Score)).OrderByDescending(x => x.Score).ThenBy(x => x.Index).First();
        var selection = new TrainingSelection();
        int selected = -1;
        foreach (var row in grid)
        {
            if (selection.Consider(row.Score, row.Index, "trial"))
                selected = row.Index;
        }
        selected.Should().Be(best.Index);
        selection.Objective.Should().Be(best.Score);
    }
}
