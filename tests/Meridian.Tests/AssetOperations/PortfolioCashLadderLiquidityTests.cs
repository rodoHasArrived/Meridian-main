using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.AssetOperations;
using Meridian.Instruments.AssetOperations;

namespace Meridian.Tests.AssetOperations;

public sealed class PortfolioCashLadderLiquidityTests
{
    private static readonly DateOnly Start = new(2026, 12, 1);

    private static PortfolioCapitalActivityDto Flow(int day, decimal amount, string currency = "USD") =>
        new(Guid.Empty, amount < 0 ? "Redemption" : "Contribution", Start.AddDays(day - 1),
            Math.Abs(amount), currency, "Synthetic", $"day-{day}", "Test settlement");

    private static PortfolioCashLadderInputs Inputs(decimal opening, decimal threshold, int width,
        params PortfolioCapitalActivityDto[] flows) =>
        new(Start, 7, "USD", [], [new("cash", "Cash", opening, "USD", "Synthetic", null)], flows, threshold, width);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(7)]
    [InlineData(31)]
    public void DailyMinimumSurvivesRecoveryAndRebucketing(int width)
    {
        var ladder = PortfolioCashLadderEngine.Build(Inputs(100_000m, 10_000m, width,
            Flow(6, 150_000m), Flow(3, -150_000m), Flow(8, -900_000m)));

        ladder.Liquidity.Should().Be(new PortfolioCashLiquidityDto(-50_000m, Start.AddDays(2), false,
            Start.AddDays(2), Start.AddDays(5), 60_000m));
        ladder.Buckets[^1].CumulativeCash.Should().Be(100_000m);
        ladder.Buckets.Should().Contain(bucket => bucket.BreachesMinimumBalance);
    }

    [Fact]
    public void OpeningBreachCanRecoverOnDayOneAndRecurWithALowerMinimum()
    {
        var ladder = PortfolioCashLadderEngine.Build(Inputs(5m, 10m, 2,
            Flow(1, 5m), Flow(3, -12m), Flow(4, 20m), Flow(7, -20m)));

        ladder.Liquidity.Should().Be(new PortfolioCashLiquidityDto(-2m, Start.AddDays(2), false, Start, Start, 12m));
    }

    [Fact]
    public void SameDayNettingAndThresholdEqualityAreSafeRegardlessOfOrder()
    {
        var inputs = Inputs(10m, 10m, 7, Flow(3, -150m), Flow(3, 150m));
        foreach (var order in new[] { inputs.CapitalActivity, inputs.CapitalActivity.Reverse().ToArray() })
        {
            var ladder = PortfolioCashLadderEngine.Build(inputs with { CapitalActivity = order });
            ladder.Liquidity.Should().Be(new PortfolioCashLiquidityDto(10m, Start, true, null, null, 0m));
            ladder.Buckets.Should().OnlyContain(bucket => !bucket.BreachesMinimumBalance);
        }
    }

    [Fact]
    public void EmptyHorizonWithOpeningDeficitHasNoInventedRecovery()
    {
        var ladder = PortfolioCashLadderEngine.Build(Inputs(-5.0001m, -5m, 2));
        ladder.Liquidity.Should().Be(new PortfolioCashLiquidityDto(-5.0001m, Start, true, Start, null, 0.0001m));
    }

    [Fact]
    public void FirstBreachAndMinimumCanDifferAndOnlyTheFirstTiedMinimumIsReported()
    {
        var ladder = PortfolioCashLadderEngine.Build(Inputs(100m, 25m, 2,
            Flow(2, -80m), Flow(4, -30m), Flow(5, 10m), Flow(7, -10m)));
        ladder.Liquidity.Should().Be(new PortfolioCashLiquidityDto(-10m, Start.AddDays(3), false, Start.AddDays(1), null, 35m));
    }

    [Fact]
    public void RejectedOrUnconvertedProjectionsNeverSupplyFundingFigures()
    {
        var inputs = Inputs(10m, 0m, 7, Flow(2, -50m));
        PortfolioCashLadderEngine.Build(inputs with { DecisionBlockers = ["Missing evidence"] }).Liquidity.Should().BeNull();
        PortfolioCashLadderEngine.Build(inputs with { CashBalances = [] }).Liquidity.Should().BeNull();
        PortfolioCashLadderEngine.Build(Inputs(10m, 0m, 7, Flow(2, -50m, "EUR"))).Liquidity.Should().BeNull();
    }

    [Fact]
    public void RetainedAccountLaddersPreserveTheirOriginalWireShape()
    {
        var account = PortfolioCashLadderEngine.BuildFromRetainedContributions(
            Start, Start.AddDays(6), "EUR", 1m, [], 2m, 7, DateTimeOffset.UnixEpoch, []);
        account.Buckets.Single().BreachesMinimumBalance.Should().BeTrue();
        JsonSerializer.Serialize(account).Should().NotContain("Liquidity");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(7)]
    public void EmptyBucketsCannotRoundOpeningBeforeSettlement(int width)
    {
        var ladder = PortfolioCashLadderEngine.Build(Inputs(0.00005m, 0m, width, Flow(3, -0.0001m)));
        ladder.Liquidity.Should().Be(new PortfolioCashLiquidityDto(-0.0001m, Start.AddDays(2),
            false, Start.AddDays(2), null, 0.0001m));
        ladder.Buckets[^1].CumulativeCash.Should().Be(-0.0001m);
    }

    [Fact]
    public void OpeningPrecisionIsPreservedUntilDailySettlement()
    {
        var ladder = PortfolioCashLadderEngine.Build(Inputs(9.99996m, 10m, 7));
        ladder.Liquidity!.AdditionalFundingRequired.Should().Be(0.00004m);
        ladder.Buckets.Single().BreachesMinimumBalance.Should().BeTrue();

        var crossing = PortfolioCashLadderEngine.Build(Inputs(0.00005m, 0m, 7, Flow(1, -0.0001m)));
        crossing.Liquidity!.MinimumCash.Should().Be(-0.0001m);
        crossing.Buckets.Single().CumulativeCash.Should().Be(-0.0001m);
    }

    [Fact]
    public void UnrepresentableGapBlocksTheLadder()
    {
        var ladder = PortfolioCashLadderEngine.Build(Inputs(-1m, decimal.MaxValue, 7));
        ladder.IsDecisionReady.Should().BeFalse();
        ladder.Liquidity.Should().BeNull();
        ladder.BlockingReasons.Should().ContainSingle().Which.Should().Contain("decimal range");
    }
}
