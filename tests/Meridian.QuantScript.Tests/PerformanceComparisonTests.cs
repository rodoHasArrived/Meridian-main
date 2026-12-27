namespace Meridian.QuantScript.Tests;

public sealed class PerformanceComparisonTests
{
    private static ReturnSeries Series(params double[] values)
        => new("fund", ReturnKind.Arithmetic,
            values.Select((value, i) => new ReturnPoint(new DateOnly(2020, 1, 1).AddDays(i), value)).ToArray());

    [Fact]
    public void Compound_and_benchmark_statistics_have_explicit_units()
    {
        var comparison = Series(0.2, -0.2, 0.3).CompareWith(Series(0, 0.01, 0.02), 3);
        comparison.Count.Should().Be(3);
        comparison.ArithmeticMean.Should().BeApproximately(0.1, 1e-12);
        comparison.GeometricMean.Should().BeApproximately(Math.Cbrt(1.248) - 1, 1e-12);
        comparison.Cagr!.Value.Should().BeApproximately(0.248, 1e-12);
        comparison.BenchmarkReturn.Should().BeApproximately(0.0302, 1e-12);
        comparison.ActiveReturn.Should().BeApproximately(0.2178, 1e-12);
        comparison.AnnualVolatility!.Value.Should().BeApproximately(Math.Sqrt(0.07 * 3), 1e-12);
        comparison.AnnualAlpha!.Value.Should().BeApproximately(0.15, 1e-12);
        comparison.Beta!.Value.Should().BeApproximately(5, 1e-12);
        comparison.Correlation!.Value.Should().BeApproximately(0.0005 / (Math.Sqrt(0.07) * 0.01), 1e-12);
        comparison.AnnualTrackingError!.Value.Should().BeApproximately(Math.Sqrt((0.11 * 0.11 + 0.30 * 0.30 + 0.19 * 0.19) * 1.5), 1e-12);
        comparison.InformationRatio!.Value.Should().BeApproximately(0.27 / comparison.AnnualTrackingError.Value, 1e-12);
        comparison.Omega.Should().Be(2.5);
        comparison.DownsideDeviation.Should().Be(0.2);
        comparison.UlcerIndex.Should().BeApproximately(0.2 / Math.Sqrt(3), 1e-12);
        comparison.LongestUnderwaterPeriods.Should().Be(1);
        comparison.RecoveryPeriods.Should().Be(1);
        comparison.Calmar!.Value.Should().BeApproximately(1.24, 1e-12);
    }

    [Fact]
    public void Invalid_series_do_not_silently_discard_missing_periods_or_invent_ratios()
    {
        var flat = Series(0, 0);
        var result = flat.CompareWith(flat);
        result.Sharpe.Should().BeNull();
        result.Sortino.Should().BeNull();
        result.Beta.Should().BeNull();
        result.Correlation.Should().BeNull();
        result.InformationRatio.Should().BeNull();
        result.RecoveryPeriods.Should().BeNull();
        var shifted = new ReturnSeries("x", ReturnKind.Arithmetic, flat.Points.Reverse().ToArray());
        Assert.Throws<ArgumentException>(() => flat.CompareWith(shifted));
        Assert.Throws<ArgumentException>(() => flat.CompareWith(Series(0)));
        Assert.Throws<ArgumentException>(() => flat.CompareWith(Series(0, double.NaN)));
        Assert.Throws<ArgumentException>(() => flat.CompareWith(Series(0, -1.01)));
        Assert.Throws<ArgumentException>(() => flat.CompareWith(new ReturnSeries("x", ReturnKind.Log, flat.Points)));
        Assert.Throws<ArgumentOutOfRangeException>(() => flat.RollingComparison(flat, 3));
    }

    [Fact]
    public void Rounding_noise_does_not_hide_a_recovery_or_create_an_information_ratio()
    {
        var recovered = Series(-0.05, 5.0 / 95.0, 0).CompareWith(Series(0, 0, 0));
        recovered.RecoveryPeriods.Should().Be(1);
        recovered.LongestUnderwaterPeriods.Should().Be(1);
        foreach (var active in new[]
        {
            Series(0.03, 0.02).CompareWith(Series(0.02, 0.01)),
            Series(0.02, 0.03).CompareWith(Series(0.01, 0.02))
        })
        {
            active.InformationRatio.Should().BeNull();
            active.AnnualTrackingError.Should().Be(0);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(60)]
    public void Rolling_results_match_independent_windows_even_after_a_total_loss(int window)
    {
        var rng = new Random(12341);
        var x = Enumerable.Range(0, 400).Select(i => i == 21 ? -1.0 : rng.NextDouble() * 0.2 - 0.1).ToArray();
        var y = Enumerable.Range(0, 400).Select(i => i < 80 ? 0.0 : rng.NextDouble() * 0.1).ToArray();
        var fund = Series(x);
        var rolling = fund.RollingComparison(Series(y), window);
        rolling.Count.Should().Be(x.Length - window + 1);
        for (int i = 0; i < rolling.Count; i++)
        {
            var a = x[i..(i + window)];
            var b = y[i..(i + window)];
            var expected = a.Aggregate(1.0, (wealth, r) => wealth * (1 + r)) - 1.0;
            rolling[i].CumulativeReturn.Should().BeApproximately(expected, 1e-12);
            rolling[i].Date.Should().Be(fund.Points[i + window - 1].Date);
            if (window == 1 || b.All(number => number == 0))
            {
                rolling[i].Correlation.Should().BeNull();
                continue;
            }
            double ma = a.Average(), mb = b.Average();
            var cross = a.Zip(b, (asset, index) => (asset - ma) * (index - mb)).Sum();
            var norm = Math.Sqrt(a.Sum(v => Math.Pow(v - ma, 2)) * b.Sum(v => Math.Pow(v - mb, 2)));
            rolling[i].Correlation!.Value.Should().BeApproximately(cross / norm, 1e-11);
        }
    }
}
