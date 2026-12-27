using FluentAssertions;
using Meridian.Backtesting.StrategyBuilder;
using Xunit;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// A sweep reports how far choosing the best of many runs could explain its Sharpe ratio, and how
/// the runs next to the best one scored. Expected figures come from the published example in
/// Bailey and López de Prado (2014) and from the same formulas evaluated outside this code base
/// with a reference normal distribution; none is produced by the code under test.
/// </summary>
public sealed class StrategyBuilderSelectionEvidenceTests
{
    [Theory]
    [InlineData(0d, 0.5)]
    [InlineData(1.96, 0.9750021048517796)]
    [InlineData(-1d, 0.15865525393145707)]
    [InlineData(-7d, 1.279812543885835e-12)]
    [InlineData(-9d, 0d)]
    public void NormalCdf_MatchesReferenceValues(double x, double expected) =>
        SelectionBiasStatistics.NormalCdf(x).Should().BeApproximately(expected, 1e-15);

    [Theory]
    [InlineData(0.975, 1.9599639845400536)]
    [InlineData(0.01, -2.3263478740408408)]
    [InlineData(0.5, 0d)]
    public void NormalQuantile_MatchesReferenceValues(double probability, double expected) =>
        SelectionBiasStatistics.NormalQuantile(probability).Should().BeApproximately(expected, 1e-9);

    [Fact]
    public void PublishedExample_ReproducesTheDeflatedSharpeRatio()
    {
        // The paper's worked example: the best of 100 trials has an annualized Sharpe ratio of
        // 2.5 over 1,250 daily returns with skewness -3 and kurtosis 10, and the trials'
        // annualized Sharpe ratios have a variance of 0.5.
        var threshold = SelectionBiasStatistics.ExpectedMaximumSharpe(100, 0.5 / 250d);
        var deflated = SelectionBiasStatistics.ProbabilisticSharpe(2.5 / Math.Sqrt(250d), threshold!.Value, 1250, -3d, 10d);

        threshold.Should().BeApproximately(0.1132, 5e-5);
        deflated.Should().BeApproximately(0.9004, 5e-5);
    }

    [Fact]
    public void WeekdayReturns_SkipTheWeekendTheSimulatorCarriesEquityAcross()
    {
        var friday = new DateOnly(2024, 3, 1);
        var returns = SelectionBiasStatistics.WeekdayReturns(
        [
            (friday, 100m), (friday.AddDays(1), 100m), (friday.AddDays(2), 100m), (friday.AddDays(3), 110m), (friday.AddDays(4), 99m)
        ]);

        returns.Should().HaveCount(2);
        returns[0].Should().BeApproximately(0.10, 1e-12);
        returns[1].Should().BeApproximately(-0.10, 1e-12);
    }

    [Fact]
    public void WeekdayReturns_AreEmptyWhenEquityIsNotPositive() =>
        SelectionBiasStatistics.WeekdayReturns([(new DateOnly(2024, 3, 4), 100m), (new DateOnly(2024, 3, 5), 0m)]).Should().BeEmpty();

    [Fact]
    public void Describe_ComputesSharpeSkewnessAndKurtosis()
    {
        // Mean 0.005; squared deviations sum to 5e-4, so the sample deviation is sqrt(5e-4 / 3).
        // The deviations are symmetric (skewness 0) and their fourth moment over the squared
        // second is 2.5625e-8 / 1.5625e-8 = 1.64.
        var statistics = SelectionBiasStatistics.Describe([0.01, -0.01, 0.02, 0.0])!;

        statistics.Observations.Should().Be(4);
        statistics.SharpePerPeriod.Should().BeApproximately(0.005 / Math.Sqrt(5e-4 / 3d), 1e-12);
        statistics.AnnualizedSharpe.Should().BeApproximately(statistics.SharpePerPeriod * Math.Sqrt(261d), 1e-12);
        statistics.Skewness.Should().BeApproximately(0d, 1e-9);
        statistics.Kurtosis.Should().BeApproximately(1.64, 1e-9);
        statistics.ProbabilisticSharpe.Should().BeNull("four returns are too few to state a probability");
    }

    [Fact]
    public void Describe_ReturnsNothingForReturnsThatDoNotVary()
    {
        SelectionBiasStatistics.Describe([0d, 0d, 0d]).Should().BeNull();
        SelectionBiasStatistics.Describe([0.01]).Should().BeNull();
    }

    [Fact]
    public void ProbabilisticSharpe_IsUndefinedWhenSkewnessMakesTheVarianceNegative() =>
        SelectionBiasStatistics.ProbabilisticSharpe(0.5, 0d, 100, 3d, 1d).Should().BeNull();

    [Fact]
    public void Selection_DiscountsTheBestRunForTheRunsItWasChosenFrom()
    {
        // Two runs: per-period Sharpe 0.10 over 250 normal-shaped returns, and a run that never
        // moved (counted as a Sharpe ratio of zero). Their variance is 0.005.
        var runs = new[] { Run(1, Statistics(0.10)), Run(2, statistics: null) };

        var evidence = StrategyBuilderResearchService.AssessSelection(runs, best: 0, priorTrials: 0);

        evidence.Status.Should().Be(StrategyBuilderSelectionStatus.Computed);
        evidence.Trials.Should().Be(2);
        evidence.SelectedRun.Should().Be(0);
        evidence.SharpeVarianceAcrossTrials.Should().BeApproximately(0.005, 1e-12);
        evidence.ExpectedMaximumSharpe.Should().BeApproximately(0.036752252849875655, 1e-9);
        evidence.ExpectedMaximumAnnualizedSharpe.Should().BeApproximately(0.036752252849875655 * Math.Sqrt(261d), 1e-8);
        evidence.DeflatedSharpe.Should().BeApproximately(0.8402648154459383, 1e-9);
        evidence.DeflatedSharpe.Should().BeLessThan(0.942261266719699, "allowing for a second run can only lower the probability measured against zero");
        evidence.Method.Should().NotBeEmpty();
    }

    [Fact]
    public void Selection_CountsEarlierRunsTheResearcherDeclares()
    {
        var runs = new[] { Run(1, Statistics(0.10)), Run(2, statistics: null) };

        var evidence = StrategyBuilderResearchService.AssessSelection(runs, best: 0, priorTrials: 98);

        evidence.Trials.Should().Be(2);
        evidence.PriorTrials.Should().Be(98);
        evidence.ExpectedMaximumSharpe.Should().BeApproximately(0.17894064662732076, 1e-9);
        evidence.DeflatedSharpe.Should().BeApproximately(0.10701503342172047, 1e-9);
    }

    [Fact]
    public void Selection_BestOfManyNoiseRunsLooksConvincingOnItsOwnButNotAfterTheDiscount()
    {
        // Fifty strategies whose daily returns are independent draws with zero mean: none has an
        // edge, yet the best of them is expected to look good by chance.
        var random = new Random(20241205);
        var runs = Enumerable.Range(0, 50)
            .Select(i => Run(i, SelectionBiasStatistics.Describe([.. Enumerable.Range(0, 500).Select(_ => Gaussian(random) * 0.01)])))
            .ToArray();
        var best = Enumerable.Range(0, runs.Length).MaxBy(i => runs[i].ReturnStatistics!.SharpePerPeriod);

        var evidence = StrategyBuilderResearchService.AssessSelection(runs, best, priorTrials: 0);

        evidence.Status.Should().Be(StrategyBuilderSelectionStatus.Computed);
        evidence.Selected!.ProbabilisticSharpe.Should().BeGreaterThan(0.95, "taken alone, the luckiest of fifty noise series passes a 95% test");
        evidence.DeflatedSharpe.Should().BeLessThan(0.95, "fifty tries explain a Sharpe ratio of that size");
        evidence.ExpectedMaximumSharpe.Should().BeGreaterThan(0d);
    }

    [Fact]
    public void Selection_ReportsASingleRunWithoutADiscount()
    {
        var evidence = StrategyBuilderResearchService.AssessSelection([Run(1, Statistics(0.10))], best: 0, priorTrials: 0);

        evidence.Status.Should().Be(StrategyBuilderSelectionStatus.SingleTrial);
        evidence.DeflatedSharpe.Should().BeNull();
        evidence.Selected!.SharpePerPeriod.Should().Be(0.10);
    }

    [Fact]
    public void Selection_DoesNotCountFailedRunsAsTrials()
    {
        var failed = new StrategyBuilderResearchRun(new Dictionary<string, double> { ["x"] = 3 }, Error: "No bars.");

        var evidence = StrategyBuilderResearchService.AssessSelection([Run(1, Statistics(0.10)), failed], best: 0, priorTrials: 0);

        evidence.Trials.Should().Be(1);
        evidence.Status.Should().Be(StrategyBuilderSelectionStatus.SingleTrial);
    }

    [Theory]
    [InlineData("short")]
    [InlineData("flat-best")]
    [InlineData("identical")]
    [InlineData("none")]
    [InlineData("prior-only")]
    public void Selection_SaysWhyNothingWasComputed(string scenario)
    {
        var (runs, best, prior, expected) = scenario switch
        {
            "short" => (new[] { Run(1, Statistics(0.10, observations: 20)), Run(2, Statistics(0.05)) }, (int?)0, 0, "at least 30"),
            "flat-best" => ([Run(1, statistics: null), Run(2, Statistics(0.05))], 0, 0, "do not vary"),
            "identical" => ([Run(1, Statistics(0.10)), Run(2, Statistics(0.10))], 0, 0, "same Sharpe ratio"),
            "none" => (new[] { new StrategyBuilderResearchRun(new Dictionary<string, double>(), Error: "No bars.") }, null, 0, "No run"),
            _ => ([Run(1, Statistics(0.10))], 0, 5, "one run")
        };

        var evidence = StrategyBuilderResearchService.AssessSelection(runs, best, prior);

        evidence.Status.Should().Be(StrategyBuilderSelectionStatus.NotComputable);
        evidence.Reason.Should().Contain(expected);
        evidence.DeflatedSharpe.Should().BeNull("a missing figure is not reported as zero");
        evidence.ExpectedMaximumSharpe.Should().BeNull();
    }

    [Fact]
    public void ReturnsAreMeasuredOverTheRulesOffBaselineSoABaseHoldingIsNotCreditedToTheRules()
    {
        // Monday to Thursday. The run gains 10%, 0%, 10%; the rules-off baseline gains 10%, 0%, 5%.
        // What the rules add is 0%, 0%, 5%: mean 1/60, sample deviation sqrt(1/1200).
        var monday = new DateOnly(2024, 3, 4);
        StrategyBuilderEquityPoint[] equity =
        [
            new(monday, 100m, 100m), new(monday.AddDays(1), 110m, 110m), new(monday.AddDays(2), 110m, 110m), new(monday.AddDays(3), 121m, 115.5m)
        ];

        var over = StrategyBuilderResearchService.DescribeReturns(equity)!;
        var total = StrategyBuilderResearchService.DescribeReturns([.. equity.Select(point => point with { BaselineEquity = null })])!;

        over.Basis.Should().Be(StrategyBuilderReturnBasis.OverBaseline);
        over.SharpePerPeriod.Should().BeApproximately(1d / 60d / Math.Sqrt(1d / 1200d), 1e-9);
        total.Basis.Should().Be(StrategyBuilderReturnBasis.Total);
        total.SharpePerPeriod.Should().BeApproximately(0.2 / 3d / Math.Sqrt(0.01 / 3d), 1e-9);
    }

    [Fact]
    public void ARunThatMatchesItsBaselineEveryDayHasNoSharpeRatioHoweverWellTheHoldingDid()
    {
        var monday = new DateOnly(2024, 3, 4);
        StrategyBuilderEquityPoint[] equity = [new(monday, 100m, 100m), new(monday.AddDays(1), 110m, 110m), new(monday.AddDays(2), 125m, 125m)];

        StrategyBuilderResearchService.DescribeReturns(equity).Should().BeNull("rules that never traded added nothing to measure");
    }

    [Fact]
    public void Stability_ListsTheRunsOneStepFromTheBestAlongEachParameter()
    {
        // A 3-by-2 grid with the best run in the middle of "window" and at the low "entry".
        var runs = new[]
        {
            Grid(10, 1, 40), Grid(10, 2, 5),
            Grid(20, 1, 100), Grid(20, 2, 80),
            Grid(30, 1, 25), Grid(30, 2, 90)
        };

        var stability = StrategyBuilderResearchService.AssessStability(runs, best: 2)!;

        stability.Neighbours.Select(n => (n.Parameter, n.Value, n.Run, n.Objective)).Should().BeEquivalentTo(
        [
            ("entry", 2d, 3, (double?)80d),
            ("window", 10d, 0, (double?)40d),
            ("window", 30d, 4, (double?)25d)
        ]);
        stability.WorstNeighbourObjective.Should().Be(25d);
        stability.WorstRetention.Should().Be(0.25);
        stability.UnscoredNeighbours.Should().Be(0);
    }

    [Fact]
    public void Stability_KeepsAnUnscoredNeighbourApartFromALowOne()
    {
        var runs = new[] { Grid(10, 1, null), Grid(20, 1, 100), Grid(30, 1, -4) };

        var stability = StrategyBuilderResearchService.AssessStability(runs, best: 1)!;

        stability.UnscoredNeighbours.Should().Be(1);
        stability.WorstNeighbourObjective.Should().Be(-4d);
        stability.WorstRetention.Should().Be(-0.04);
    }

    [Fact]
    public void Stability_GivesNoRetentionWhenTheBestObjectiveIsNotPositive()
    {
        var stability = StrategyBuilderResearchService.AssessStability([Grid(10, 1, -5), Grid(20, 1, -9)], best: 0)!;

        stability.WorstNeighbourObjective.Should().Be(-9d);
        stability.WorstRetention.Should().BeNull("a share of a loss has no useful meaning");
    }

    [Fact]
    public void Stability_IsAbsentWithoutANeighbourOrABestRun()
    {
        StrategyBuilderResearchService.AssessStability([Grid(10, 1, 5)], best: 0).Should().BeNull();
        StrategyBuilderResearchService.AssessStability([Grid(10, 1, null)], best: null).Should().BeNull();
    }

    private static StrategyBuilderReturnStatistics Statistics(double sharpe, int observations = 250) =>
        new(observations, sharpe, sharpe * Math.Sqrt(261d), Skewness: 0d, Kurtosis: 3d,
            SelectionBiasStatistics.ProbabilisticSharpe(sharpe, 0d, observations, 0d, 3d));

    private static StrategyBuilderResearchRun Run(double parameter, StrategyBuilderReturnStatistics? statistics) =>
        new(new Dictionary<string, double> { ["x"] = parameter }, Objective: statistics?.SharpePerPeriod ?? 0d, Summary: Summary(),
            ReturnStatistics: statistics);

    private static StrategyBuilderResearchRun Grid(double window, double entry, double? objective) =>
        new(new Dictionary<string, double> { ["window"] = window, ["entry"] = entry }, objective, objective is null ? null : Summary(),
            Error: objective is null ? "No bars." : null);

    private static StrategyBuilderBacktestSummary Summary() =>
        new(100_000m, 100_000m, 0m, 0m, 0m, 0d, 0m, 0, null, 0m, 0m, 0, 250);

    /// <summary>Box-Muller draw from the standard normal distribution.</summary>
    private static double Gaussian(Random random) =>
        Math.Sqrt(-2d * Math.Log(1d - random.NextDouble())) * Math.Cos(2d * Math.PI * random.NextDouble());
}
