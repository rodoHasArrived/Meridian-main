using FluentAssertions;
using Meridian.Ledger;
using Xunit;

namespace Meridian.Tests.Ledger;

/// <summary>
/// Class time-weighted returns from NAV per unit marks, continuing the unitization fixture used by
/// <see cref="FundInvestorUnitStatementTests"/>: the class is priced at 10.00 on 30 Jun, appreciates
/// to 11.00 by 30 Sep, and pays 0.10 per unit ex 15 Dec to close at 10.90. Expected figures are
/// worked by hand.
/// </summary>
public sealed class FundClassTimeWeightedReturnTests
{
    private static FundClassReturnRequest Request(params FundNavPerUnitMark[] marks) =>
        new("synthetic-fund", "class-a", "USD", marks);

    [Fact]
    public void ClassReturn_ExcludesCapitalFlows_SoSubscriptionsAreNotPerformance()
    {
        // 1,000,000 at 10.00 receives 200,000 of subscriptions at 10.00: the price stays 10.00 and the class return is 0.
        var flat = FundClassTimeWeightedReturnCalculator.Calculate(Request(
            new(new(2026, 6, 30), 10m, "approved"),
            new(new(2026, 7, 1), 10m, "approved")));

        flat.CumulativeReturn.Should().Be(0m);

        // The appreciation from 1,200,000 to 1,320,000 on 120,000 units is 10.00 → 11.00: 10%.
        var rise = FundClassTimeWeightedReturnCalculator.Calculate(Request(
            new(new(2026, 6, 30), 10m, "approved"),
            new(new(2026, 9, 30), 11m, "approved")));

        rise.Status.Should().Be(FundClassReturnStatus.Complete);
        rise.CumulativeReturn.Should().Be(0.1m);
    }

    [Fact]
    public void DistributionOnAMarkDate_IsAddedBackExactly()
    {
        // (10.90 + 0.10) ÷ 11.00 − 1 = 0; cumulative 1.10 × 1.00 − 1 = 10%.
        var result = FundClassTimeWeightedReturnCalculator.Calculate(new FundClassReturnRequest(
            "synthetic-fund", "class-a", "USD",
            [
                new(new(2026, 6, 30), 10m, "approved"),
                new(new(2026, 9, 30), 11m, "approved"),
                new(new(2026, 12, 15), 10.9m, "approved"),
            ],
            [new FundDistributionPerUnit("dist-1", new(2026, 12, 15), 0.1m)]));

        result.Periods.Select(period => period.Return).Should().Equal(0.1m, 0m);
        result.Periods[1].DistributionsPerUnit.Should().Be(0.1m);
        result.CumulativeReturn.Should().Be(0.1m, "a distribution is neither gain nor loss to a unit held through it");
        result.Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void ChainLinking_CompoundsSubPeriods()
    {
        // 10 → 12 (+20%), 12 → 9 (−25%): 1.2 × 0.75 − 1 = −10%, not the −5% a sum would give.
        var result = FundClassTimeWeightedReturnCalculator.Calculate(Request(
            new(new(2026, 1, 31), 10m, "approved"),
            new(new(2026, 2, 28), 12m, "approved"),
            new(new(2026, 3, 31), 9m, "approved")));

        result.Periods.Select(period => period.Return).Should().Equal(0.2m, -0.25m);
        result.CumulativeReturn.Should().Be(-0.1m);
    }

    [Fact]
    public void ClassReturn_DiffersFromALateEntrantsMoneyWeightedReturn()
    {
        // investor-c entered at 11.00 after the rise. The class earned 10% over the half-year; investor-c earned 0.
        var classReturn = FundClassTimeWeightedReturnCalculator.Calculate(Request(
            new(new(2026, 6, 30), 10m, "approved"),
            new(new(2026, 12, 31), 11m, "approved")));
        var statement = FundInvestorUnitStatementBuilder.Build(new FundInvestorUnitStatementRequest(
            "synthetic-fund", "class-a", "USD", new(2026, 6, 30), new(2026, 12, 31), 10m, 11m,
            [
                new("m1", "investor-a", new(2026, 1, 2), FundDealingOrderKind.Subscription, 10m, 1_000_000m, 100_000m),
                new("m4", "investor-c", new(2026, 11, 2), FundDealingOrderKind.Subscription, 11m, 110_000m, 10_000m),
            ]));

        classReturn.CumulativeReturn.Should().Be(0.1m);
        statement.Lines.Single(line => line.InvestorId == "investor-c").ModifiedDietzReturn.Should().Be(0m);
        statement.Lines.Single(line => line.InvestorId == "investor-a").ModifiedDietzReturn.Should().Be(0.1m);
    }

    [Fact]
    public void UnavailableMark_BlocksAdjacentPeriodsAndTheCumulative()
    {
        var result = FundClassTimeWeightedReturnCalculator.Calculate(Request(
            new(new(2026, 6, 30), 10m, "approved"),
            new(new(2026, 9, 30), null, "pricing-pending"),
            new(new(2026, 12, 31), 11m, "approved")));

        result.Status.Should().Be(FundClassReturnStatus.Blocked);
        result.CumulativeReturn.Should().BeNull("a missing price is not zero");
        result.Periods.Should().OnlyContain(period => period.Return == null);
        result.Diagnostics.Select(item => item.Code).Should().Equal("fund.class-return.mark-unavailable");
    }

    [Fact]
    public void DistributionBetweenMarks_IsApproximatedAndSaysSo()
    {
        var result = FundClassTimeWeightedReturnCalculator.Calculate(new FundClassReturnRequest(
            "synthetic-fund", "class-a", "USD",
            [new(new(2026, 9, 30), 11m, "approved"), new(new(2026, 12, 31), 10.9m, "approved")],
            [new FundDistributionPerUnit("dist-1", new(2026, 12, 15), 0.1m)]));

        result.CumulativeReturn.Should().Be(0m);
        result.Diagnostics.Select(item => item.Code).Should().Equal("fund.class-return.distribution-between-marks");
    }

    [Fact]
    public void InvalidSeries_IsRefused()
    {
        var single = () => FundClassTimeWeightedReturnCalculator.Calculate(Request(new FundNavPerUnitMark(new(2026, 6, 30), 10m, "approved")));
        single.Should().Throw<ArgumentException>();

        var repeated = () => FundClassTimeWeightedReturnCalculator.Calculate(Request(
            new(new(2026, 6, 30), 10m, "approved"), new(new(2026, 6, 30), 10.1m, "approved")));
        repeated.Should().Throw<ArgumentException>().WithMessage("*one approved price per date*");

        var zero = () => FundClassTimeWeightedReturnCalculator.Calculate(Request(
            new(new(2026, 6, 30), 10m, "approved"), new(new(2026, 7, 31), 0m, "approved")));
        zero.Should().Throw<ArgumentException>().WithMessage("*leave it empty when it is unavailable*");

        var outside = () => FundClassTimeWeightedReturnCalculator.Calculate(new FundClassReturnRequest(
            "synthetic-fund", "class-a", "USD",
            [new(new(2026, 6, 30), 10m, "approved"), new(new(2026, 7, 31), 10m, "approved")],
            [new FundDistributionPerUnit("dist-1", new(2026, 6, 30), 0.1m)]));
        outside.Should().Throw<ArgumentException>().WithMessage("*outside the marked range*");

        var twice = () => FundClassTimeWeightedReturnCalculator.Calculate(new FundClassReturnRequest(
            "synthetic-fund", "class-a", "USD",
            [new(new(2026, 6, 30), 10m, "approved"), new(new(2026, 7, 31), 10m, "approved")],
            [new FundDistributionPerUnit("dist-1", new(2026, 7, 31), 0.1m), new FundDistributionPerUnit("dist-1", new(2026, 7, 31), 0.1m)]));
        twice.Should().Throw<ArgumentException>().WithMessage("*added back twice*");
    }
}
