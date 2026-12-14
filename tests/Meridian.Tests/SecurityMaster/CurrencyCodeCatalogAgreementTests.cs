using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Meridian.Core.ReferenceData;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// Meridian keeps two currency lists: <see cref="CurrencyCodeCatalog"/> (Core, accounting and payment
/// intake, case-insensitive, with retained historical codes) and <see cref="Iso4217Currencies"/>
/// (Contracts, case-sensitive Security Master validation, with the GBX quoting unit). They differ on
/// purpose, but their current ISO codes must not: a code withdrawn from SIX List One or newly added
/// to it has to change both, or Security Master and accounting disagree about the same currency.
/// </summary>
[Trait("Category", "Unit")]
public sealed class CurrencyCodeCatalogAgreementTests
{
    [Fact]
    public void SecurityMasterIsoCodes_MatchTheCurrentTransactionCodes_WithoutOperationalCnh()
    {
        var current = CurrencyCodeCatalog.CurrentTransactionCodes.Where(static code => code != "CNH");

        Iso4217Currencies.Codes.Should().BeEquivalentTo(current);
    }

    [Fact]
    public void MarketExtensions_AreCnhAndGbx_AndOnlyCnhIsAnAccountingCode()
    {
        Iso4217Currencies.MarketExtensions.Should().BeEquivalentTo("CNH", "GBX");
        CurrencyCodeCatalog.IsCurrentForTransactions("CNH").Should().BeTrue();
        CurrencyCodeCatalog.IsRecognized("GBX").Should().BeFalse("pence sterling is a quoting unit, not a payment currency");
    }

    [Theory]
    [InlineData("ANG")]
    [InlineData("BGN")]
    [InlineData("HRK")]
    public void WithdrawnCodes_StayQueryableForAccounting_ButAreNotCurrentAnywhere(string code)
    {
        CurrencyCodeCatalog.IsRecognized(code).Should().BeTrue("historical ledgers still carry it");
        CurrencyCodeCatalog.IsCurrentForTransactions(code).Should().BeFalse();
        Iso4217Currencies.IsRecognized(code).Should().BeFalse();
    }

    [Fact]
    public void BothCatalogs_ExcludeTheNonMonetaryXxxAndXtsCodes()
    {
        foreach (var code in new[] { "XXX", "XTS" })
        {
            CurrencyCodeCatalog.IsRecognized(code).Should().BeFalse();
            Iso4217Currencies.IsRecognized(code).Should().BeFalse();
        }
    }
}
