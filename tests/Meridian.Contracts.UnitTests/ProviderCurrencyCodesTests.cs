using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Xunit;

namespace Meridian.Contracts.UnitTests;

/// <summary>A vendor's "GBp" is pence. Reading it as "GBP" makes the amount a hundred times too large.</summary>
public sealed class ProviderCurrencyCodesTests
{
    [Theory]
    [InlineData("GBp", "GBX")]
    [InlineData(" GBp ", "GBX")]
    [InlineData("GBX", "GBX")]
    [InlineData("gbx", "GBX")]
    [InlineData("GBP", "GBP")]
    [InlineData("gbp", "GBP")]
    [InlineData("usd", "USD")]
    [InlineData("USD", "USD")]
    [InlineData("", null)]
    [InlineData("  ", null)]
    [InlineData(null, null)]
    public void AcceptedSpellings_NormalizeWithoutChangingTheUnit(string? stated, string? expected)
    {
        ProviderCurrencyCodes.TryNormalize(stated, out var code, out var refusal).Should().BeTrue();

        code.Should().Be(expected);
        refusal.Should().BeNull();
        ProviderCurrencyCodes.Canonicalize(stated).Should().Be(expected);
    }

    [Theory]
    [InlineData("ZAr", "ZAR")]
    [InlineData("ZAc", "ZAC")]
    [InlineData("ZAC", "ZAR")]
    [InlineData("ILa", "ILS")]
    [InlineData("ILA", "ILS")]
    [InlineData("USd", "USD")]
    [InlineData("USX", "USD")]
    public void AMinorUnitWithoutAnAcceptedCode_IsRefusedAndNeverReadsAsTheMajorUnit(string stated, string major)
    {
        ProviderCurrencyCodes.TryNormalize(stated, out var code, out var refusal).Should().BeFalse();

        code.Should().BeNull();
        refusal.Should().Contain(stated).And.Contain("minor unit");
        ProviderCurrencyCodes.Canonicalize(stated).Should().Be(stated).And.NotBe(major);
    }
}
