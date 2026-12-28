namespace Meridian.QuantScript.Tests;

public sealed class PortfolioAlignmentTests
{
    private static readonly DateOnly Start = new(2025, 1, 1);

    private static PriceSeries Prices(string symbol, params decimal?[] closes) =>
        new(symbol, closes.Select((price, day) => (price, day)).Where(x => x.price.HasValue)
            .Select(x => new PriceBar(Start.AddDays(x.day), 0, 0, 0, x.price!.Value, 0)).ToArray());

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
    public void InsufficientOrConstantReturns_DoNotInventRiskEstimates()
    {
        var a = Prices("A", 100, 100, 100);
        var b = Prices("B", 0, 100, 110);
        var portfolio = PortfolioBuilder.EqualWeight(a, b);
        portfolio.Coverage.Observations.Should().Be(1);
        portfolio.Invoking(p => p.CovarianceMatrix()).Should().Throw<InvalidOperationException>();
        var flat = PortfolioBuilder.EqualWeight(a);
        flat.CovarianceMatrix()[0, 0].Should().Be(0);
        flat.Invoking(p => p.CorrelationMatrix()).Should().Throw<InvalidOperationException>();
    }
}
