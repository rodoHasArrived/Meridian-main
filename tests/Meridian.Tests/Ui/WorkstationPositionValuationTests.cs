using FluentAssertions;
using Meridian.Execution.Models;
using Meridian.Execution.Sdk;
using Meridian.Ui.Shared.Endpoints;

namespace Meridian.Tests.Ui;

/// <summary>
/// Hand-worked expectations for the valuation the trading and portfolio workstation reads share.
/// </summary>
public sealed class WorkstationPositionValuationTests
{
    [Fact]
    public void BuildTradingPositionRow_OptionContract_AppliesTheMultiplierToPnlAndExposure()
    {
        // Short 3 option contracts (x100) sold at 2.50, now 1.75:
        // P&L = (1.75 - 2.50) * -3 * 100 = +225.  Exposure = |-3 * 1.75 * 100| = 525.
        var position = new ExecutionPosition("SPY 250117C00500000", -3, 2.50m, 0m, 0m) { ContractMultiplier = 100m };

        var row = WorkstationEndpoints.BuildTradingPositionRow(position, 1.75m);

        row.Side.Should().Be("Short");
        row.Quantity.Should().Be("3");
        decimal.Parse(row.UnrealizedPnlExact!, System.Globalization.CultureInfo.InvariantCulture).Should().Be(225m);
        decimal.Parse(row.ExposureExact!, System.Globalization.CultureInfo.InvariantCulture).Should().Be(525m);
        row.MarkPrice.Should().Be("1.75");
    }

    [Fact]
    public void BuildTradingPositionRow_FaceValueBond_ConvertsThePercentOfParMarkBeforeValuing()
    {
        // 100,000 face bought at 98.50% of par (cost held as 0.985 per unit of face), quoted 98.60.
        // Unrealized = (0.986 - 0.985) * 100,000 = 100.  Exposure = 100,000 * 0.986 = 98,600.
        // Before the quotation contract: (98.60 - 0.985) * 100,000 = 9,761,500 of phantom P&L.
        var position = new ExecutionPosition("912828XG0", 100_000, 0.985m, 0m, 0m)
        {
            MarkQuotation = PositionPriceQuotation.PercentOfPar
        };

        var row = WorkstationEndpoints.BuildTradingPositionRow(position, 98.60m);

        Exact(row.UnrealizedPnlExact).Should().Be(100m);
        Exact(row.ExposureExact).Should().Be(98_600m);
        row.MarkPrice.Should().Be("98.60");
        row.AveragePrice.Should().Be("98.50", "both price columns are shown in the market quotation");
        Exact(row.AveragePriceExact).Should().Be(98.5m);
    }

    [Fact]
    public void ComputeFilledExposure_FaceValueBond_ValuesTheMarkAsPercentOfPar()
    {
        IPosition[] positions =
        [
            new ExecutionPosition("BOND", 100_000, 0.985m, 0m, 0m) { MarkQuotation = PositionPriceQuotation.PercentOfPar },
            new ExecutionPosition("AAPL", -10, 150m, 0m, 0m)
        ];

        var (gross, net) = WorkstationEndpoints.ComputeFilledExposure(
            positions, symbol => symbol == "BOND" ? 98.60m : 160m);

        // 98,600 long bond + 1,600 short equity.
        gross.Should().Be(100_200m);
        net.Should().Be(97_000m);
    }

    [Fact]
    public void PositionPriceQuotations_RoundTripBetweenQuoteAndUnitPrice()
    {
        PositionPriceQuotations.ToUnitPrice(98.60m, PositionPriceQuotation.PercentOfPar).Should().Be(0.986m);
        PositionPriceQuotations.ToQuote(0.986m, PositionPriceQuotation.PercentOfPar).Should().Be(98.60m);
        PositionPriceQuotations.ToUnitPrice(98.60m, PositionPriceQuotation.PerUnit).Should().Be(98.60m);
        PositionPriceQuotations.ToQuote(98.60m, PositionPriceQuotation.PerUnit).Should().Be(98.60m);
        var unsupported = () => PositionPriceQuotations.ToUnitPrice(1m, (PositionPriceQuotation)7);
        unsupported.Should().Throw<ArgumentOutOfRangeException>();
    }

    private static decimal Exact(string? value) =>
        decimal.Parse(value!, System.Globalization.CultureInfo.InvariantCulture);

    [Theory]
    [InlineData(null)]
    [InlineData("0")]
    [InlineData("-1")]
    public void BuildTradingPositionRow_WithoutAPositiveMark_KeepsThePositionsOwnPnlAndShowsNoPriceOrExposure(string? mark)
    {
        var position = new ExecutionPosition("AAPL", 100, 150m, 42.5m, 0m);

        var row = WorkstationEndpoints.BuildTradingPositionRow(
            position, mark is null ? null : decimal.Parse(mark, System.Globalization.CultureInfo.InvariantCulture));

        row.MarkPrice.Should().Be("—");
        row.MarkPriceExact.Should().BeNull();
        row.Exposure.Should().Be("—");
        row.ExposureExact.Should().BeNull();
        row.UnrealizedPnlExact.Should().Be("42.5");
        row.AveragePriceExact.Should().Be("150");
    }

    [Fact]
    public void ComputeFilledExposure_ValuesMarkedPositionsAtMarkAndTheRestAtCost()
    {
        // A: long 0.5 @ cost 400, mark 420            ->  +210
        // B: short 2 contracts x100 @ cost 3, mark 4  ->  -800
        // C: long 10 @ cost 50, no mark (cost)        ->  +500
        // D: long 4 @ cost 25, mark 0 (not a price)   ->  +100
        // Gross = 210 + 800 + 500 + 100 = 1,610.  Net = 210 - 800 + 500 + 100 = 10.
        IPosition[] positions =
        [
            new ExecutionPosition("A", 0, 400m, 0m, 0m) { ExactQuantity = 0.5m },
            new ExecutionPosition("B", -2, 3m, 0m, 0m) { ContractMultiplier = 100m },
            new ExecutionPosition("C", 10, 50m, 0m, 0m),
            new ExecutionPosition("D", 4, 25m, 0m, 0m)
        ];
        var marks = new Dictionary<string, decimal?> { ["A"] = 420m, ["B"] = 4m, ["C"] = null, ["D"] = 0m };

        var (gross, net) = WorkstationEndpoints.ComputeFilledExposure(positions, symbol => marks[symbol]);

        gross.Should().Be(1_610m);
        net.Should().Be(10m);
    }

    [Fact]
    public void ComputeFilledExposure_EmptyBook_IsZero()
        => WorkstationEndpoints.ComputeFilledExposure([], static _ => 1m).Should().Be((0m, 0m));

    [Theory]
    [InlineData("0", "100000", "Healthy")]
    [InlineData("-2000", "100000", "Healthy")]       // exactly -2%: not past the threshold
    [InlineData("-2000.01", "100000", "Observe")]
    [InlineData("-5000", "100000", "Observe")]       // exactly -5%: not past the threshold
    [InlineData("-5000.01", "100000", "Constrained")]
    [InlineData("-999999", "0", "Healthy")]          // no positive book value: not banded
    [InlineData("-999999", "-1", "Healthy")]
    [InlineData("50000", "100000", "Healthy")]
    public void ClassifyFilledBookRisk_UsesStrictThresholdsOnPnlOverBookValue(string pnl, string value, string expected)
        => WorkstationEndpoints.ClassifyFilledBookRisk(D(pnl), D(value)).ToString().Should().Be(expected);

    [Theory]
    [InlineData("20000", "100000", "+20.0%")]
    [InlineData("-2500", "100000", "-2.5%")]
    [InlineData("1", "0", "—")]
    [InlineData("1", "-5", "—")]
    public void FormatRatioOrDash_ShowsADashWhenTheDenominatorIsNotPositive(string numerator, string denominator, string expected)
        => WorkstationEndpoints.FormatRatioOrDash(D(numerator), D(denominator)).Should().Be(expected);

    private static decimal D(string value) => decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
}
