using FluentAssertions;
using Meridian.Ledger;
using Xunit;

namespace Meridian.Tests.Ledger;

/// <summary>
/// Per-security ledger accounts are keyed by symbol. Every factory that takes one must produce
/// the same key <see cref="LedgerSecurityKey"/> does, or one security splits across two accounts.
/// </summary>
public sealed class LedgerSymbolNormalizationTests
{
    public static TheoryData<Func<string, LedgerAccount>> SymbolFactories => new()
    {
        symbol => LedgerAccounts.OptionPremiumAsset(symbol),
        symbol => LedgerAccounts.OptionPremiumLiability(symbol),
        symbol => LedgerAccounts.FuturesMtmSettlement(symbol),
    };

    [Theory]
    [MemberData(nameof(SymbolFactories))]
    public void DerivativeAccountFactoriesShareTheSecurityKeyNormalization(Func<string, LedgerAccount> factory)
    {
        var account = factory("  esz6 ");

        account.Symbol.Should().Be("ESZ6");
        account.Symbol.Should().Be(LedgerSecurityKey.Unresolved("  esz6 ").Symbol);
    }

    [Theory]
    [MemberData(nameof(SymbolFactories))]
    public void DerivativeAccountFactoriesRejectABlankSymbol(Func<string, LedgerAccount> factory)
    {
        var blank = () => factory("   ");
        var missing = () => factory(null!);

        blank.Should().Throw<ArgumentException>().WithParameterName("symbol");
        missing.Should().Throw<ArgumentNullException>().WithParameterName("symbol");
    }
}
