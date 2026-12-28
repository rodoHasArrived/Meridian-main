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
        ProviderCurrencyCodes.TryNormalizeMajorUnit(stated, out var majorUnit, out var majorRefusal).Should().BeFalse();
        majorUnit.Should().BeNull();
        majorRefusal.Should().Be(refusal);
    }

    [Theory]
    [InlineData("GBp")]
    [InlineData(" GBp ")]
    [InlineData("GBX")]
    [InlineData("gbx")]
    public void PenceForSeveralAmounts_IsRefusedRatherThanConverted(string stated)
    {
        ProviderCurrencyCodes.TryNormalizeMajorUnit(stated, out var code, out var refusal).Should().BeFalse();

        code.Should().BeNull();
        refusal.Should().Contain(stated.Trim()).And.Contain("pence sterling").And.Contain("GBP");
    }

    [Theory]
    [InlineData("GBP", "GBP")]
    [InlineData(" gbp ", "GBP")]
    [InlineData("Usd", "USD")]
    [InlineData("nope", "NOPE")]
    [InlineData(" ", null)]
    [InlineData(null, null)]
    public void OtherTextForSeveralAmounts_IsLeftToTheCallersValidation(string? stated, string? expected)
    {
        ProviderCurrencyCodes.TryNormalizeMajorUnit(stated, out var code, out var refusal).Should().BeTrue();

        code.Should().Be(expected);
        refusal.Should().BeNull();
    }

    [Theory]
    [InlineData("GBp", true)]
    [InlineData(" ZAr ", true)]
    [InlineData("USd", true)]
    [InlineData("ILa", false)]
    [InlineData("ZAc", false)]
    [InlineData("ZAC", false)]
    [InlineData("GBX", false)]
    [InlineData("gbx", false)]
    [InlineData("gbp", false)]
    [InlineData("GBP", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void FoldsToMajorUnit_IsTrueOnlyWhenUpperCasingChangesTheUnit(string? stated, bool expected)
        => ProviderCurrencyCodes.FoldsToMajorUnit(stated).Should().Be(expected);
}
