using FluentAssertions;
using Meridian.Ledger;
using Xunit;

namespace Meridian.Tests.Ledger;

public sealed class StandardChartOfAccountsTests
{
    private readonly IChartOfAccounts _chart = StandardChartOfAccounts.Instance;

    [Theory]
    [InlineData(-1)]
    [InlineData(int.MaxValue)]
    public void Resolve_UnregisteredRole_RejectsInsteadOfDefaultingToAsset(int role)
    {
        var resolve = () => _chart.Resolve((LedgerAccountRole)role, "broker", "AAPL");

        resolve.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("role");
    }

    [Theory]
    [InlineData(LedgerAccountRole.Securities)]
    [InlineData(LedgerAccountRole.ShortSecuritiesPayable)]
    [InlineData(LedgerAccountRole.FuturesMtmSettlement)]
    public void Resolve_InstrumentRoleWithoutSymbol_Rejects(LedgerAccountRole role)
    {
        var resolve = () => _chart.Resolve(role, "broker", " ");

        resolve.Should().Throw<ArgumentException>().WithParameterName("symbol");
    }

    [Fact]
    public void Resolve_CanonicalIdentities_PreserveHistoricalLookupsAndAccountIsolation()
    {
        _chart.Resolve(LedgerAccountRole.Cash).Should().Be(LedgerAccounts.Cash);
        _chart.Resolve(LedgerAccountRole.Capital, " broker-a ").Should().Be(LedgerAccounts.CapitalAccountFor("broker-a"));
        var securities = _chart.Resolve(LedgerAccountRole.Securities, " broker-a ", LedgerSecurityKey.Unresolved(" aapl "));
        securities.Should().Be(LedgerAccounts.Securities(LedgerSecurityKey.Unresolved("AAPL"), "broker-a"));
        securities.Should().Be(_chart.Resolve(LedgerAccountRole.Securities, "BROKER-A", LedgerSecurityKey.Unresolved("AAPL")));
        securities.Should().NotBe(_chart.Resolve(LedgerAccountRole.Securities, "broker-b", LedgerSecurityKey.Unresolved("AAPL")));
        securities.Should().NotBe(_chart.Resolve(LedgerAccountRole.Securities, "broker-a", LedgerSecurityKey.Unresolved("MSFT")));
        _chart.Resolve(LedgerAccountRole.ShortSecuritiesPayable, "broker-a", LedgerSecurityKey.Unresolved("aapl"))
            .Should().Be(LedgerAccounts.ShortSecuritiesPayable(LedgerSecurityKey.Unresolved("AAPL"), "broker-a"));
        _chart.Resolve(LedgerAccountRole.FuturesMtmSettlement, "broker-a", "esz6")
            .Should().Be(LedgerAccounts.FuturesMtmSettlement("ESZ6", "broker-a"));
    }

    [Fact]
    public void Resolve_NonInstrumentAccountWithSymbol_RejectsInsteadOfCreatingSeparateCashBucket()
    {
        var resolve = () => _chart.Resolve(LedgerAccountRole.Cash, "broker", "AAPL");

        resolve.Should().Throw<ArgumentException>().WithParameterName("symbol");
    }

    [Fact]
    public void Resolve_LendingRoleWithoutAccount_RejectsUnscopedLoanPosting()
    {
        var resolve = () => _chart.Resolve(LedgerAccountRole.LoanPrincipal, symbol: "LOAN-A");

        resolve.Should().Throw<ArgumentException>().WithParameterName("financialAccountId");
    }

    [Fact]
    public void TradingAndLending_CanShareTrialBalanceWithoutSplittingCashIdentity()
    {
        var ledger = new Meridian.Ledger.Ledger();
        var timestamp = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        const string accountId = "account-a";
        ledger.PostLines(timestamp, "Capital", new[]
        {
            (_chart.Resolve(LedgerAccountRole.Cash, accountId), 1_000m, 0m),
            (_chart.Resolve(LedgerAccountRole.Capital, accountId), 0m, 1_000m)
        });
        ledger.PostLines(timestamp, "Security acquisition", new[]
        {
            (_chart.Resolve(LedgerAccountRole.Securities, accountId, LedgerSecurityKey.Unresolved("AAPL")), 200m, 0m),
            (_chart.Resolve(LedgerAccountRole.Cash, accountId), 0m, 200m)
        });
        ledger.PostLines(timestamp, "Loan funding", new[]
        {
            (_chart.Resolve(LedgerAccountRole.LoanPrincipal, accountId, "LOAN-A"), 300m, 0m),
            (_chart.Resolve(LedgerAccountRole.Cash, accountId), 0m, 300m)
        });

        ledger.GetBalance(LedgerAccounts.CashAccount(accountId)).Should().Be(500m);
        var balance = ledger.TrialBalance();
        balance.Should().HaveCount(4);
        balance.Where(row => row.Key.AccountType == LedgerAccountType.Asset).Sum(row => row.Value)
            .Should().Be(1_000m);
        balance.Single(row => row.Key.AccountType == LedgerAccountType.Equity).Value.Should().Be(1_000m);
        ledger.Journal.Should().OnlyContain(journal => journal.IsBalanced);
    }

    [Fact]
    public void TryGetRegistered_EveryResolvedAccount_IsRecognisedAsItsRole()
    {
        foreach (var role in Enum.GetValues<LedgerAccountRole>())
        {
            var securityKeyed = role is LedgerAccountRole.Securities or LedgerAccountRole.ShortSecuritiesPayable
                or LedgerAccountRole.DividendReceivable or LedgerAccountRole.AccruedInterestReceivable
                or LedgerAccountRole.CorporateActionDistribution;
            var security = LedgerSecurityKey.Resolved(Guid.Parse("f2f2f2f2-0000-4000-8000-0000000000a1"), "AAPL");
            var symbol = role switch
            {
                LedgerAccountRole.FuturesMtmSettlement or LedgerAccountRole.OptionPremiumAsset
                    or LedgerAccountRole.OptionPremiumLiability => "AAPL",
                LedgerAccountRole.CashInCurrency => "EUR",
                _ => null
            };
            var account = securityKeyed
                ? _chart.Resolve(role, "broker-1", security)
                : _chart.Resolve(role, "broker-1", symbol);

            _chart.TryGetRegistered(account, out var registered).Should().BeTrue(role.ToString());
            _chart.GetDefinition(registered).Should().Be(_chart.GetDefinition(role), role.ToString());
            var reference = _chart.GetPostingReference(account);
            reference.Should().NotBeNull();
            (securityKeyed
                    ? StandardChartOfAccounts.Instance.ResolveCode(reference!.AccountCode!, "broker-1", security)
                    : StandardChartOfAccounts.Instance.ResolveCode(reference!.AccountCode!, "broker-1", symbol))
                .Should().Be(account);
        }
    }

    public static TheoryData<string, LedgerAccount> FundAndSharedAccounts()
    {
        var security = LedgerSecurityKey.Unresolved("AAPL");
        return new()
        {
            { "1010", LedgerAccounts.CashInCurrency("EUR", "owner") },
            { "1140", LedgerAccounts.CapitalCallReceivableFor("owner") },
            { "1150", LedgerAccounts.CapitalCallDefaultInterestReceivableFor("owner") },
            { "1160", LedgerAccounts.GpClawbackReceivableFor("owner") },
            { "1170", LedgerAccounts.OptionPremiumAsset("AAPL", "owner") },
            { "1180", LedgerAccounts.AllocationControl },
            { "1300", LedgerAccounts.FixedAssetCostFor("owner") },
            { "1310", LedgerAccounts.AccumulatedDepreciationFor("owner") },
            { "2120", LedgerAccounts.OptionPremiumLiability("AAPL", "owner") },
            { "2130", LedgerAccounts.CommissionPayableFor("owner") },
            { "2140", LedgerAccounts.WithholdingTaxPayableFor("owner") },
            { "2300", LedgerAccounts.ManagementFeePayableFor("owner") },
            { "2310", LedgerAccounts.PerformanceFeePayableFor("owner") },
            { "2320", LedgerAccounts.AccruedExpensesPayableFor("owner") },
            { "2330", LedgerAccounts.FundDistributionPayableFor("owner") },
            { "2340", LedgerAccounts.RedemptionPayableFor("owner") },
            { "3010", LedgerAccounts.RetainedEarningsFor("owner") },
            { "3100", LedgerAccounts.InvestorCapitalFor("owner") },
            { "3110", LedgerAccounts.CarriedInterestAllocationFor("owner") },
            { "4055", LedgerAccounts.CorpActionDistribution(security, "owner") },
            { "4070", LedgerAccounts.UnrealizedGainFor("owner") },
            { "4080", LedgerAccounts.RealizedFxGainOrDefault("owner") },
            { "4090", LedgerAccounts.UnrealizedFxGainFor("owner") },
            { "4200", LedgerAccounts.CapitalCallDefaultInterestIncomeFor("owner") },
            { "5060", LedgerAccounts.UnrealizedLossFor("owner") },
            { "5070", LedgerAccounts.RealizedFxLossOrDefault("owner") },
            { "5080", LedgerAccounts.UnrealizedFxLossFor("owner") },
            { "5090", LedgerAccounts.StockBorrowFeeExpenseFor("owner") },
            { "5200", LedgerAccounts.ManagementFeeExpenseFor("owner") },
            { "5210", LedgerAccounts.PerformanceFeeExpenseFor("owner") },
            { "5220", LedgerAccounts.FundOperatingExpenseFor("owner") },
            { "5230", LedgerAccounts.WithholdingTaxExpenseFor("owner") },
            { "5300", LedgerAccounts.DepreciationExpenseFor("owner") },
        };
    }

    /// <summary>Codes are permanent once posted: a change here is a governed rebook, not a refactor.</summary>
    [Theory]
    [MemberData(nameof(FundAndSharedAccounts))]
    public void FundAndSharedAccounts_KeepTheirApprovedCodes(string code, LedgerAccount account)
        => _chart.GetPostingReference(account)!.AccountCode.Should().Be(code);

    [Fact]
    public void Registrations_StateTypeNormalBalanceAndParentForEveryRole()
    {
        var all = StandardChartOfAccounts.Registrations;

        all.Select(item => item.Role).Should().BeEquivalentTo(Enum.GetValues<LedgerAccountRole>());
        all.Should().OnlyContain(item => item.ParentPath.StartsWith(
            item.AccountType == LedgerAccountType.Asset ? "Assets:"
            : item.AccountType == LedgerAccountType.Liability ? "Liabilities:"
            : item.AccountType == LedgerAccountType.Equity ? "Equity:"
            : item.AccountType == LedgerAccountType.Revenue ? "Revenue:" : "Expenses:"));
        all.Where(item => (item.NormalBalance == LedgerNormalBalance.Debit)
                != (item.AccountType is LedgerAccountType.Asset or LedgerAccountType.Expense))
            .Select(item => item.Role).Should().BeEquivalentTo(
                [LedgerAccountRole.LoanDiscount, LedgerAccountRole.AccumulatedDepreciation],
                "only contra accounts carry the side opposite their type");
    }

    [Fact]
    public void FundAccountWithoutItsOwner_IsNotRegistered()
    {
        _chart.TryGetRegistered(new LedgerAccount("Investor Capital", LedgerAccountType.Equity), out _).Should().BeFalse();
        var resolve = () => _chart.Resolve(LedgerAccountRole.ManagementFeeExpense);
        resolve.Should().Throw<ArgumentException>().WithParameterName("financialAccountId");
    }

    [Theory]
    [InlineData("Cash (EUR)", "USD")]
    [InlineData("Cash (EUR)", null)]
    [InlineData("Cash (eur)", "eur")]
    [InlineData("Cash (AAPL)", "AAPL")]
    [InlineData("Cash (Currency)", "EUR")]
    public void CurrencyCash_RequiresTheNameToMatchItsCurrencyCode(string name, string? symbol)
        => _chart.TryGetRegistered(new LedgerAccount(name, LedgerAccountType.Asset, symbol), out _).Should().BeFalse();

    [Fact]
    public void CurrencyCash_SharesOneCodeWhileKeepingBalancesSeparate()
    {
        var eur = _chart.Resolve(LedgerAccountRole.CashInCurrency, "broker", " eur ");
        var gbp = _chart.Resolve(LedgerAccountRole.CashInCurrency, "broker", "GBP");

        eur.Should().Be(LedgerAccounts.CashInCurrency("EUR", "broker")).And.NotBe(gbp);
        _chart.GetPostingReference(eur).Should().Be(_chart.GetPostingReference(gbp));
        var resolve = () => _chart.Resolve(LedgerAccountRole.CashInCurrency, "broker");
        resolve.Should().Throw<ArgumentException>().WithParameterName("symbol");
    }

    [Theory]
    [InlineData("7999")]
    [InlineData("not-registered")]
    public void ResolveCode_DoesNotInferAnAccountFromItsCode(string code)
    {
        var resolve = () => StandardChartOfAccounts.Instance.ResolveCode(code);
        resolve.Should().Throw<ArgumentException>().WithParameterName("code");
    }

    [Fact]
    public void TryGetRegistered_DoesNotGuessFromNamesOrScopes()
    {
        _chart.TryGetRegistered(new LedgerAccount("Assets:Cash", LedgerAccountType.Asset), out _).Should().BeFalse();
        _chart.TryGetRegistered(new LedgerAccount("Cash", LedgerAccountType.Liability), out _).Should().BeFalse();
        // Instrument accounts need their symbol; unscoped roles refuse one.
        _chart.TryGetRegistered(new LedgerAccount("Securities", LedgerAccountType.Asset), out _).Should().BeFalse();
        _chart.TryGetRegistered(new LedgerAccount("Cash", LedgerAccountType.Asset, Symbol: "AAPL"), out _).Should().BeFalse();
        // Only the canonical scope Resolve produces is registered.
        _chart.TryGetRegistered(new LedgerAccount("Securities", LedgerAccountType.Asset, Symbol: "aapl"), out _).Should().BeFalse();
        _chart.TryGetRegistered(new LedgerAccount("Cash", LedgerAccountType.Asset, FinancialAccountId: " broker-1"), out _).Should().BeFalse();
        // Loan roles are registered only with the loan they belong to.
        _chart.TryGetRegistered(_chart.GetDefinition(LedgerAccountRole.LoanPrincipal), out _).Should().BeFalse();
    }
}
