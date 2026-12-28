using Meridian.Backtesting.StrategyBuilder;

namespace Meridian.Backtesting.Tests.StrategyBuilder;

public sealed partial class StrategyStudyTests
{
    private static readonly StrategyComparisonSettings Settings = new(BlockLength: 4, Replications: 999, Seed: 71);

    private static StrategyStudyRun Path(string id, Func<int, decimal> pnl, int n = 48) =>
        Run(id, Enumerable.Range(0, n).Select(pnl).ToArray());

    [Fact]
    public void PairedBootstrapMatchesIndependentlyIndexedClosePairsAndHolmIncludesAllCandidates()
    {
        var baseline = Path("base", i => 10 * (i % 5) + i);
        var a = Path("a", i => 10 * (i % 5) + 3 * i + (i % 3));
        var b = Path("b", i => 10 * (i % 5) + i + (i % 7));
        var flat = baseline with { RunId = "flat" };
        var study = StrategyStudy.Compare(baseline, [b, flat, a], Settings);
        var results = study.Comparisons;
        Assert.Equal(StrategyInferenceStatus.ConstantDifferences, results[1].Status);
        Assert.Null(results[1].Inference);
        var pA = IndependentResample(a);
        var pB = IndependentResample(b);
        Assert.True(pA < pB);
        Assert.Equal(Math.Min(1, 3 * pA), results[2].Inference!.HolmPValue, 12);
        Assert.Equal(Math.Min(1, Math.Max(3 * pA, 2 * pB)), results[0].Inference!.HolmPValue, 12);
        Assert.True(results[2].Inference!.RejectZero);
        Assert.False(results[0].Inference!.RejectZero);
        var reversed = StrategyStudy.Compare(baseline, [a, b, flat], Settings);
        Assert.Equal(results[2], reversed.Comparisons[0]);
        Assert.Equal(results[0], reversed.Comparisons[1]);
        Assert.Equal(Settings, study.Settings);
        Assert.Equal(48, study.Coverage.Closes.Count);

        double IndependentResample(StrategyStudyRun candidate)
        {
            // Form the sampled sequence of paired indices, including wraparound.
            // Recompute each return from its two equity endpoints, without reading DailyReturn.
            var rng = new Random(Settings.Seed);
            var n = baseline.Result.Snapshots.Count;
            decimal At(StrategyStudyRun run, int i)
            {
                var prev = i == 0 ? 1000 : run.Result.Snapshots[i - 1].TotalEquity;
                return (run.Result.Snapshots[i].TotalEquity - prev) / prev;
            }
            double Pair(int t) => (double)(At(candidate, t) - At(baseline, t));
            var observed = Enumerable.Range(0, n).Select(Pair).Average();
            var samples = new double[Settings.Replications];
            for (var r = 0; r < samples.Length; r++)
            {
                var values = new List<double>();
                for (var j = 0; j < n; j += 4)
                {
                    var start = rng.Next(n);
                    values.AddRange(Enumerable.Range(start, 4).Select(t => Pair(t % n)));
                }
                samples[r] = values.Average();
            }
            var p = (samples.Count(x => Math.Abs(x - observed) >= Math.Abs(observed)) + 1d) / 1000;
            var sorted = samples.Order().ToArray();
            var actual = results.Single(x => x.Alternative.RunId == candidate.RunId);
            Assert.Equal(StrategyInferenceStatus.Measured, actual.Status);
            Assert.Equal(observed, actual.MeanNetReturnDifference, 14);
            Assert.Equal(p, actual.Inference!.TwoSidedPValue, 12);
            // 2.5 and 97.5 percent of 998 are 24.95 and 973.05.
            Assert.Equal(.05 * sorted[24] + .95 * sorted[25], actual.Inference.Lower, 13);
            Assert.Equal(.95 * sorted[973] + .05 * sorted[974], actual.Inference.Upper, 13);
            return p;
        }
    }

    [Fact]
    public void ExtraTradingProfitIsMoreThanConsumedByCosts()
    {
        var baseline = Run("hold", [0, 10]);
        var alternative = Run("trade", [0, 8], fee: 5, quantity: -2);
        var row = Assert.Single(StrategyStudy.Compare(baseline, [alternative], Settings).Comparisons);
        Assert.Equal(3m, row.Change.Trading);
        Assert.Equal(2m, row.Change.ExecutionPrice);
        Assert.Equal(-5m, row.Change.Commissions);
        Assert.Equal(-2m, row.Change.Net);
        Assert.Equal(-.002m, row.ReturnChange);
        Assert.True(row.MeanNetReturnDifference < 0);
        Assert.Equal(StrategyInferenceStatus.InsufficientObservations, row.Status);
        Assert.Null(row.Inference);
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(250)]
    public void FewIndependentBlocksOrNoResamplingVariationWithholdInference(int jump)
    {
        var baseline = Path("base", _ => 0);
        var periodic = Path("periodic", i => i % 2 == 0 ? jump : 0);
        var varied = Path("varied", i => i);
        var outcomes = StrategyStudy.Compare(baseline, [periodic, varied], Settings);
        // Every block contains two identical pairs, including the +25% / -20% case
        // where summation order alone can produce slightly different binary means.
        Assert.Equal(StrategyInferenceStatus.DegenerateResamples, outcomes.Comparisons[0].Status);
        Assert.Null(outcomes.Comparisons[0].Inference);
        Assert.Equal(StrategyInferenceStatus.Measured, outcomes.Comparisons[1].Status);

        PairedStrategyComparison Compare(StrategyComparisonSettings settings) =>
            Assert.Single(StrategyStudy.Compare(baseline, [varied], settings).Comparisons);
        Assert.Equal(StrategyInferenceStatus.InsufficientBlocks, Compare(Settings with { BlockLength = 13 }).Status);
        Assert.Equal(StrategyInferenceStatus.InsufficientReplications, Compare(Settings with { Replications = 10 }).Status);
        Assert.Throws<ArgumentOutOfRangeException>(() => Compare(Settings with { BlockLength = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Compare(Settings with { Confidence = double.NaN }));
        Assert.Throws<OperationCanceledException>(() => StrategyStudy.Compare(baseline, [varied], Settings, new(true)));
    }
}
