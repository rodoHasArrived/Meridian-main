using FluentAssertions;
using Meridian.Contracts.Ledger;

namespace Meridian.Contracts.UnitTests.Ledger;

/// <summary>
/// ISO 4217 minor-unit lookup and currency rounding. Expected precisions come from the ISO 4217
/// table (JPY/KRW 0, USD/EUR 2, KWD/BHD 3, CLF 4), not from the code under test.
/// </summary>
public sealed class CurrencyMinorUnitsTests
{
    [Theory]
    [InlineData("JPY", 0)]
    [InlineData("jpy", 0)]
    [InlineData(" JPY ", 0)]
    [InlineData("krw", 0)]
    [InlineData("USD", 2)]
    [InlineData("eur", 2)]
    [InlineData("KWD", 3)]
    [InlineData("bhd", 3)]
    [InlineData("CLF", 4)]
    [InlineData("", 2)]
    [InlineData(null, 2)]
    public void GetPrecision_MatchesIso4217RegardlessOfCase(string? currency, int expected)
        => CurrencyMinorUnits.GetPrecision(currency).Should().Be(expected);

    // Before the lookup normalised case, "jpy" fell through to two decimals, so 7,507.5 yen
    // rounded to 7,507.50 instead of 7,508.
    [Theory]
    [InlineData("jpy", "7507.5", "7508")]
    [InlineData("JPY", "-7507.5", "-7508")]
    [InlineData("USD", "33.335", "33.34")]
    [InlineData("kwd", "12.5125", "12.513")]
    public void RoundCurrency_UsesTheMinorUnitWithMidpointAwayFromZero(string currency, string amount, string expected)
        => LedgerCurrencyRounding.RoundCurrency(
                decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture), currency)
            .Should().Be(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture));

    [Fact]
    public void GetPrecision_CanonicalCode_DoesNotAllocate()
    {
        _ = CurrencyMinorUnits.GetPrecision("JPY");
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1_000; i++)
            _ = CurrencyMinorUnits.GetPrecision("JPY");
        (GC.GetAllocatedBytesForCurrentThread() - before).Should().Be(0,
            "the hot-path lookup for canonical upper-case codes must stay allocation-free");
    }
}
