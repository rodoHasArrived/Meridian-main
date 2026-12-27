using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using DomainLedger = Meridian.Ledger.Ledger;

namespace Meridian.Tests.Ledger;

/// <summary>
/// The rules posting checks, statements, reconciliation and reporting share: what is cash, what book
/// net assets are, and which lines a report's scope covers. Expected values are written by hand.
/// </summary>
public sealed class LedgerSharedFactRulesTests
{
    private static readonly DateTimeOffset AsOf = new(2026, 7, 31, 23, 59, 59, TimeSpan.Zero);

    [Theory]
    // name, type, follows the cash convention, is posting-chart cash
    [InlineData("Cash", LedgerAccountType.Asset, true, true)]
    [InlineData("Cash (EUR)", LedgerAccountType.Asset, true, true)]
    [InlineData("cash", LedgerAccountType.Asset, true, false)]
    [InlineData("CASH (EUR)", LedgerAccountType.Asset, true, false)]
    [InlineData("Cash at Bank", LedgerAccountType.Asset, true, false)]
    [InlineData("Cash Clearing", LedgerAccountType.Asset, true, false)]
    [InlineData("Cash (EUR) reserve", LedgerAccountType.Asset, true, false)]
    [InlineData("Cash(EUR)", LedgerAccountType.Asset, true, false)]
    [InlineData("Petty Cash", LedgerAccountType.Asset, false, false)]
    [InlineData("Securities", LedgerAccountType.Asset, false, false)]
    [InlineData("Cash Interest Income", LedgerAccountType.Revenue, false, false)]
    [InlineData("Cash", LedgerAccountType.Liability, false, false)]
    [InlineData("Cash", LedgerAccountType.Equity, false, false)]
    [InlineData("Cash", LedgerAccountType.Expense, false, false)]
    public void CashAccounts_AreClassifiedByTypeAndName(string name, LedgerAccountType type, bool cash, bool postingChartCash)
    {
        var account = new LedgerAccount(name, type);

        LedgerCashAccounts.IsCash(account).Should().Be(cash);
        LedgerCashAccounts.IsPostingChartCash(account).Should().Be(postingChartCash);
    }

    [Fact]
    public void CashAccounts_TheLedgerCreates_PassBothRules()
    {
        foreach (var account in new[]
        {
            LedgerAccounts.Cash, LedgerAccounts.CashAccount("account-1"),
            LedgerAccounts.CashInCurrency("EUR"), LedgerAccounts.CashInCurrency("EUR", "account-1"),
        })
        {
            LedgerCashAccounts.IsCash(account).Should().BeTrue("{0} is cash", account);
            LedgerCashAccounts.IsPostingChartCash(account).Should().BeTrue("{0} is cash", account);
        }
    }

    [Fact]
    public void ACashName_DoesNotMakeAnAccountCash()
    {
        LedgerCashAccounts.HasCashName("Cash Interest Income").Should().BeTrue();
        LedgerCashAccounts.IsCash(LedgerAccounts.CashInterestIncome).Should().BeFalse();
    }

    [Fact]
    public void NetAssets_AreAssetsLessLiabilities_AndCanBeLimitedToOneFund()
    {
        // Fund A: 1,000 paid in, a 40 fee owed: 960. Fund B: 250 paid in. Together: 1,210.
        var ledger = new DomainLedger();
        Post(ledger, "a", (LedgerAccounts.Cash, 1_000m, 0m), (LedgerAccounts.CapitalAccount, 0m, 1_000m));
        Post(ledger, "a", (LedgerAccounts.ManagementFeeExpenseFor("a"), 40m, 0m), (LedgerAccounts.ManagementFeePayableFor("a"), 0m, 40m));
        Post(ledger, "b", (LedgerAccounts.Cash, 250m, 0m), (LedgerAccounts.CapitalAccount, 0m, 250m));

        LedgerFinancialStatementBuilder.NetAssetsAsOf(ledger, AsOf).Should().Be(1_210m);
        LedgerFinancialStatementBuilder.NetAssetsAsOf(ledger, AsOf, new LedgerLineDimensionSet(FundId: "a")).Should().Be(960m);
        LedgerFinancialStatementBuilder.NetAssetsAsOf(ledger, AsOf, new LedgerLineDimensionSet(FundId: "b")).Should().Be(250m);
        LedgerFinancialStatementBuilder.NetAssetsAsOf(ledger, AsOf.AddMonths(-2)).Should().Be(0m);
        LedgerFinancialStatementBuilder.BuildAsOf(ledger, AsOf).AccountingEquationVariance.Should().Be(0m);
    }

    [Fact]
    public void NetAssets_StayOutOfTheSerializedStatements()
    {
        var statements = LedgerFinancialStatementBuilder.BuildAsOf(new DomainLedger(), AsOf);

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(statements));

        json.RootElement.TryGetProperty("NetAssets", out _).Should().BeFalse("retained report packs are hashed");
        json.RootElement.TryGetProperty("AccountingEquationVariance", out _).Should().BeTrue();
    }

    [Theory]
    [InlineData("account-1", null, true)]
    [InlineData("account-1", "", true)]
    [InlineData("account-1", "  ", true)]
    [InlineData("account-1", "account-1", true)]
    [InlineData("account-1", " ACCOUNT-1 ", true)]
    [InlineData("account-1", "account-2", false)]
    [InlineData(null, "account-1", false)]
    [InlineData(null, null, true)]
    public void AScope_WithoutAnAccount_CoversEveryAccount(string? owner, string? requested, bool expected)
        => LedgerDimensionScope.MatchesFinancialAccount(
            new LedgerAccount("Cash", LedgerAccountType.Asset, FinancialAccountId: owner), requested).Should().Be(expected);

    [Theory]
    [InlineData("a", null, true)]
    [InlineData("a", "a", true)]
    [InlineData("a", "b", false)]
    public void ALine_IsInScope_OnlyWhenAccountAndDimensionsBothMatch(string fund, string? requestedFund, bool dimensionsMatch)
    {
        var ledger = new DomainLedger();
        Post(ledger, fund, (LedgerAccounts.CashAccount("account-1"), 10m, 0m), (LedgerAccounts.CapitalAccount, 0m, 10m));
        var line = ledger.Journal.Single().Lines.Single(static candidate => candidate.Debit == 10m);
        var dimensions = requestedFund is null ? null : new LedgerLineDimensionSet(FundId: requestedFund);

        LedgerDimensionScope.MatchesLine(line, "account-1", dimensions).Should().Be(dimensionsMatch);
        LedgerDimensionScope.MatchesLine(line, "account-2", dimensions).Should().BeFalse();
    }

    private static void Post(DomainLedger ledger, string fund,
        (LedgerAccount Account, decimal Debit, decimal Credit) debit, (LedgerAccount Account, decimal Debit, decimal Credit) credit)
    {
        var at = AsOf.AddDays(-5);
        var journal = Guid.NewGuid();
        var dimensions = new LedgerLineDimensionSet(FundId: fund);
        LedgerEntry Line((LedgerAccount Account, decimal Debit, decimal Credit) line)
            => new(Guid.NewGuid(), journal, at, line.Account, line.Debit, line.Credit, "shared rules", dimensions);
        ledger.Post(new JournalEntry(journal, at, "shared rules", [Line(debit), Line(credit)]));
    }
}
