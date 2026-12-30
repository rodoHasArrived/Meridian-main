using System.Text.Json;
using FluentAssertions;
using Meridian.Backtesting.Research;
using Meridian.FSharp.Risk;
using Xunit;
using static Meridian.Testing.SyntheticFinance.SyntheticLossSamples;

namespace Meridian.Backtesting.Tests;

public sealed class LossModelComparisonTests
{
    private static readonly AnalyticalLossModel Credit = AnalyticalLossModel.Credit();
    private static readonly LossSampleRun Run = new("credit/900", Rng, Stream(Binomial, 0, 900),
        "single stream, replicate 900", 10_000, "USD", "one year", "positive loss", "IID", true);

    [Theory]
    [InlineData(1e-80)]
    [InlineData(1.25e-77)]
    public void LostFourthAverageCannotReportShape(double outlier)
    {
        var model = AnalyticalLossModel.Normal(5, 2);
        var run = Run with { Unit = model.Unit, Count = 100_000 };
        // Outlier first so the fourth sum survives but its average rounds to zero or a subnormal.
        var losses = Enumerable.Repeat(0d, run.Count - 1).Prepend(outlier);
        var result = LossModelComparison.Compare(model, run, losses);
        result.Status.Should().Be("InvalidInput");
        result.Checks.Should().BeEmpty();
        result.Observations.Should().Be(run.Count);
    }

    [Fact]
    public async Task CreditSmokeIsRepeatableAcrossConcurrentInvocations()
    {
        LossComparison Smoke() => LossModelComparison.Compare(Credit, Run, Draw(Binomial, Run.Count, Run.Seed, 60_000));
        var runs = await Task.WhenAll(Task.Run(Smoke), Task.Run(Smoke));
        var result = runs[0];
        result.Status.Should().Be("WithinBounds");
        result.Observations.Should().Be(10_000);
        result.Checks.Should().HaveCount(4);
        result.Checks[0].Observed.Should().BeApproximately(119_412, 1e-7);
        result.Checks[1].Expected.Should().BeApproximately(7_055_294_400d, 1e-5);
        result.Checks[0].Upper.Should().BeApproximately(122_304, 1e-7);
        result.Checks[0].SignedError.Should().BeApproximately(-588, 1e-7);
        var wire = JsonSerializer.Serialize(result, JsonSerializerOptions.Web);
        wire.Should().Be(JsonSerializer.Serialize(runs[1], JsonSerializerOptions.Web));
        using var json = JsonDocument.Parse(wire);
        var root = json.RootElement;
        root.GetProperty("model").GetProperty("version").GetString().Should().Be("analytical-loss/1");
        root.GetProperty("toleranceVersion").GetString().Should().Be("iid-rank-398-of-399/1");
        root.GetProperty("run").Deserialize<LossSampleRun>(JsonSerializerOptions.Web).Should().Be(Run);
        root.GetProperty("checks").Deserialize<LossMetricCheck[]>(JsonSerializerOptions.Web).Should().Equal(result.Checks);
    }

    [Theory]
    [InlineData(Normal, 0, "Inconclusive")]
    [InlineData(Normal, 1, "Discrepancy")]
    [InlineData(Normal, 2, "WithinBounds")]
    [InlineData(Binomial, 0, "WithinBounds")]
    [InlineData(Binomial, 1, "WithinBounds")]
    [InlineData(Binomial, 2, "WithinBounds")]
    [InlineData(Compound, 0, "WithinBounds")]
    [InlineData(Compound, 1, "WithinBounds")]
    [InlineData(Compound, 2, "WithinBounds")]
    public void FixedSmokeStreamsRetainTheObservedAlarmAndCalibrationLimit(int family, int size, string status)
    {
        var model = family switch
        {
            Normal => AnalyticalLossModel.Normal(5, 2),
            Binomial => AnalyticalLossModel.Binomial(100, 0.02),
            _ => AnalyticalLossModel.CompoundPoisson(2, [1, 3], [1, 1])
        };
        int seed = Stream(family, size, 900);
        var run = Run with { RunId = $"smoke/{seed}", Seed = seed, Count = Sizes[size], Unit = model.Unit };
        var result = LossModelComparison.Compare(model, run, Draw(family, run.Count, seed));
        result.Status.Should().Be(status);
        result.Observations.Should().Be(run.Count);
        result.Checks.Should().HaveCount(4);
        if (family == Normal && size == 1)
        {
            // Independent SplitMix64 and Box–Muller replay summed with Python math.fsum.
            result.Checks[0].Observed.Should().BeApproximately(4.980609843398054, 1e-11);
            result.Checks[0].Lower.Should().BeApproximately(4.983004030330437, 1e-11);
            result.Checks[0].Status.Should().Be("Discrepancy");
            result.Checks.Skip(1).Should().OnlyContain(x => x.Status == "WithinBounds");
        }
        else
            result.Checks.Should().OnlyContain(x => x.Status == "WithinBounds");
    }

    [Theory]
    [InlineData(30_000, 0.02)]
    [InlineData(60_000, 0.04)]
    [InlineData(-60_000, 0.02)]
    [InlineData(60, 0.02)]
    public void WrongLgdProbabilitySignAndScaleDisagree(double scale, double probability)
    {
        var result = LossModelComparison.Compare(Credit, Run, Draw(Binomial, Run.Count, Run.Seed, scale, probability));
        result.Status.Should().Be("Discrepancy");
        result.Checks[0].Status.Should().Be("Discrepancy");
    }

    [Fact]
    public void CreditRequiresWholeLossUnitsEvenWhenAllMomentsAgree()
    {
        var shifted = Draw(Binomial, Run.Count, Run.Seed, 60_000).Select(x => x + 1);
        var result = LossModelComparison.Compare(Credit, Run, shifted);
        result.Checks.Should().OnlyContain(c => c.Status == "WithinBounds");
        result.Status.Should().Be("Discrepancy");
        result.Reason.Should().Contain("support");
        var tiny = Draw(Binomial, Run.Count, Run.Seed, 60_000).Select(x => x == 0 ? double.Epsilon : x);
        LossModelComparison.Compare(Credit, Run, tiny).Reason.Should().Contain("support");
        Draw(Binomial, 4, 100, probability: 0).Should().OnlyContain(x => x == 0);
        Draw(Binomial, 4, 100, probability: 1).Should().OnlyContain(x => x == 100);
    }

    [Fact]
    public void RepeatingTheMeanIsNotAgreementAndCannotSupplyShape()
    {
        var result = LossModelComparison.Compare(Credit, Run, Enumerable.Repeat(120_000d, Run.Count));
        result.Status.Should().Be("Discrepancy");
        result.Checks[0].Status.Should().Be("WithinBounds");
        result.Checks[1].Status.Should().Be("Discrepancy");
        result.Checks[2].Status.Should().Be("Unavailable");
        result.Checks[3].Observed.Should().BeNull();
        JsonSerializer.Serialize(result).Should().NotContain("NaN");
    }

    [Fact]
    public void IdenticalFirstTwoMomentsDoNotExcuseWrongShape()
    {
        var x = Distribution.DescribeWeighted([-1, 1], [1, 1], "USD", "day");
        var y = Distribution.DescribeWeighted([-Math.Sqrt(2), 0, Math.Sqrt(2)], [1, 2, 1], "USD", "day");
        var exact = LossModelComparison.CompareExact(x, y);
        exact.Select(c => c.Status).Should().Equal("WithinBounds", "WithinBounds", "WithinBounds", "Discrepancy");
        exact[3].Expected.Should().Be(-2);
        exact[3].Observed.Should().BeApproximately(-1, 1e-12);

        var normal = AnalyticalLossModel.Normal(5, 2);
        var run = Run with { Count = 100_000, RunId = "corrupt-shape" };
        var sample = Enumerable.Range(0, run.Count).Select(i => i % 2 == 0 ? 3d : 7d);
        var result = LossModelComparison.Compare(normal, run, sample);
        result.Status.Should().Be("Discrepancy");
        result.Checks.Select(c => c.Status).Should().Equal("WithinBounds", "WithinBounds", "WithinBounds", "Discrepancy");
    }

    [Fact]
    public void StreamingChecksPreserveKnownDenominatorSignAndShape()
    {
        // Deliberately substitute 2,500 copies of a four-point block for independent
        // count draws. This is an arithmetic oracle for the reported observations.
        var run = Run with { RunId = "repeated-block", Unit = "count" };
        var values = Enumerable.Range(0, run.Count).Select(i => i % 4 == 3 ? 5d : 1d);
        var result = LossModelComparison.Compare(AnalyticalLossModel.Binomial(100, 0.02), run, values);
        result.Status.Should().Be("Discrepancy");
        double[] expected = [2, 3, 2 / Math.Sqrt(3), -2d / 3];
        result.Checks.Select(c => c.UnitPower).Should().Equal(1, 2, 0, 0);
        for (int i = 0; i < expected.Length; i++)
            result.Checks[i].Observed.Should().BeApproximately(expected[i], 1e-12 + Math.Abs(expected[i]) * 1e-12);
        result.Checks[1].Expected.Should().BeApproximately(1.96 * 9999 / 10000, 1e-14);
        result.Checks[1].SignedError.Should().BeApproximately(3 - 1.96 * 9999 / 10000, 1e-12);
    }

    [Fact]
    public void EligibilityIsExplicitAndDoesNotConsumeRejectedStreams()
    {
        static IEnumerable<double> Never()
        { yield return Throw(); }
        static double Throw() => throw new InvalidOperationException();
        foreach (string design in new[] { "deterministic", "antithetic", "weighted", "repeated", "dependent", "unknown" })
            LossModelComparison.Compare(Credit, Run with { Design = design }, Never()).Status.Should().Be("UnsupportedDesign");
        LossModelComparison.Compare(Credit, Run with { IndependentInputs = false }, Never()).Status.Should().Be("UnsupportedDesign");
        foreach (var bad in new[] { Run with { Horizon = "day" }, Run with { Unit = "EUR" }, Run with { Direction = "gain" }, Run with { Rng = "" } })
            LossModelComparison.Compare(Credit, bad, Never()).Status.Should().Be("InvalidInput");
        LossModelComparison.Compare(Credit, Run with { Count = 9999 }, Never()).Status.Should().Be("InsufficientEvidence");
        LossModelComparison.Compare(AnalyticalLossModel.Normal(7, 3), Run, Never()).Status.Should().Be("UnsupportedModel");
        LossModelComparison.Compare(Credit, Run, [1, 2]).Status.Should().Be("InsufficientEvidence");
        LossModelComparison.Compare(Credit, Run, [double.NaN]).Status.Should().Be("InvalidInput");
        LossModelComparison.Compare(Credit, Run, Enumerable.Repeat(1d, 10_001)).Status.Should().Be("InvalidInput");
        var tiny = Enumerable.Range(0, Run.Count).Select(i => i % 2 * double.Epsilon);
        LossModelComparison.Compare(AnalyticalLossModel.Normal(5, 2), Run, tiny).Status.Should().Be("InvalidInput");
    }

    [Fact]
    public void EndpointsAreInclusiveAndZeroReferenceUsesAbsoluteBounds()
    {
        foreach (double value in new[] { -1d, Math.BitIncrement(-1), 0, Math.BitDecrement(1), 1 })
            LossModelComparison.Check("Skewness", 0, 0, value, 1).Status.Should().Be("WithinBounds");
        foreach (double value in new[] { Math.BitDecrement(-1), Math.BitIncrement(1) })
            LossModelComparison.Check("Skewness", 0, 0, value, 1).Status.Should().Be("Discrepancy");
    }

    [Fact]
    public void CancellationStopsConsumption()
    {
        using var cts = new CancellationTokenSource();
        IEnumerable<double> StreamUntilCancelled()
        {
            yield return 0;
            cts.Cancel();
            yield return 1;
            throw new InvalidOperationException("Read past cancellation.");
        }
        Assert.Throws<OperationCanceledException>(() => LossModelComparison.Compare(Credit, Run, StreamUntilCancelled(), cts.Token));
    }
}
