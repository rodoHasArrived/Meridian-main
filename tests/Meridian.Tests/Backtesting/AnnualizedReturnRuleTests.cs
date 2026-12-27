using FluentAssertions;
using Meridian.FSharp.Trading;
using Xunit;

namespace Meridian.Tests.Backtesting;

/// <summary>
/// Pins the compound-annual-growth rule that the backtest metrics engine and the live-run tracker
/// both take from <see cref="PerformanceStatistics.AnnualizedReturn"/>. Expected values are worked
/// by hand in the comments, never computed from the production rule.
/// </summary>
public sealed class AnnualizedReturnRuleTests
{
    [Theory]
    // 21% over two years: 1.21^(1/2) = 1.1, so 10% a year.
    [InlineData("0.21", 2.0, 0.10)]
    // 44% over two years: 1.44^(1/2) = 1.2, so 20% a year.
    [InlineData("0.44", 2.0, 0.20)]
    // 10% over exactly one year is 10% a year.
    [InlineData("0.10", 1.0, 0.10)]
    // 1% over half a year: 1.01^2 = 1.0201, so 2.01% a year.
    [InlineData("0.01", 0.5, 0.0201)]
    // A 19% loss over two years: 0.81^(1/2) = 0.9, so -10% a year.
    [InlineData("-0.19", 2.0, -0.10)]
    // 72.8% over three years: 1.728^(1/3) = 1.2, so 20% a year.
    [InlineData("0.728", 3.0, 0.20)]
    // No gain is no gain however long it took.
    [InlineData("0", 4.0, 0.0)]
    public void AnOrdinaryReturn_IsItsCompoundAnnualGrowth(string totalReturn, double years, double expected)
    {
        var annualized = PerformanceStatistics.AnnualizedReturn(D(totalReturn), years);

        ((double)annualized).Should().BeApproximately(expected, 1e-12);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("-1.5")]
    [InlineData("-40")]
    public void ALossOfEverythingOrMore_IsReportedAsATotalLoss(string totalReturn)
    {
        // Equity at or below zero has no real annualised root; both run kinds report -100%.
        PerformanceStatistics.AnnualizedReturn(D(totalReturn), 2.0).Should().Be(-1m);
        PerformanceStatistics.AnnualizedReturn(D(totalReturn), 1.0 / 365.0).Should().Be(-1m);
    }

    [Theory]
    // 25% in one day compounds to about 2e35 a year, beyond the decimal range.
    [InlineData("0.25")]
    // 900% in one day compounds to 10^365, which is infinity in double arithmetic.
    [InlineData("9")]
    public void AShortRunsCompoundedGain_IsCappedInsteadOfOverflowing(string totalReturn)
    {
        var annualized = PerformanceStatistics.AnnualizedReturn(D(totalReturn), 1.0 / 365.0);

        annualized.Should().Be(1_000_000_000_000m);
        PerformanceStatistics.MaxReportedReturn.Should().Be(1e12);
    }

    [Fact]
    public void ANearTotalLossOverOneDay_AnnualisesToMinusOneHundredPercent()
    {
        // 0.01^365 underflows to zero, so the annualised figure is -100%, not below it.
        var annualized = PerformanceStatistics.AnnualizedReturn(-0.99m, 1.0 / 365.0);

        annualized.Should().Be(-1m);
    }

    private static decimal D(string value) =>
        decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
}
