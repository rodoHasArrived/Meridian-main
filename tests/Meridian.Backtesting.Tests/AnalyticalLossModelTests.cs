using FluentAssertions;
using Meridian.Backtesting.Research;
using Meridian.FSharp.Risk;
using Xunit;

namespace Meridian.Backtesting.Tests;

public sealed class AnalyticalLossModelTests
{
    private static void Check(AnalyticalLossModel model, params double[] expected)
    {
        var theory = model.Theory;
        for (int i = 0; i < 4; i++)
        {
            theory.Cumulants[i].Value.Should().BeApproximately(expected[i], 1e-14 + 1e-12 * Math.Abs(expected[i]));
            theory.Cumulants[i].UnitPower.Should().Be(i + 1);
        }
    }

    [Fact]
    public void FiveLawsHaveIndependentKnownCumulants()
    {
        Check(AnalyticalLossModel.Normal(5, 2), 5, 4, 0, 0);
        Check(AnalyticalLossModel.Bernoulli(0.25), 0.25, 3d / 16, 3d / 32, -3d / 128);
        Check(AnalyticalLossModel.Binomial(100, 0.02), 2, 1.96, 1.8816, 1.729504);
        Check(AnalyticalLossModel.Poisson(3), 3, 3, 3, 3);
        var compound = AnalyticalLossModel.CompoundPoisson(2, [1, 3], [1, 1]);
        Check(compound, 4, 10, 28, 82);
        // Independent Poisson(1) thinnings, with all four count cumulants equal to one.
        Check(compound, [.. Enumerable.Range(1, 4).Select(r => 1 + Math.Pow(3, r))]);
        Check(AnalyticalLossModel.CompoundPoisson(2, [0, 4], [3, 1]), 2, 8, 32, 128);
    }

    [Fact]
    public void BoundariesAreDegenerateRatherThanUndefinedModels()
    {
        Check(AnalyticalLossModel.Bernoulli(0), 0, 0, 0, 0);
        Check(AnalyticalLossModel.Binomial(100, 1), 100, 0, 0, 0);
        Check(AnalyticalLossModel.Binomial(0, 0.5), 0, 0, 0, 0);
        Check(AnalyticalLossModel.Poisson(0), 0, 0, 0, 0);
        Check(AnalyticalLossModel.CompoundPoisson(0, [1], [1]), 0, 0, 0, 0);
        Check(AnalyticalLossModel.Normal(-2, 0), -2, 0, 0, 0);
        AnalyticalLossModel.Bernoulli(1).Theory.Skewness.Value.Should().BeNull();
    }

    [Fact]
    public void InvalidParametersCannotReachComparison()
    {
        foreach (var x in new[] { -1, double.NaN, double.PositiveInfinity })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => AnalyticalLossModel.Normal(0, x));
            Assert.Throws<ArgumentOutOfRangeException>(() => AnalyticalLossModel.Bernoulli(x));
            Assert.Throws<ArgumentOutOfRangeException>(() => AnalyticalLossModel.Poisson(x));
            Assert.ThrowsAny<ArgumentException>(() => AnalyticalLossModel.CompoundPoisson(1, [x], [1]));
            Assert.ThrowsAny<ArgumentException>(() => AnalyticalLossModel.CompoundPoisson(1, [1], [x]));
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => AnalyticalLossModel.Binomial(-1, 0.2));
        Assert.Throws<ArgumentOutOfRangeException>(() => AnalyticalLossModel.Binomial(1, 1.01));
        Assert.Throws<ArgumentException>(() => AnalyticalLossModel.Normal(double.NaN, 1));
        Assert.Throws<ArgumentException>(() => AnalyticalLossModel.CompoundPoisson(1, [1], [0]));
        Assert.Throws<ArgumentException>(() => AnalyticalLossModel.CompoundPoisson(1, [1, 2], [1]));
        Assert.Throws<ArgumentException>(() => AnalyticalLossModel.CompoundPoisson(1, [], []));
        Assert.Throws<ArithmeticException>(() => AnalyticalLossModel.CompoundPoisson(double.Epsilon, [0.1], [1]));
        var huge = Distribution.FromCumulants(4, [double.MaxValue, 1, 0, 0], "USD", "day");
        Assert.Throws<ArithmeticException>(() => LossModelComparison.CompareExact(huge, huge));
    }

    [Fact]
    public void CreditMatchesEnumerationOfOneHundredIndependentBorrowers()
    {
        var model = AnalyticalLossModel.Credit();
        var theory = model.Theory;
        theory.Unit.Should().Be("USD");
        theory.Horizon.Should().Be("one year");
        theory.Cumulants[0].Value.Should().Be(120_000);
        theory.Cumulants[1].Value.Should().BeApproximately(7_056_000_000, 1e-5);
        theory.StandardDeviation.Value.Should().BeApproximately(84_000, 1e-9);
        theory.Skewness.Value.Should().BeApproximately(0.96 / 1.4, 1e-12);
        theory.ExcessKurtosis.Value.Should().BeApproximately(0.8824 / 1.96, 1e-12);

        // Direct probability mass function C(100,k) p^k (1-p)^(100-k), no moment conversion.
        double[] mass = new double[101];
        double choose = 1;
        for (int k = 0; k <= 100; k++)
        {
            mass[k] = choose * Math.Pow(0.02, k) * Math.Pow(0.98, 100 - k);
            choose *= (100d - k) / (k + 1);
        }
        mass.Sum().Should().BeApproximately(1, 1e-14);
        double mean = mass.Select((p, k) => p * k * 60_000).Sum();
        double Central(int r) => mass.Select((p, k) => p * Math.Pow(k * 60_000 - mean, r)).Sum();
        double v = Central(2);
        mean.Should().BeApproximately(120_000, 1e-8);
        v.Should().BeApproximately(7_056_000_000, 1e-4);
        (Central(3) / Math.Pow(v, 1.5)).Should().BeApproximately(0.96 / 1.4, 1e-12);
        (Central(4) / (v * v) - 3).Should().BeApproximately(0.8824 / 1.96, 1e-12);

        // One common event triggering all defaults has the same mean but 100 times the variance.
        var common = Distribution.DescribeWeighted([0, 6_000_000], [98, 2], "USD", "one year");
        common.Cumulants[0].Value.Should().BeApproximately(mean, 1e-8);
        common.Cumulants[1].Value.Should().BeApproximately(100 * v, 0.01);
    }
}
