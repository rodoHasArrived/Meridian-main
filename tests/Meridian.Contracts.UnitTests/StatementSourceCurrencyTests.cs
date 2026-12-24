using System.Text;
using FluentAssertions;
using Meridian.Contracts.Integrations;
using Xunit;

namespace Meridian.Contracts.UnitTests;

public sealed class StatementSourceCurrencyTests
{
    [Theory]
    [InlineData("date,amount,currency\n2026-01-31,250,GBp\n", "GBP")]
    [InlineData("date;currency;amount\n2026-01-31; \"GBp\" ;250", "GBP")]
    [InlineData("<Amt Ccy=\"GBp\" x=\"1\">250</Amt>", "GBP")]
    [InlineData("<Ccy>GBp</Ccy>", "GBP")]
    [InlineData("<CURDEF>GBp\r\n<BANKACCTFROM>", "GBP")]
    [InlineData("03,ACCOUNT,GBp,015,25000,,/", "GBP")]
    [InlineData("date,currency,amount\n2026-01-31,ZAr,250", "ZAR")]
    [InlineData("2026-01-31,250,GBP\n2026-01-31,250,GBp", "GBP")]
    public void AMinorUnitInACurrencyField_IsFound(string source, string currency)
        => StatementSourceCurrency.StatesMinorUnit(Encoding.UTF8.GetBytes(source), currency).Should().BeTrue();

    [Fact]
    public void AMinorUnitInAUtf16Document_IsFound()
        => StatementSourceCurrency.StatesMinorUnit(Encoding.Unicode.GetBytes("<Amt Ccy=\"GBp\">250</Amt>"), "GBP").Should().BeTrue();

    [Theory]
    [InlineData("date,amount,currency\n2026-01-31,250,GBP\n", "GBP")]
    [InlineData("date,amount,currency\n2026-01-31,250,gbp\n", "GBP")]
    [InlineData("2026-01-31,2.50,GBP,dividend of 250 GBp per share", "GBP")]
    [InlineData("2026-01-31,2.50,GBP,Dividend (GBp)", "GBP")]
    [InlineData("2026-01-31,2.50,GBP,REFGBp", "GBP")]
    [InlineData("2026-01-31,250,GBp", "USD")]
    [InlineData("", "GBP")]
    public void AMajorCurrencyOrFreeText_IsNotAMinorUnit(string source, string currency)
        => StatementSourceCurrency.StatesMinorUnit(Encoding.UTF8.GetBytes(source), currency).Should().BeFalse();
}
