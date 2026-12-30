using System.Text.Json;
using FluentAssertions;
using Meridian.FSharp.Risk;

namespace Meridian.Tests.Risk;

public sealed class DistributionTests
{
    [Fact]
    public void CenteredFourthOrderSurvivesOverflowOfTheBellCorrection()
    {
        // Probability 1/3 at each of zero and ±sqrt(1.5e154).
        var raw = Distribution.FromRawMoments(4, [0, 1e154, 0, 1.5e308], "USD", "day");
        var law = Distribution.FromCumulants(4, [0, 1e154, 0, -1.5e308], "USD", "day");
        foreach (var result in new[] { raw, law })
        {
            Near(result.Raw[3], 1.5e308);
            Near(result.Central[3], 1.5e308);
            Near(result.Cumulants[3], -1.5e308);
            Near(result.Kurtosis, 1.5);
        }
    }

    private static readonly double[] Fixture = [-1, -1, -1, 3];
    private static DistributionSummary Describe(params double[] values) => Distribution.Describe(values, "USD", "day");

    private static void Near(DistributionMetric metric, double expected, double absolute = 1e-12)
    {
        metric.Status.Should().Be("Available");
        metric.Value.Should().BeApproximately(expected, absolute + 2e-12 * Math.Abs(expected));
    }

    private static void Check(DistributionMetric[] metrics, params double[] expected)
    {
        metrics.Length.Should().Be(expected.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            metrics[i].UnitPower.Should().Be(i + 1);
            Near(metrics[i], expected[i]);
        }
    }

    [Fact]
    public void FourAtomsAndWeightedTranslationHaveKnownPopulationShape()
    {
        var x = Describe(Fixture);
        Check(x.Raw, 0, 3, 6, 21);
        Check(x.Central, 0, 3, 6, 21);
        Check(x.Cumulants, 0, 3, 6, -6);
        Near(x.StandardDeviation, Math.Sqrt(3));
        Near(x.Skewness, 2 / Math.Sqrt(3));
        Near(x.Kurtosis, 7d / 3);
        Near(x.ExcessKurtosis, -2d / 3);
        x.Count.Should().Be(4);
        x.Order.Should().Be(4);
        x.WeightTotal.Should().Be(4);
        foreach (double scale in new[] { 1d, 10d, 1e-280, 1e280 })
        {
            var law = Distribution.DescribeWeighted([0, 4, double.MaxValue], [3 * scale, scale, 0], "USD", "day");
            Check(law.Cumulants, 1, 3, 6, -6);
            law.WeightTotal.Should().Be(4 * scale);
            law.PositiveSupport.Should().Be(2);
            law.Count.Should().Be(3);
            law.Convention.Should().Be("Finite probability law");
        }
        var offset = Describe(Fixture.Select(v => 1e12 + v).ToArray());
        offset.Cumulants[0].Value.Should().Be(1e12);
        Check(offset.Cumulants, 1e12, 3, 6, -6);
    }

    [Fact]
    public void BellConversionsAndAffineLawAgreeWithEnumeration()
    {
        var x = Distribution.FromRawMoments(4, [0, 3, 6, 21], "USD", "day");
        Check(x.Cumulants, 0, 3, 6, -6);
        var y = Distribution.AffineTransform(x, -2, 5);
        Check(y.Cumulants, 5, 12, -48, -96);
        Check(y.Raw, 5, 37, 257, 1801);
        var sum = Distribution.CombineIndependent(x, x, Dependence.Independent);
        Check(sum.Cumulants, 0, 6, 12, -12);
        var pairs = (from a in Fixture from b in Fixture select a + b).ToArray();
        Check(Describe(pairs).Cumulants, 0, 6, 12, -12);
        Near(Distribution.AffineTransform(x, 2, 0).Cumulants[1], 12);
        foreach (var relation in new[] { Dependence.Dependent, Dependence.Unknown })
            Assert.Throws<ArgumentException>(() => Distribution.CombineIndependent(x, x, relation));
        foreach (var other in new[] { Distribution.Describe(Fixture, "EUR", "day"), Distribution.Describe(Fixture, "USD", "year") })
            Assert.Throws<ArgumentException>(() => Distribution.CombineIndependent(x, other, Dependence.Independent));
    }

    [Fact]
    public void DeterministicIntegerSamplesPreserveSymmetryPermutationTranslationAndRoundTrips()
    {
        var rng = new Random(314159);
        for (int i = 2; i <= 50; i++)
        {
            var values = Enumerable.Range(0, i).Select(_ => (double)rng.Next(-9, 10)).ToArray();
            values[0] = -10;
            values[1] = 10;
            var result = Describe(values);
            var moments = result.Raw.Select(m => m.Value!.Value).ToArray();
            var cumulants = result.Cumulants.Select(m => m.Value!.Value).ToArray();
            Check(Distribution.FromRawMoments(4, moments, "USD", "day").Cumulants, cumulants);
            Check(Distribution.FromCumulants(4, cumulants, "USD", "day").Raw, moments);
            Check(Describe(values.Reverse().ToArray()).Cumulants, cumulants);
            Check(Distribution.DescribeWeighted(values, Enumerable.Repeat(7d, i).ToArray(), "USD", "day").Cumulants, cumulants);
            Check(Describe(values.Select(v => 16 - v).ToArray()).Cumulants,
                16 - cumulants[0], cumulants[1], -cumulants[2], cumulants[3]);
            Near(Describe([.. values, .. values.Select(v => -v)]).Skewness, 0);
            Check(Distribution.AffineTransform(result, 0, 7).Cumulants, 7, 0, 0, 0);
        }
    }

    [Fact]
    public void RationalMassesAgreeWithExplicitReplicationUnderPermutation()
    {
        var rng = new Random(9328);
        for (int length = 2; length <= 30; length++)
        {
            var atoms = Enumerable.Range(0, length).Select(i => (Value: (double)rng.Next(-50, 51), Mass: rng.Next(1, 7))).ToArray();
            var sample = atoms.SelectMany(a => Enumerable.Repeat(a.Value, a.Mass)).ToArray();
            // Independent integer and decimal arithmetic on the replicated support.
            decimal mean = sample.Sum(x => (decimal)x) / sample.Length;
            decimal Moment(int r) => sample.Average(x => Enumerable.Repeat((decimal)x - mean, r).Aggregate(1m, (p, d) => p * d));
            var v = Moment(2);
            var result = Distribution.DescribeWeighted(atoms.Reverse().Select(x => x.Value).ToArray(),
                atoms.Reverse().Select(x => x.Mass * 0.25).ToArray(), "USD", "day");
            Check(result.Cumulants, (double)mean, (double)v, (double)Moment(3), (double)(Moment(4) - 3 * v * v));
        }
    }

    [Fact]
    public void EmptyConstantAndPartialOrdersHaveExplicitAvailability()
    {
        var empty = Describe();
        empty.Count.Should().Be(0);
        empty.Raw[0].Value.Should().BeNull();
        empty.Raw[0].Reason.Should().Be("No observations");
        for (int n = 1; n <= 4; n++)
        {
            var flat = Describe(Enumerable.Repeat(7d, n).ToArray());
            Check(flat.Cumulants, 7, 0, 0, 0);
            flat.Skewness.Reason.Should().Be("Zero variance");
            flat.ExcessKurtosis.Value.Should().BeNull();
            Distribution.FromCumulants(n, new double[n], "USD", "day").Order.Should().Be(n);
        }
    }

    [Fact]
    public void ImpossibleInputsAreRejected()
    {
        foreach (var weights in new double[][] { [0, 0], [1, -1], [1], [1, double.NaN], [double.MaxValue, double.MaxValue] })
            Assert.Throws<ArgumentException>(() => Distribution.DescribeWeighted([1, 2], weights, "USD", "day"));
        Assert.Throws<ArgumentException>(() => Distribution.DescribeWeighted([double.NaN, 2], [0, 1], "USD", "day"));
        Assert.Throws<ArgumentException>(() => Describe(double.PositiveInfinity));
        Assert.Throws<ArgumentNullException>(() => Describe(null!));
        foreach (int order in new[] { 0, 5, 3 })
            Assert.Throws<ArgumentException>(() => Distribution.FromCumulants(order, [0, 1], "USD", "day"));
        foreach (var bad in new double[][] { [2, 1, 2, 4], [0, 0, 1, 0], [0, 1, 2, 1], [0, 1, 1, double.NaN] })
            Assert.Throws<ArgumentException>(() => Distribution.FromRawMoments(4, bad, "USD", "day"));
    }

    [Fact]
    public void DominantMassKeepsRareEventVarianceAndSkewSignUnderReflection()
    {
        foreach (double sign in new[] { 1d, -1d })
        {
            var result = Distribution.DescribeWeighted([0, 5 * sign, 5 * sign], [1e-250, 0.1, 0.2], "USD", "day");
            Near(result.Cumulants[1], 25e-250 / 0.3, 0);
            Near(result.Skewness, -sign * Math.Sqrt(0.3e250), 0);
            Near(result.Kurtosis, 0.3e250, 0);
        }
        Assert.Throws<ArgumentException>(() => Distribution.AffineTransform(Describe(), 0, 7));
        Assert.Throws<ArgumentException>(() => Distribution.FromRawMoments(4, [1e300, 0, -1, 0], "USD", "day"));
        Assert.Throws<ArgumentException>(() => Distribution.FromCumulants(4, [0, 1, 1e300, 0], "USD", "day"));
        var tiny = Distribution.FromCumulants(4, [0, 1e-200, 0, 0], "USD", "day");
        tiny.Central[3].Reason.Should().Be("Underflow");
        tiny.Raw[3].Reason.Should().Be("Underflow");

        var wide = Distribution.FromCumulants(4, [0, 1e100, 1e-300, 1e-300], "USD", "day");
        wide.Skewness.Reason.Should().Be("Underflow");
        wide.ExcessKurtosis.Reason.Should().Be("Underflow");
        Near(wide.Kurtosis, 3);
    }

    [Fact]
    public void ExtremesKeepRepresentableOrdersAndFiniteJson()
    {
        foreach (var values in new double[][] { [-1e16, 1e16, 1], [1, -1e16, 1e16] })
        {
            Near(Describe(values).Cumulants[2], -2e32 / 3, 0);
            Near(Distribution.DescribeWeighted(values, [1, 1, 1], "USD", "day").Cumulants[2], -2e32 / 3, 0);
        }
        Describe(-1e100, 1e100, 1e-30).Raw[2].Reason.Should().Be("Underflow");
        var large = Describe(-1e100, 1e100);
        Near(Distribution.AffineTransform(large, 1, 0).Cumulants[1], 1e200);
        Near(large.Cumulants[1], 1e200);
        large.Raw[3].Value.Should().BeNull();
        Near(large.ExcessKurtosis, -2);
        var small = Describe(-1e-100, 1e-100);
        Near(small.Cumulants[1], 1e-200, 0);
        small.Central[3].Reason.Should().Be("Underflow");
        var extremes = Describe(double.MaxValue, -double.MaxValue);
        Near(extremes.Cumulants[0], 0);
        Near(extremes.StandardDeviation, double.MaxValue);
        extremes.Cumulants[1].Value.Should().BeNull();
        var json = JsonSerializer.Serialize(extremes);
        JsonSerializer.Deserialize<DistributionSummary>(json).Should().BeEquivalentTo(extremes);
    }

    [Fact]
    public void TwoPointLawsCoverExtremeTranslationsAndRelativeMasses()
    {
        // X = a + d B, B ~ Bernoulli(p). Compute in powers of two so even the
        // independent reference never has to form d^4 before applying the probability.
        int checks = 0;
        void Compare(DistributionMetric metric, double expected, double scale = 0)
        {
            if (!double.IsFinite(expected) || double.IsSubnormal(expected) || expected == 0 && scale == 0)
                return;
            checks++;
            metric.Value.Should().BeApproximately(expected, 2e-12 * Math.Max(scale, Math.Abs(expected)));
        }

        foreach (int e in new[] { -500, -300, -257, -250, -100, 0, 100, 200, 250, 500, 750, 960 })
            foreach (int shift in new[] { -1, 0, 1, 5, 40, 51, 52 })
                foreach (double odds in new[] { 1d, 2, 3, 17, 1e3, 1e10, 1e50, 1e100, 1e150, 1e200, 1e250, 1e300 })
                    foreach (int sign in new[] { -1, 1 })
                        foreach (bool reverse in new[] { false, true })
                        {
                            double p = 1 / (odds + 1), q = odds / (odds + 1), v = p * q;
                            double d = sign * Math.ScaleB(1, e);
                            double a = shift == -1 ? -d / 2 : Math.ScaleB(1, e + shift);
                            var x = Distribution.DescribeWeighted(reverse ? [a + d, a] : [a, a + d],
                                reverse ? [1, odds] : [odds, 1], "USD", "day");
                            Compare(x.Cumulants[0], a + p * d, Math.Abs(a));
                            Compare(x.Cumulants[1], Math.ScaleB(v, 2 * e));
                            Compare(x.Cumulants[2], sign * Math.ScaleB(v * (q - p), 3 * e));
                            Compare(x.Cumulants[3], Math.ScaleB(v * (1 - 6 * v), 4 * e));
                            Compare(x.StandardDeviation, Math.ScaleB(Math.Sqrt(v), e));
                            Compare(x.Skewness, sign * (q - p) / Math.Sqrt(v));
                            Compare(x.ExcessKurtosis, 1 / v - 6);
                        }
        checks.Should().Be(22_596);
    }

    [Fact]
    public void DerivedLawsKeepShapeAcrossSubnormalAndUnrepresentableDimensionalPowers()
    {
        // For +/- x, skew = 0, excess = -2, k4 = -2 x^4. At exponent -269
        // the fourth central moment rounds to one binary64 quantum, losing its significand.
        const double mantissa = 1.375;
        foreach (int e in new[] { -500, -360, -269, -268, -257, -255 })
        {
            double x = Math.ScaleB(mantissa, e);
            var symmetric = Describe(-x, x);
            var zero = Describe(0);
            foreach (var same in new[]
            {
                Distribution.AffineTransform(symmetric, 1, 0),
                Distribution.CombineIndependent(symmetric, zero, Dependence.Independent),
                Distribution.CombineIndependent(zero, symmetric, Dependence.Independent)
            })
            {
                Near(same.StandardDeviation, x, 0);
                Near(same.Kurtosis, 1);
                Near(same.ExcessKurtosis, -2);
            }

            // Independent sum has masses 1/4, 1/2, 1/4 at -2x, 0, 2x.
            var sum = Distribution.CombineIndependent(symmetric, symmetric, Dependence.Independent);
            Near(sum.Kurtosis, 2);
            Near(sum.ExcessKurtosis, -1);
            double c4 = Math.ScaleB(8 * Math.Pow(mantissa, 4), 4 * e);
            if (c4 == 0)
                sum.Central[3].Reason.Should().Be("Underflow");
            else
                Near(sum.Central[3], c4, double.Epsilon);

            var signed = Describe(-x, -x, -x, 3 * x);
            var doubled = Distribution.CombineIndependent(signed, signed, Dependence.Independent);
            Near(doubled.Skewness, 2 / Math.Sqrt(6));
            Near(doubled.ExcessKurtosis, -1d / 3);
            var reflected = Distribution.AffineTransform(signed, -Math.ScaleB(1, -e), 0);
            Check(reflected.Cumulants, 0, 3 * mantissa * mantissa, -6 * Math.Pow(mantissa, 3), -6 * Math.Pow(mantissa, 4));
            Near(reflected.Central[3], 21 * Math.Pow(mantissa, 4));
        }
    }

    [Fact]
    public void IndependentPowersAlignBeforeRoundingAndCannotRecoverFromALostScale()
    {
        double x = Math.ScaleB(1.375, -500);
        var small = Describe(-x, -x, -x, 3 * x);
        var large = Describe(Fixture);
        foreach (var sum in new[]
        {
            Distribution.CombineIndependent(small, large, Dependence.Independent),
            Distribution.CombineIndependent(large, small, Dependence.Independent)
        })
        {
            // The small terms are below half an ulp of the corresponding large terms.
            Check(sum.Cumulants, 0, 3, 6, -6);
            Near(sum.Skewness, 2 / Math.Sqrt(3));
            Near(sum.ExcessKurtosis, -2d / 3);
        }
        var mirror = Distribution.CombineIndependent(small, Describe(x, x, x, -3 * x), Dependence.Independent);
        mirror.Cumulants[2].Value.Should().Be(0);
        mirror.Skewness.Value.Should().Be(0);
        Near(mirror.ExcessKurtosis, -1d / 3);
        Check(Distribution.AffineTransform(small, 1, 1).Raw, 1, 1, 1, 1);

        // At the lower binary64 boundary the standard deviation itself is rounded.
        // It cannot support either extrapolating the missing powers or inferring new shape.
        const double q = double.Epsilon;
        var promoted = Distribution.AffineTransform(Describe(-q, -q, -q, 3 * q), Math.ScaleB(1, 1023), 0);
        promoted.StandardDeviation.Reason.Should().Be("Subnormal source deviation");
        promoted.Cumulants.Skip(1).Should().OnlyContain(m => !m.Value.HasValue);
        var low = Describe(-q, q);
        var unavailable = Distribution.CombineIndependent(low, low, Dependence.Independent);
        unavailable.Kurtosis.Value.Should().BeNull();
        unavailable.ExcessKurtosis.Value.Should().BeNull();
        unavailable.ExcessKurtosis.Reason.Should().Be("Underflow");
    }

    [Fact]
    public void RepeatedConvolutionDoesNotAccumulateTheRoundingOfSubnormalFourthPowers()
    {
        const double mantissa = 1.375;
        double x = Math.ScaleB(mantissa, -269);
        var law = Describe(-x, x);
        for (int copies = 1; copies <= 1024; copies *= 2)
        {
            // Independent additions give k4 = -2 n x^4. Round once after multiplying by n.
            double k4 = Math.ScaleB(-2 * copies * Math.Pow(mantissa, 4), -1076);
            law.Cumulants[3].Value.Should().Be(k4);
            Distribution.AffineTransform(law, 1, 0).Cumulants[3].Value.Should().Be(k4);
            Near(law.ExcessKurtosis, -2d / copies);
            if (copies < 1024)
                law = Distribution.CombineIndependent(law, law, Dependence.Independent);
        }

        const double q = double.Epsilon;
        var smallest = Describe(-q, -q, -q, 3 * q);
        var mixed = Distribution.CombineIndependent(smallest, Describe(Fixture), Dependence.Independent);
        Check(mixed.Cumulants, 0, 3, 6, -6);
        Near(mixed.Skewness, 2 / Math.Sqrt(3));
        Near(mixed.ExcessKurtosis, -2d / 3);
    }

    [Fact]
    public void MixedMassesKeepTheFourthCumulantAtTheNormalRangeBoundary()
    {
        static double Unit(double value) => Math.ScaleB(value, -259);
        var x = Distribution.DescribeWeighted([Unit(10000004), Unit(10000020), Unit(10000003)], [9, 16, 11], "USD", "day");
        var y = Distribution.DescribeWeighted([Unit(17), Unit(7), Unit(-10), Unit(-20)], [5, 3, 14, 15], "USD", "day");
        // Rational enumeration of the integer supports gives -2499994465/279936
        // and -9459192456/1874161 before the common fourth-power rescaling.
        double expected = Math.ScaleB(-7333360625881681d / 524645133696d, -1036);
        var combined = Distribution.CombineIndependent(x, y, Dependence.Independent);
        combined.Cumulants[3].Value.Should().BeApproximately(expected, 4 * double.Epsilon);
    }

    [Fact]
    public void RareAdjacentOutcomeHasRepresentableMomentsEvenWhenItsRelativeSpreadIsTiny()
    {
        // The two values differ by 2^448. The second mass is 2^-1074.
        double lower = Math.ScaleB(1, 500);
        var rare = Distribution.DescribeWeighted([lower, Math.BitIncrement(lower)], [1, double.Epsilon], "USD", "day");
        Near(rare.Cumulants[1], Math.ScaleB(1, -178), 0);
        Near(rare.Cumulants[2], Math.ScaleB(1, 270), 0);
        Near(rare.Cumulants[3], Math.ScaleB(1, 718), 0);
        Near(rare.StandardDeviation, Math.ScaleB(1, -89), 0);
        rare.Kurtosis.Status.Should().Be("Unavailable");
        var large = Describe(-1e100, 1e100);
        var sum = Distribution.CombineIndependent(large, large, Dependence.Independent);
        Near(sum.Cumulants[1], 2e200, 0);
        sum.Cumulants[3].Value.Should().BeNull();
        sum.ExcessKurtosis.Value.Should().BeNull();
        Distribution.FromCumulants(4, [1e-130, 0, 0, 0], "USD", "day").Raw[2].Reason.Should().Be("Underflow");
        Assert.Throws<ArithmeticException>(() => Distribution.AffineTransform(Describe(double.Epsilon), 0.25, 0));
    }

    [Fact]
    public void NormalizingBeforeRescalingMustNotEraseRareLosses()
    {
        double loss = Math.ScaleB(1, 250);
        foreach (double w in new[] { double.Epsilon, 3 * double.Epsilon, 7 * double.Epsilon })
        {
            var x = Distribution.DescribeWeighted([loss, 0, 0, 0], [w, 1, 1, 1], "USD", "day");
            // Terms in p^2 are below one ulp here. Scaling w before division
            // preserves w * loss^r / 3 even though w / 3 alone is unrepresentable.
            for (int r = 1; r <= 4; r++)
            {
                var expected = Math.ScaleB(w, 250 * r) / 3;
                Near(x.Raw[r - 1], expected, 0);
                Near(x.Cumulants[r - 1], expected, 0);
            }
            Near(x.StandardDeviation, Math.Sqrt(Math.ScaleB(w, 500) / 3), 0);
            Near(x.Skewness, Math.Sqrt(3) / Math.Sqrt(w), 0);
            x.ExcessKurtosis.Status.Should().Be("Unavailable");
            var identity = Distribution.AffineTransform(x, 1, 0);
            var sum = Distribution.CombineIndependent(x, Describe(0), Dependence.Independent);
            foreach (var transformed in new[] { identity, sum })
            {
                for (int r = 1; r <= 4; r++)
                    Near(transformed.Cumulants[r - 1], Math.ScaleB(w, 250 * r) / 3, 0);
                Near(transformed.Skewness, Math.Sqrt(3) / Math.Sqrt(w), 0);
                transformed.ExcessKurtosis.Value.Should().BeNull();
            }
        }
        var poisson = Distribution.FromCumulants(4, [1e-316, 1e-316, 1e-316, 1e-316], "count", "year");
        Near(poisson.Skewness, 1 / Math.Sqrt(1e-316), 0);
        poisson.ExcessKurtosis.Value.Should().BeNull();
        Assert.Throws<ArgumentException>(() => Distribution.FromCumulants(4,
            [0, 1e-316, 2e-316, 1e-316], "count", "year"));
    }
}
