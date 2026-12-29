namespace Meridian.QuantScript.Tests;

public sealed class StatisticsEngineTests
{
    [Fact]
    public void ShapeUsesCorrectedSampleSkewAndExcess()
    {
        var values = BuildReturns([-1, -1, -1, 3]);
        values.Skewness().Should().BeApproximately(2, 1e-12);
        values.Kurtosis().Should().BeApproximately(4, 1e-12);
        BuildReturns([7, 7, 7, 7]).Kurtosis().Should().Be(0);
        BuildReturns([]).Skewness().Should().Be(0);
    }

    private static ReturnSeries BuildReturns(IReadOnlyList<double> values)
    {
        var pts = values.Select((v, i) =>
            new ReturnPoint(DateOnly.FromDateTime(DateTime.Today.AddDays(i)), v)).ToList();
        return new ReturnSeries("T", ReturnKind.Arithmetic, pts);
    }

    // ── Sharpe ──────────────────────────────────────────────────────────────

    [Fact]
    public void Sharpe_ZeroReturns_ReturnsZero()
    {
        var r = BuildReturns(Enumerable.Repeat(0.0, 252).ToList());
        r.SharpeRatio(0).Should().BeApproximately(0, 1e-6);
    }

    [Fact]
    public void Sharpe_PositiveConstantReturns_Positive()
    {
        var r = BuildReturns(Enumerable.Repeat(0.001, 252).ToList());
        r.SharpeRatio(0).Should().BePositive();
    }

    [Fact]
    public void Sharpe_EmptySeries_ReturnsZero()
    {
        var r = new ReturnSeries("X", ReturnKind.Arithmetic, []);
        r.SharpeRatio().Should().Be(0);
    }

    // ── Sortino ─────────────────────────────────────────────────────────────

    [Fact]
    public void Sortino_AllPositive_ReturnsPositiveInfinity()
    {
        var r = BuildReturns(Enumerable.Repeat(0.002, 100).ToList());
        r.SortinoRatio(0).Should().Be(double.PositiveInfinity);
    }

    // ── Volatility ───────────────────────────────────────────────────────────

    [Fact]
    public void AnnualizedVolatility_SingleValue_ReturnsZero()
    {
        var r = BuildReturns([0.01]);
        r.AnnualizedVolatility().Should().Be(0);
    }

    [Fact]
    public void AnnualizedVolatility_KnownDailyVol_ApproximatesAnnual()
    {
        var rng = new Random(42);
        var returns = Enumerable.Range(0, 252)
            .Select(_ => 0.01 * (rng.NextDouble() * 2 - 1))
            .ToList();
        var r = BuildReturns(returns);
        r.AnnualizedVolatility().Should().BeInRange(0, 1.0);
    }

    // ── Drawdown ─────────────────────────────────────────────────────────────

    [Fact]
    public void MaxDrawdown_MonotonicallyIncreasing_IsZero()
    {
        var r = BuildReturns(Enumerable.Repeat(0.01, 50).ToList());
        r.MaxDrawdown().Should().BeApproximately(0, 1e-9);
    }

    [Fact]
    public void MaxDrawdown_SingleLargeDrop_IsNegative()
    {
        var values = Enumerable.Repeat(0.01, 20).ToList<double>();
        values.Add(-0.5);
        var r = BuildReturns(values);
        r.MaxDrawdown().Should().BeLessThan(0);
    }

    // ── Beta / Alpha ─────────────────────────────────────────────────────────

    [Fact]
    public void Beta_IdenticalSeries_IsOne()
    {
        var vals = Enumerable.Range(0, 50).Select(i => (double)i * 0.001 - 0.025).ToList();
        var r = BuildReturns(vals);
        var bm = BuildReturns(vals);
        r.Beta(bm).Should().BeApproximately(1.0, 1e-9);
    }

    [Fact]
    public void Correlation_IdenticalSeries_IsOne()
    {
        var vals = Enumerable.Range(0, 50).Select(i => (double)i * 0.001 - 0.025).ToList();
        var r = BuildReturns(vals);
        var bm = BuildReturns(vals);
        r.Correlation(bm).Should().BeApproximately(1.0, 1e-9);
    }

    [Fact]
    public void Correlation_OppositeSign_IsNegativeOne()
    {
        var vals = Enumerable.Range(0, 50).Select(i => (double)i * 0.001).ToList();
        var r = BuildReturns(vals);
        var neg = BuildReturns(vals.Select(v => -v).ToList());
        r.Correlation(neg).Should().BeApproximately(-1.0, 1e-9);
    }

    // ── Skewness ─────────────────────────────────────────────────────────────

    [Fact]
    public void Skewness_SymmetricData_NearZero()
    {
        var vals = Enumerable.Range(-20, 41).Select(i => (double)i / 100).ToList();
        var r = BuildReturns(vals);
        r.Skewness().Should().BeApproximately(0, 1e-6);
    }

    // ── Rolling statistics ────────────────────────────────────────────────────

    [Fact]
    public void RollingMean_WindowEqualsCount_ReturnsMeanForLastElement()
    {
        var vals = Enumerable.Range(1, 10).Select(i => (double)i / 100).ToList();
        var r = BuildReturns(vals);
        var rolling = r.RollingMean(10);
        rolling.Points[^1].Value.Should().BeApproximately(vals.Average(), 1e-9);
    }

    [Fact]
    public void DrawdownSeries_Length_EqualsPeriods()
    {
        var r = BuildReturns(Enumerable.Range(0, 20).Select(i => 0.001 * i - 0.01).ToList());
        r.DrawdownSeries().Count.Should().Be(20);
    }

    [Theory]
    [InlineData(1292)]
    [InlineData(1293)]
    [InlineData(46342)]
    [InlineData(46343)]
    public void SingleOutlier_HasKnownAdjustedMoments(int count)
    {
        var values = new double[count];
        values[^1] = 1;
        var returns = BuildReturns(values);
        returns.Skewness().Should().BeApproximately(Math.Sqrt(count), 1e-8);
        returns.Kurtosis().Should().BeApproximately(count, 1e-6);
    }

    [Theory]
    [InlineData(0.01)]
    [InlineData(1e-200)]
    [InlineData(1e200)]
    public void BalancedReturns_HaveScaleIndependentExcessKurtosis(double size)
    {
        var returns = BuildReturns(Enumerable.Range(0, 2520).Select(i => i % 2 == 0 ? -size : size).ToArray());
        returns.Skewness().Should().BeApproximately(0, 1e-12);
        returns.Kurtosis().Should().BeApproximately(-2.001589193484307, 1e-12);
    }
}
