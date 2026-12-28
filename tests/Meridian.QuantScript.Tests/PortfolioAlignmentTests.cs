namespace Meridian.QuantScript.Tests;

public sealed class PortfolioAlignmentTests
{
    private static readonly DateOnly Start = new(2025, 1, 1);

    private static PriceSeries Prices(string symbol, params decimal?[] closes) =>
        new(symbol, closes.Select((price, day) => (price, day)).Where(x => x.price.HasValue)
            .Select(x => new PriceBar(Start.AddDays(x.day), 0, 0, 0, x.price!.Value, 0)).ToArray());

    [Fact]
    public void Optimizers_IgnoreUnmatchedExtremeReturns_ProduceKnownMinimumVarianceWeights()
    {
        static void Check(PortfolioResult portfolio, int observations, double expectedVariance)
        {
            portfolio.Coverage.Observations.Should().Be(observations);
            portfolio.Weights["A"].Should().BeApproximately(2d / 3, 1e-6);
            portfolio.Weights["B"].Should().BeApproximately(1d / 3, 1e-6);
            var points = portfolio.Returns().Points;
            var mean = points.Average(p => p.Value);
            var variance = points.Sum(p => Math.Pow(p.Value - mean, 2)) / (observations - 1);
            variance.Should().BeApproximately(expectedVariance, 1e-12);
        }

        foreach (var (firstA, lastB) in new[] { (10m, 960m), (500m, 960m), (10m, 12m) })
        {
            // The two shared returns vanish when 0.1w = 0.2(1 - w).
            var a = Prices("A", firstA, 100, 110, 99);
            var b = Prices("B", null, 100, 80, 96, lastB);
            Check(PortfolioBuilder.EfficientFrontier(new() { TargetReturn = -1 }, a, b), 2, 0);

            var hedge = PortfolioBuilder.MinimumVariance(new(), a, b);
            hedge.IsUsable.Should().BeTrue(hedge.ToString());
            hedge.Observations.Should().Be(2);
            hedge.Result.Variance.Should().Be(0);
            hedge.Result.Optimization.Verification!.Optimality!.RelativeGap.Should().Be(0);
            Check(hedge.Portfolio!, 2, 0);

            // A common +3% interval keeps the weights but gives [0, 0, 0.03] positive variance.
            var minimum = PortfolioBuilder.MinimumVariance(new(),
                Prices("A", firstA, 100, 110, 99, 101.97m),
                Prices("B", null, 100, 80, 96, 98.88m, lastB));
            minimum.IsUsable.Should().BeTrue(minimum.ToString());
            minimum.Observations.Should().Be(3);
            minimum.Result.Variance.Should().BeApproximately(0.0003, 1e-12);
            Check(minimum.Portfolio!, 3, 0.0003);
        }
    }

    [Fact]
    public void OffsetHistories_UseMatchingIntervalsAndSeriesOrder()
    {
        // Both histories have returns +10%, -10%, +10%. On their overlap they are opposites.
        var a = Prices("A", 100, 110, 99, 108.9m);
        var b = Prices("B", null, 100, 110, 99, 108.9m);
        var weights = new Dictionary<string, double> { ["B"] = 0.25, ["A"] = 0.75 };
        var portfolio = PortfolioBuilder.CustomWeight(weights, a, b);
        portfolio.Coverage.Should().Be(new PortfolioCoverage(2, 2, Start.AddDays(1), Start.AddDays(3)));
        portfolio.Symbols.Should().Equal("A", "B");
        var covariance = portfolio.CovarianceMatrix();
        covariance[0, 0].Should().BeApproximately(0.02, 1e-14);
        covariance[0, 1].Should().BeApproximately(-0.02, 1e-14);
        covariance[0, 1].Should().Be(covariance[1, 0]);
        portfolio.CorrelationMatrix()[0, 1].Should().BeApproximately(-1, 1e-14);
        var points = portfolio.Returns().Points;
        points.Select(p => p.Date).Should().Equal(Start.AddDays(2), Start.AddDays(3));
        var sampleVariance = Math.Pow(points[1].Value - points[0].Value, 2) / 2;
        var quadratic = 0.75 * 0.75 * covariance[0, 0] + 2 * 0.75 * 0.25 * covariance[0, 1] + 0.25 * 0.25 * covariance[1, 1];
        quadratic.Should().BePositive().And.BeApproximately(sampleVariance, 1e-14);
        portfolio.Returns().AnnualizedVolatility().Should().BeApproximately(Math.Sqrt(252 * quadratic), 1e-14);
        portfolio.SharpeRatio().Should().BeApproximately(-0.04 / Math.Sqrt(252 * quadratic), 1e-12);

        using var queue = new PlotQueue();
        var previous = PlotQueue.Current;
        try
        {
            PlotQueue.Current = queue;
            portfolio.PlotHeatmap();
            var heatmap = queue.DrainRemaining().Single();
            heatmap.HeatmapLabels.Should().Equal("A", "B");
            heatmap.HeatmapData![1][0].Should().BeApproximately(-1, 1e-14);
        }
        finally
        {
            PlotQueue.Current = previous;
        }
    }

    [Fact]
    public void MissingSession_DropsBothAdjacentIntervalsEvenWhenEndDatesMatch()
    {
        var a = Prices("A", 100, 110, 99, 99, 99, 99);
        var b = Prices("B", 100, 110, 99, null, 999, 999);
        var portfolio = PortfolioBuilder.EqualWeight(a, b);
        portfolio.Coverage.Observations.Should().Be(3);
        portfolio.Coverage.ExcludedIntervals.Should().Be(2);
        portfolio.Coverage.HasInternalGaps.Should().BeTrue();
        portfolio.Invoking(p => p.Drawdowns()).Should().Throw<InvalidOperationException>();
        portfolio.Returns().Points.Select(p => p.Date).Should().Equal(Start.AddDays(1), Start.AddDays(2), Start.AddDays(5));
        portfolio.CorrelationMatrix()[1, 0].Should().BeApproximately(1, 1e-14);
        PortfolioBuilder.MinimumVariance(new(), a, b).Observations.Should().Be(3);
    }

    [Fact]
    public void ConstantGrowthAtDecimalPrices_DoesNotManufactureCorrelation()
    {
        var a = Prices("A", 100, 110, 121, 133.10m);
        var b = Prices("B", 100, 101, 102.01m, 92.8291m);
        var portfolio = PortfolioBuilder.EqualWeight(a, b);
        portfolio.CovarianceMatrix()[0, 0].Should().Be(0);
        portfolio.Invoking(p => p.CorrelationMatrix()).Should().Throw<InvalidOperationException>();
        a.DailyReturns().Points.Select(p => p.Value).Should().Equal(0.1, 0.1, 0.1);
        a.RollingReturns(1).Points.Should().Equal(a.DailyReturns().Points);
        var constant = PortfolioBuilder.EqualWeight(a);
        constant.Returns().AnnualizedVolatility().Should().Be(0);
        constant.Invoking(p => p.SharpeRatio()).Should().Throw<InvalidOperationException>();
        b.DailyReturns().Beta(a.DailyReturns()).Should().Be(0);
    }

    [Fact]
    public void Sharpe_IgnoresRoundoffInConstantWeightedReturnsWithoutHidingSmallChanges()
    {
        var a = Prices("A", 100, 110, 126.5m);
        var b = Prices("B", 100, 120, 138);
        // 0.5 * (0.1 + 0.2) and 0.5 * (0.15 + 0.15) are both 15%.
        var constant = PortfolioBuilder.EqualWeight(a, b);
        constant.Invoking(p => p.SharpeRatio(0)).Should().Throw<InvalidOperationException>();
        var tiny = PortfolioBuilder.EqualWeight(Prices("T", 1m, 1.0000000000001m, 1m));
        tiny.SharpeRatio(0).Should().BeApproximately(0, 1e-10);
    }

    [Fact]
    public void EqualRates_AreIndependentOfPriceScaleAndTrailingZeros()
    {
        var growth = Prices("A", 1m, 1.03m, 1.0609000000000000000000000m);
        var tiny = Prices("B", 11m, 11.0000000000011m, 11.00000000000220000000000011m);
        growth.DailyReturns().Points.Select(p => p.Value).Should().Equal(0.03, 0.03);
        tiny.DailyReturns().Points.Select(p => p.Value).Should().Equal(1e-13, 1e-13);
        var covariance = PortfolioBuilder.EqualWeight(growth, tiny).CovarianceMatrix();
        covariance[0, 0].Should().Be(0);
        covariance[1, 1].Should().Be(0);
    }

    [Fact]
    public void ExtremePriceRatios_RetainRepresentableReturns()
    {
        var precise = Prices("A", 50000000000000000000000000000m, 50000000000000000000000000001m);
        precise.DailyReturns().Points.Single().Value.Should().BeApproximately(2e-29, 1e-43);
        var large = Prices("B", 1e-28m, 1e28m, -1e28m);
        var returns = PortfolioBuilder.EqualWeight(large).Returns().Points;
        returns[0].Value.Should().BeApproximately(1e56, 1e42);
        returns[1].Value.Should().Be(-2);
    }

    [Fact]
    public void UnequalHistories_UseTheSameVarianceSampleAsCovariance()
    {
        // With one extra zero return on B, using B's entire history for its
        // variance would inflate the two-observation correlation to sqrt(2).
        var portfolio = PortfolioBuilder.EqualWeight(
            Prices("A", 100, 110, 99), Prices("B", 100, 110, 99, 99));
        portfolio.Coverage.Observations.Should().Be(2);
        portfolio.Coverage.ExcludedIntervals.Should().Be(1);
        portfolio.CorrelationMatrix()[0, 1].Should().BeApproximately(1, 1e-14);
    }

    [Fact]
    public void InsufficientOrConstantReturns_DoNotInventRiskEstimates()
    {
        var a = Prices("A", 100, 100, 100);
        var b = Prices("B", 0, 100, 110);
        var portfolio = PortfolioBuilder.EqualWeight(a, b);
        portfolio.Coverage.Observations.Should().Be(1);
        portfolio.Invoking(p => p.CovarianceMatrix()).Should().Throw<InvalidOperationException>();
        portfolio.Invoking(p => p.SharpeRatio()).Should().Throw<InvalidOperationException>();
        var flat = PortfolioBuilder.EqualWeight(a);
        flat.CovarianceMatrix()[0, 0].Should().Be(0);
        flat.Invoking(p => p.CorrelationMatrix()).Should().Throw<InvalidOperationException>();
    }
}
