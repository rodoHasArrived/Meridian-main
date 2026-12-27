using FluentAssertions;
using Meridian.Backtesting.StrategyBuilder;
using Xunit;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// A sweep estimates the probability of backtest overfitting by combinatorially symmetric
/// cross-validation (Bailey, Borwein, López de Prado and Zhu, 2017). Expected figures come from
/// series built so the answer follows by hand, and from a deliberately naive reference
/// implementation in this file that recomputes every split from the raw returns; none is
/// produced by the code under test.
/// </summary>
public sealed class StrategyBuilderOverfittingTests
{
    private const int Block = 10;

    [Theory]
    [InlineData(39, null)]
    [InlineData(40, 4)]
    [InlineData(60, 6)]
    [InlineData(159, 14)]
    [InlineData(160, 16)]
    [InlineData(5_000, 16)]
    public void Partitions_AreTheLargestEvenCountThatKeepsTenReturnsInEachBlock(int observations, int? expected) =>
        SelectionBiasStatistics.OverfittingPartitions(observations).Should().Be(expected);

    [Fact]
    public void ARunThatLeadsInEveryBlockIsNeverOverfit()
    {
        // Run A earns a positive drift in every block and run B is its mirror image, so A is
        // chosen on every half and ranks first of two on the other: relative rank 2/3, logit ln 2.
        var a = Blocks(5, 1, 2, 4);
        var b = Mirror(a);

        var estimate = SelectionBiasStatistics.ProbabilityOfBacktestOverfitting([a, b], partitions: 4)!;

        estimate.Splits.Should().Be(6, "four blocks taken two at a time");
        estimate.ObservationsUsed.Should().Be(40);
        estimate.ObservationsLeftOut.Should().Be(0);
        estimate.Probability.Should().Be(0d);
        estimate.ProbabilityOfOutOfSampleLoss.Should().Be(0d);
        estimate.MedianLogit.Should().BeApproximately(Math.Log(2d), 1e-12);
        estimate.MeanOutOfSampleSharpe.Should().BeGreaterThan(0d);
    }

    [Fact]
    public void ARunWhoseEarlyGainsReverseLaterIsAlwaysOverfit()
    {
        // Block drifts 5, 1, -2, -4 sum to zero, so whichever run leads on one half trails on the
        // other in every one of the six splits: no half sums to zero, so there are no ties.
        var a = Blocks(5, 1, -2, -4);
        var b = Mirror(a);

        var estimate = SelectionBiasStatistics.ProbabilityOfBacktestOverfitting([a, b], partitions: 4)!;

        estimate.Probability.Should().Be(1d);
        estimate.ProbabilityOfOutOfSampleLoss.Should().Be(1d);
        estimate.MedianLogit.Should().BeApproximately(Math.Log(0.5), 1e-12, "rank 1 of 2 is a relative rank of 1/3");
        estimate.MeanInSampleSharpe.Should().BeGreaterThan(0d);
        estimate.MeanOutOfSampleSharpe.Should().BeLessThan(0d);
    }

    [Theory]
    [InlineData(5, 63, 6)]
    [InlineData(7, 81, 8)]
    [InlineData(3, 40, 4)]
    public void MatchesANaiveRecomputationOfEverySplit(int trials, int length, int partitions)
    {
        var random = new Random(20261214 + trials);
        var returns = Enumerable.Range(0, trials)
            .Select(trial => (IReadOnlyList<double>)[.. Enumerable.Range(0, length).Select(_ => 0.0002 * trial + Gaussian(random) * 0.01)])
            .ToArray();

        var estimate = SelectionBiasStatistics.ProbabilityOfBacktestOverfitting(returns, partitions)!;
        var reference = Reference(returns, partitions);

        estimate.ObservationsLeftOut.Should().Be(length % partitions);
        estimate.Splits.Should().Be(reference.Logits.Count);
        estimate.Probability.Should().BeApproximately(reference.Logits.Count(l => l <= 0d) / (double)reference.Logits.Count, 1e-12);
        estimate.ProbabilityOfOutOfSampleLoss.Should().BeApproximately(reference.OutOfSample.Count(s => s < 0d) / (double)reference.OutOfSample.Count, 1e-12);
        estimate.MedianLogit.Should().BeApproximately(Median(reference.Logits), 1e-9);
        estimate.MeanInSampleSharpe.Should().BeApproximately(reference.InSample.Average(), 1e-9);
        estimate.MeanOutOfSampleSharpe.Should().BeApproximately(reference.OutOfSample.Average(), 1e-9);
    }

    [Fact]
    public void ChoosingAmongNoiseIsOverfitFarMoreOftenThanChoosingARealEdge()
    {
        var random = new Random(4242);
        IReadOnlyList<double> Noise(double drift) => [.. Enumerable.Range(0, 520).Select(_ => drift + Gaussian(random) * 0.01)];
        var noise = Enumerable.Range(0, 20).Select(_ => Noise(0d)).ToArray();
        var withEdge = noise.Skip(1).Prepend(Noise(0.004)).ToArray();

        var luck = SelectionBiasStatistics.ProbabilityOfBacktestOverfitting(noise, 16)!;
        var edge = SelectionBiasStatistics.ProbabilityOfBacktestOverfitting(withEdge, 16)!;

        luck.Splits.Should().Be(12_870);
        luck.Probability.Should().BeInRange(0.25, 0.75, "with no edge the in-sample winner lands either side of the median about equally often");
        edge.Probability.Should().BeLessThan(0.05, "a run with a real edge stays above the median out of sample");
    }

    [Fact]
    public void RefusesInputsItCannotSplit()
    {
        IReadOnlyList<double> series = [.. Enumerable.Range(0, 40).Select(i => i % 2 == 0 ? 0.01 : -0.005)];

        SelectionBiasStatistics.ProbabilityOfBacktestOverfitting([series], 4).Should().BeNull("one trial has nothing to rank against");
        SelectionBiasStatistics.ProbabilityOfBacktestOverfitting([series, series], 5).Should().BeNull("halves need an even count");
        SelectionBiasStatistics.ProbabilityOfBacktestOverfitting([series, series.Take(39).ToArray()], 4).Should().BeNull("lengths differ");
        SelectionBiasStatistics.ProbabilityOfBacktestOverfitting([series, [.. series.Select(_ => double.NaN)]], 4).Should().BeNull();
    }

    [Fact]
    public void Assessment_AnnualizesTheChosenRunsSharpeRatiosAndStatesItsMethod()
    {
        var a = Blocks(5, 1, -2, -4);
        var runs = new[] { Run(1, a), Run(2, Mirror(a)) };
        var estimate = SelectionBiasStatistics.ProbabilityOfBacktestOverfitting([a, Mirror(a)], 4)!;

        var evidence = StrategyBuilderResearchService.AssessOverfitting(runs);

        evidence.Status.Should().Be(StrategyBuilderSelectionStatus.Computed);
        evidence.Trials.Should().Be(2);
        evidence.Partitions.Should().Be(4);
        evidence.Splits.Should().Be(6);
        evidence.Observations.Should().Be(40);
        evidence.ProbabilityOfOverfitting.Should().Be(1d);
        evidence.Basis.Should().Be(StrategyBuilderReturnBasis.Total);
        evidence.MeanOutOfSampleAnnualizedSharpe.Should().BeApproximately(estimate.MeanOutOfSampleSharpe * Math.Sqrt(261d), 1e-12);
        evidence.Method.Should().NotBeEmpty();
    }

    [Fact]
    public void Assessment_LeavesOutRunsOverOtherDaysOrAnotherBasisAndCountsThem()
    {
        var a = Blocks(5, 1, 2, 4);
        var shifted = Run(3, a) with { };
        shifted = shifted with { Returns = shifted.Returns! with { Dates = [.. shifted.Returns.Dates.Select(d => d.AddDays(7))] } };
        var otherBasis = Run(4, a) with { };
        otherBasis = otherBasis with { Returns = otherBasis.Returns! with { Basis = StrategyBuilderReturnBasis.OverBaseline } };
        var noReturns = new StrategyBuilderResearchRun(new Dictionary<string, double> { ["x"] = 5 }, 0d, Summary());
        var failed = new StrategyBuilderResearchRun(new Dictionary<string, double> { ["x"] = 6 }, Error: "No bars.");

        var evidence = StrategyBuilderResearchService.AssessOverfitting([Run(1, a), Run(2, Mirror(a)), shifted, otherBasis, noReturns, failed]);

        evidence.Status.Should().Be(StrategyBuilderSelectionStatus.Computed);
        evidence.Trials.Should().Be(2);
        evidence.RunsLeftOut.Should().Be(3, "the failed run was never a trial");
    }

    [Theory]
    [InlineData("single")]
    [InlineData("short")]
    [InlineData("none")]
    [InlineData("incomparable")]
    public void Assessment_SaysWhyNothingWasComputedAndNeverReportsZero(string scenario)
    {
        var a = Blocks(5, 1, 2, 4);
        IReadOnlyList<double> shortSeries = [.. a.Take(39)];
        var shifted = Run(2, Mirror(a));
        shifted = shifted with { Returns = shifted.Returns! with { Dates = [.. shifted.Returns.Dates.Select(d => d.AddDays(1))] } };
        var (runs, status, reason) = scenario switch
        {
            "single" => (new[] { Run(1, a) }, StrategyBuilderSelectionStatus.SingleTrial, (string?)null),
            "short" => ([Run(1, shortSeries), Run(2, Mirror(shortSeries))], StrategyBuilderSelectionStatus.NotComputable, "39 weekday returns"),
            "none" => ([new StrategyBuilderResearchRun(new Dictionary<string, double>(), Error: "No bars.")], StrategyBuilderSelectionStatus.NotComputable, "No run"),
            _ => ([Run(1, a), shifted], StrategyBuilderSelectionStatus.NotComputable, "same days")
        };

        var evidence = StrategyBuilderResearchService.AssessOverfitting(runs);

        evidence.Status.Should().Be(status);
        if (reason is not null)
            evidence.Reason.Should().Contain(reason);
        evidence.ProbabilityOfOverfitting.Should().BeNull("a missing figure is not reported as zero");
        evidence.MedianLogit.Should().BeNull();
    }

    [Fact]
    public void DatedReturns_SkipWeekendsAndAreMeasuredOverTheBaselineLikeTheSharpeRatio()
    {
        // Friday to Wednesday; the weekend carries equity unchanged. The run gains 10%, 0%, 10%
        // over Monday-Wednesday's closes against Friday; the baseline 10%, 0%, 5%.
        var friday = new DateOnly(2024, 3, 1);
        var monday = friday.AddDays(3);
        StrategyBuilderEquityPoint[] equity =
        [
            new(friday, 100m, 100m), new(friday.AddDays(1), 100m, 100m), new(friday.AddDays(2), 100m, 100m),
            new(monday, 110m, 110m), new(monday.AddDays(1), 110m, 110m), new(monday.AddDays(2), 121m, 115.5m)
        ];

        var over = StrategyBuilderResearchService.DatedReturns(equity)!;
        var total = StrategyBuilderResearchService.DatedReturns([.. equity.Select(point => point with { BaselineEquity = null })])!;

        over.Basis.Should().Be(StrategyBuilderReturnBasis.OverBaseline);
        over.Dates.Should().Equal(monday, monday.AddDays(1), monday.AddDays(2));
        over.Values.Should().HaveCount(3);
        over.Values[0].Should().BeApproximately(0d, 1e-12);
        over.Values[1].Should().BeApproximately(0d, 1e-12);
        over.Values[2].Should().BeApproximately(0.05, 1e-12);
        total.Basis.Should().Be(StrategyBuilderReturnBasis.Total);
        total.Values[0].Should().BeApproximately(0.10, 1e-12);
        total.Values[2].Should().BeApproximately(0.10, 1e-12);
    }

    [Fact]
    public void Score_KeepsTheDatedReturnsOutOfTheSerializedRun()
    {
        var a = Blocks(5, 1, 2, 4);
        var runs = new[] { Run(1, a), Run(2, Mirror(a)) };
        var response = new StrategyBuilderSweepResponse(
            new StrategyBuilderValidation(true, []), Runs: runs, BestRun: 0, Overfitting: StrategyBuilderResearchService.AssessOverfitting(runs));

        var json = System.Text.Json.JsonSerializer.Serialize(response, StrategyBuilderJsonContext.Default.StrategyBuilderSweepResponse);

        json.Should().NotContain("\"returns\"", "the per-day series is working data for the study, not part of the response");
        json.Should().Contain("\"overfitting\":{\"status\":\"Computed\"").And.Contain("\"probabilityOfOverfitting\":0");
    }

    /// <summary>Four blocks of ten returns: each block's drift in tenths of a percent, plus an alternating ±0.2%.</summary>
    private static IReadOnlyList<double> Blocks(params double[] drifts) =>
        [.. drifts.SelectMany(drift => Enumerable.Range(0, Block).Select(i => drift * 0.001 + (i % 2 == 0 ? 0.002 : -0.002)))];

    private static IReadOnlyList<double> Mirror(IReadOnlyList<double> series) => [.. series.Select(value => -value)];

    private static StrategyBuilderResearchRun Run(double parameter, IReadOnlyList<double> returns)
    {
        var start = new DateOnly(2024, 1, 2);
        var dates = new List<DateOnly>();
        for (var day = start; dates.Count < returns.Count; day = day.AddDays(1))
        {
            if (day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                dates.Add(day);
        }

        return new StrategyBuilderResearchRun(new Dictionary<string, double> { ["x"] = parameter }, 0d, Summary())
        {
            Returns = new StrategyBuilderDatedReturns(dates, returns, StrategyBuilderReturnBasis.Total)
        };
    }

    private static StrategyBuilderBacktestSummary Summary() =>
        new(100_000m, 100_000m, 0m, 0m, 0m, 0d, 0m, 0, null, 0m, 0m, 0, 250);

    private sealed record ReferenceResult(List<double> Logits, List<double> InSample, List<double> OutOfSample);

    /// <summary>
    /// Every split recomputed from the raw returns: blocks listed explicitly, each half's returns
    /// concatenated and its Sharpe ratio taken with a two-pass mean and sample deviation.
    /// </summary>
    private static ReferenceResult Reference(IReadOnlyList<IReadOnlyList<double>> returns, int partitions)
    {
        var length = returns[0].Count;
        var size = length / partitions;
        var skip = length - size * partitions;
        var result = new ReferenceResult([], [], []);
        foreach (var training in Choose(Enumerable.Range(0, partitions).ToList(), partitions / 2))
        {
            var testing = Enumerable.Range(0, partitions).Except(training).ToList();
            double Sharpe(IReadOnlyList<double> series, List<int> blocks)
            {
                var values = blocks.SelectMany(b => series.Skip(skip + b * size).Take(size)).ToArray();
                var mean = values.Average();
                var deviation = Math.Sqrt(values.Sum(v => (v - mean) * (v - mean)) / (values.Length - 1));
                return deviation > 1e-12 ? mean / deviation : 0d;
            }

            var inSample = returns.Select(series => Sharpe(series, training)).ToArray();
            var outOfSample = returns.Select(series => Sharpe(series, testing)).ToArray();
            var chosen = Array.IndexOf(inSample, inSample.Max());
            var rank = outOfSample.Count(s => s < outOfSample[chosen]) + (outOfSample.Count(s => s == outOfSample[chosen]) + 1) / 2d;
            var w = rank / (returns.Count + 1d);
            result.Logits.Add(Math.Log(w / (1d - w)));
            result.InSample.Add(inSample[chosen]);
            result.OutOfSample.Add(outOfSample[chosen]);
        }

        return result;
    }

    private static IEnumerable<List<int>> Choose(List<int> items, int count)
    {
        if (count == 0)
        {
            yield return [];
            yield break;
        }

        for (var i = 0; i <= items.Count - count; i++)
        {
            foreach (var rest in Choose(items.Skip(i + 1).ToList(), count - 1))
                yield return [items[i], .. rest];
        }
    }

    private static double Median(List<double> values)
    {
        var ordered = values.Order().ToArray();
        var middle = ordered.Length / 2;
        return ordered.Length % 2 == 1 ? ordered[middle] : 0.5 * (ordered[middle - 1] + ordered[middle]);
    }

    /// <summary>Box-Muller draw from the standard normal distribution.</summary>
    private static double Gaussian(Random random) =>
        Math.Sqrt(-2d * Math.Log(1d - random.NextDouble())) * Math.Cos(2d * Math.PI * random.NextDouble());
}
