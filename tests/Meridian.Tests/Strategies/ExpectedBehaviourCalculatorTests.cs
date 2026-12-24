using FluentAssertions;
using Meridian.Backtesting.Sdk;
using Meridian.Strategies.Promotions;
using Xunit;

namespace Meridian.Tests.Strategies;

/// <summary>
/// The envelope arithmetic, worked by hand: trade matching, percentiles, band placement and the
/// insufficient-sample state.
/// </summary>
public sealed class ExpectedBehaviourCalculatorTests
{
    private static readonly DateTimeOffset Monday = new(2026, 1, 5, 15, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ReconstructTrades_MatchesLongAndShortLotsFirstInFirstOut()
    {
        var fills = new[]
        {
            Fill("SPY", 10, 100m, 1m, Monday),
            Fill("SPY", 10, 110m, 1m, Monday.AddHours(1)),
            // Sells 15: closes the first lot (10 @ 100) and half of the second (5 @ 110).
            Fill("SPY", -15, 120m, 1.5m, Monday.AddHours(4)),
            // Short 10 @ 50, covered at 45.
            Fill("QQQ", -10, 50m, 0m, Monday),
            Fill("QQQ", 10, 45m, 0m, Monday.AddHours(2))
        };

        var trades = ExpectedBehaviourCalculator.ReconstructTrades(fills);

        trades.Should().HaveCount(3);
        var spy = trades.Where(trade => trade.Symbol == "SPY").ToArray();
        // Long 10: gross (120-100)*10 = 200, costs 0.1*10 + 0.1*10 = 2, entry 1,000 -> 1,980 bps.
        spy[0].ReturnBps.Should().Be(1_980m);
        spy[0].Holding.Should().Be(TimeSpan.FromHours(4));
        // Long 5: gross (120-110)*5 = 50, costs (0.1+0.1)*5 = 1, entry 550 -> 49/550 = 890.909... bps.
        spy[1].ReturnBps.Should().BeApproximately(890.9091m, 0.0001m);
        spy[1].Holding.Should().Be(TimeSpan.FromHours(3));
        // Short 10: gross (50-45)*10 = 50 on entry 500 -> 1,000 bps.
        trades.Single(trade => trade.Symbol == "QQQ").ReturnBps.Should().Be(1_000m);
    }

    [Fact]
    public void ReconstructTrades_AReversingFillOpensTheRemainderOnTheOtherSide()
    {
        var trades = ExpectedBehaviourCalculator.ReconstructTrades(
        [
            Fill("SPY", 10, 100m, 0m, Monday),
            Fill("SPY", -20, 90m, 0m, Monday.AddDays(1)),
            Fill("SPY", 10, 80m, 0m, Monday.AddDays(2))
        ]);

        // Long 10 closed at 90: -1,000 bps. Short 10 opened at 90, covered at 80: 100/900 = 1,111.1 bps.
        trades.Should().HaveCount(2);
        trades[0].ReturnBps.Should().Be(-1_000m);
        trades[1].ReturnBps.Should().BeApproximately(1_111.1111m, 0.0001m);
    }

    [Fact]
    public void Quantiles_InterpolateBetweenRankedValues()
    {
        var quantiles = ExpectedBehaviourCalculator.Quantiles([1m, 2m, 3m, 4m, 5m]);

        quantiles.Should().Be(new BehaviourQuantiles(1.2m, 2m, 3m, 4m, 4.8m));
        ExpectedBehaviourCalculator.Quantiles([]).Should().BeNull();
        ExpectedBehaviourCalculator.Quantiles([7m]).Should().Be(new BehaviourQuantiles(7m, 7m, 7m, 7m, 7m));
    }

    [Theory]
    [InlineData(-1, ExpectedBehaviourTokens.BandBelowP5)]
    [InlineData(0, ExpectedBehaviourTokens.BandP5ToP25)]
    [InlineData(10, ExpectedBehaviourTokens.BandP25ToP75)]
    [InlineData(30, ExpectedBehaviourTokens.BandP25ToP75)]
    [InlineData(31, ExpectedBehaviourTokens.BandP75ToP95)]
    [InlineData(40, ExpectedBehaviourTokens.BandP75ToP95)]
    [InlineData(41, ExpectedBehaviourTokens.BandAboveP95)]
    public void Place_PutsAValueInItsEnvelopeBand(int value, string expected)
    {
        var envelope = new BehaviourQuantiles(0m, 10m, 20m, 30m, 40m);

        ExpectedBehaviourCalculator.Place(value, envelope).Should().Be(expected);
    }

    [Fact]
    public void Compare_PlacesARealizedRunThatMatchesItsResearch()
    {
        var research = PromotionServiceTests.RoundTripResult(trades: 30, winningEvery: 3);
        var envelope = ExpectedBehaviourCalculator.Build(
            ExpectedBehaviourEnvelopeBasis.WalkForwardOutOfSample, ["wf-test-1"], "wf1-report", [research], Monday);

        var comparison = ExpectedBehaviourCalculator.Compare(envelope, research.Fills, research.Snapshots);

        envelope.IsInSample.Should().BeFalse();
        comparison.EnvelopeIsInSample.Should().BeFalse();
        var trades = comparison.Measures.Single(m => m.Measure == ExpectedBehaviourTokens.MeasureTradeReturnBps);
        trades.Status.Should().Be(ExpectedBehaviourTokens.StatusPlaced);
        trades.Realized.Should().Be(-120m);
        trades.Band.Should().Be(ExpectedBehaviourTokens.BandP25ToP75);
        trades.RealizedBelowP5Fraction.Should().Be(0m);
        trades.RealizedAboveP95Fraction.Should().Be(0m);
        var hitRate = comparison.Measures.Single(m => m.Measure == ExpectedBehaviourTokens.MeasureHitRate);
        hitRate.Status.Should().Be(ExpectedBehaviourTokens.StatusPlaced);
        hitRate.Realized.Should().Be(hitRate.Expected);
        hitRate.Band.Should().BeNull("a single figure is stated beside the envelope, never banded");
        comparison.Measures.Single(m => m.Measure == ExpectedBehaviourTokens.MeasureDailyReturnBps).RealizedSampleSize
            .Should().Be(29, "the first day-end has no prior day to return against");
    }

    [Fact]
    public void Compare_RealizedLossesBelowTheEnvelopeFallBelowP5()
    {
        var research = PromotionServiceTests.RoundTripResult(trades: 30, winningEvery: 3);
        var envelope = ExpectedBehaviourCalculator.Build(
            ExpectedBehaviourEnvelopeBasis.InSampleBacktest, ["bt-1"], null, [research], Monday);
        // 25 realized trades, every one exiting at $90: -1,000 bps less 20 bps of commissions.
        var realized = Enumerable.Range(0, 25).SelectMany(index => new[]
        {
            Fill("SPY", 10, 100m, 1m, Monday.AddDays(2 * index)),
            Fill("SPY", -10, 90m, 1m, Monday.AddDays(2 * index + 1))
        }).ToArray();

        var comparison = ExpectedBehaviourCalculator.Compare(envelope, realized, []);

        var trades = comparison.Measures.Single(m => m.Measure == ExpectedBehaviourTokens.MeasureTradeReturnBps);
        trades.Status.Should().Be(ExpectedBehaviourTokens.StatusPlaced);
        trades.Realized.Should().Be(-1_020m);
        trades.Band.Should().Be(ExpectedBehaviourTokens.BandBelowP5);
        trades.RealizedBelowP5Fraction.Should().Be(1m);
        comparison.EnvelopeIsInSample.Should().BeTrue();
        comparison.Measures.Single(m => m.Measure == ExpectedBehaviourTokens.MeasureDailyReturnBps).Status
            .Should().Be(ExpectedBehaviourTokens.StatusUnavailable, "no realized day-end was retained");
    }

    [Fact]
    public void Compare_BelowTheMinimumSample_IsInsufficientAndPlacesNothing()
    {
        var research = PromotionServiceTests.RoundTripResult(trades: 30, winningEvery: 3);
        var envelope = ExpectedBehaviourCalculator.Build(
            ExpectedBehaviourEnvelopeBasis.InSampleBacktest, ["bt-1"], null, [research], Monday);
        var realized = PromotionServiceTests.RoundTripResult(trades: 19, winningEvery: 3);

        var comparison = ExpectedBehaviourCalculator.Compare(envelope, realized.Fills, realized.Snapshots);

        comparison.Measures.Where(m => m.Measure != ExpectedBehaviourTokens.MeasureCommissionCostBps).Should().OnlyContain(measure =>
            measure.Status == ExpectedBehaviourTokens.StatusInsufficientSample && measure.Band == null);
        // Commission cost rests on fills, and 38 fills clear the minimum.
        comparison.Measures.Single(m => m.Measure == ExpectedBehaviourTokens.MeasureCommissionCostBps).Status
            .Should().Be(ExpectedBehaviourTokens.StatusPlaced);
        comparison.Measures.Single(m => m.Measure == ExpectedBehaviourTokens.MeasureTradeReturnBps).Detail
            .Should().Contain("19 realized").And.Contain("at least 20");
        // An envelope that itself rests on too few trades is insufficient too, however long the realized run.
        var thinEnvelope = ExpectedBehaviourCalculator.Build(
            ExpectedBehaviourEnvelopeBasis.InSampleBacktest, ["bt-2"], null,
            [PromotionServiceTests.RoundTripResult(trades: 4, winningEvery: 2)], Monday);
        ExpectedBehaviourCalculator.Compare(thinEnvelope, research.Fills, research.Snapshots).Measures
            .Single(m => m.Measure == ExpectedBehaviourTokens.MeasureTradeReturnBps).Status
            .Should().Be(ExpectedBehaviourTokens.StatusInsufficientSample);
    }

    [Fact]
    public void Build_WithNoFills_RecordsNoTradeFigures()
    {
        var empty = PromotionServiceTests.RoundTripResult(trades: 0, winningEvery: 1);

        var envelope = ExpectedBehaviourCalculator.Build(
            ExpectedBehaviourEnvelopeBasis.InSampleBacktest, ["bt-empty"], null, [empty], Monday);

        envelope.TradeCount.Should().Be(0);
        envelope.TradeReturnBps.Should().BeNull();
        envelope.HitRate.Should().BeNull();
        envelope.CommissionCostBps.Should().BeNull();
    }

    private static FillEvent Fill(string symbol, long quantity, decimal price, decimal commission, DateTimeOffset at) =>
        new(Guid.NewGuid(), Guid.NewGuid(), symbol, quantity, price, commission, at);
}
