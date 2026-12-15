using FluentAssertions;
using Meridian.Execution.Sdk;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

/// <summary>
/// Amounts reported by a provider in a different currency from the internal ledger snapshot are not
/// comparable. These scenarios pin that the cash, securities and total-equity checks block instead
/// of reporting a cross-currency "variance" (or a coincidental cross-currency "match").
/// </summary>
public sealed partial class ProviderLedgerReconciliationServiceTests
{
    [Fact]
    public async Task Scenario_ProviderLedgerReconciliation_ProviderReportsAnotherCurrency_BlocksAmountChecksInsteadOfComparing()
    {
        var root = CreateTempRoot();
        try
        {
            // The internal snapshot is USD 50,000 cash / 18,750 securities. The provider reports the
            // same digits in CAD. Before the guard, the cash check "matched" because 50,000 == 50,000
            // even though CAD 50,000 is roughly USD 36,600.
            await using var fixture = await CreateFixtureAsync(
                root,
                includeSecurityLookup: true,
                portfolioAdapter: new ForeignCurrencyPortfolioAdapter("CAD"));

            var detail = await fixture.RunReconciliationAsync(
                fixture.AccountId,
                new ProviderLedgerReconciliationRequestDto(RequestedBy: "ops-user"));

            var cash = detail.Checks.Should().ContainSingle(check => check.CheckId == "cash-balance").Subject;
            cash.Status.Should().Be(ProviderLedgerReconciliationCheckStatusDto.Blocked);
            cash.ActualAmount.Should().BeNull("no CAD amount may be presented as a USD comparison");
            cash.Variance.Should().BeNull("a cross-currency difference is not a variance");

            detail.Checks.Should().ContainSingle(check => check.CheckId == "securities-market-value")
                .Which.Status.Should().Be(ProviderLedgerReconciliationCheckStatusDto.Blocked);
            detail.Checks.Should().ContainSingle(check => check.CheckId == "total-equity")
                .Which.Status.Should().Be(ProviderLedgerReconciliationCheckStatusDto.Blocked);

            detail.Breaks.Select(static row => row.Code).Should().Contain(
            [
                "CASH_BALANCE_CURRENCY_MISMATCH",
                "SECURITIES_MARKET_VALUE_CURRENCY_MISMATCH",
                "TOTAL_EQUITY_CURRENCY_MISMATCH"
            ]);
            detail.Breaks.Select(static row => row.Code).Should().NotContain(
                ["CASH_BALANCE_MISMATCH", "SECURITIES_MARKET_VALUE_MISMATCH", "TOTAL_EQUITY_MISMATCH"]);
            detail.Summary.Status.Should().NotBe(ProviderLedgerReconciliationStatusDto.Matched);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task Scenario_ProviderLedgerReconciliation_SameCurrencyInOtherCase_StillCompares()
    {
        var root = CreateTempRoot();
        try
        {
            await using var fixture = await CreateFixtureAsync(
                root,
                includeSecurityLookup: true,
                portfolioAdapter: new ForeignCurrencyPortfolioAdapter("usd"));

            var detail = await fixture.RunReconciliationAsync(
                fixture.AccountId,
                new ProviderLedgerReconciliationRequestDto(RequestedBy: "ops-user"));

            detail.Checks.Should().Contain(check => check.CheckId == "cash-balance"
                && check.Status == ProviderLedgerReconciliationCheckStatusDto.Matched);
            detail.Checks.Should().Contain(check => check.CheckId == "securities-market-value"
                && check.Status == ProviderLedgerReconciliationCheckStatusDto.Matched);
            detail.Breaks.Should().NotContain(row => row.Code.EndsWith("_CURRENCY_MISMATCH", StringComparison.Ordinal));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Theory]
    [InlineData("USD", "USD", false)]
    [InlineData("USD", " usd ", false)]
    [InlineData("USD", "CAD", true)]
    [InlineData("", "CAD", false)]
    [InlineData("USD", null, false)]
    public void DescribeCurrencyConflict_OnlyDeclaredDifferentCodesConflict(string? ledger, string? provider, bool conflicts)
        => (ProviderLedgerReconciliationService.DescribeCurrencyConflict(ledger, provider) is not null)
            .Should().Be(conflicts);

    [Theory]
    [InlineData(BrokerageBalanceGaps.Cash, "cash-balance", "total-equity")]
    [InlineData(BrokerageBalanceGaps.Equity, "total-equity", "cash-balance")]
    public async Task MissingProviderAmount_BlocksOnlyTheAffectedComparison(
        BrokerageBalanceGaps gaps, string blockedCheck, string comparableCheck)
    {
        var root = CreateTempRoot();
        try
        {
            await using var fixture = await CreateFixtureAsync(root, includeSecurityLookup: true,
                portfolioAdapter: new ForeignCurrencyPortfolioAdapter("USD", gaps));

            var detail = await fixture.RunReconciliationAsync(
                fixture.AccountId, new ProviderLedgerReconciliationRequestDto(RequestedBy: "ops-user"));

            var check = detail.Checks.Should().ContainSingle(row => row.CheckId == blockedCheck).Subject;
            check.Status.Should().Be(ProviderLedgerReconciliationCheckStatusDto.Blocked);
            check.ActualAmount.Should().BeNull();
            check.Variance.Should().BeNull();
            detail.Checks.Should().Contain(row => row.CheckId == comparableCheck
                && row.Status == ProviderLedgerReconciliationCheckStatusDto.Matched);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    private sealed class ForeignCurrencyPortfolioAdapter(string currency,
        BrokerageBalanceGaps gaps = BrokerageBalanceGaps.None) : IBrokeragePortfolioSync
    {
        public string ProviderId => "alpaca";

        public Task<BrokeragePortfolioSnapshotDto> GetPortfolioSnapshotAsync(
            string externalAccountId,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            var retrievedAt = DateTimeOffset.UtcNow;
            return Task.FromResult(new BrokeragePortfolioSnapshotDto(
                new BrokerageExternalAccountDto("alpaca", externalAccountId, "Provider Ledger Account", "active", currency, retrievedAt),
                new BrokerageBalanceSnapshotDto(50_000m, 68_750m, 70_000m, currency) { Gaps = gaps },
                [
                    new BrokeragePositionSnapshotDto(
                        "AAPL",
                        100m,
                        150m,
                        187.5m,
                        18_750m,
                        3_750m,
                        "Equity",
                        "Apple Inc.",
                        "pos-aapl",
                        currency)
                ],
                retrievedAt));
        }
    }
}
