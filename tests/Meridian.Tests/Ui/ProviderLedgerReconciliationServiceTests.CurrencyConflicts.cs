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

            // The shadow book is built from the same amounts and must reach the same conclusion.
            foreach (var dimension in new[] { "account-cash", "positions-market-value", "total-equity", "unrealized-pnl" })
            {
                var line = detail.ShadowBookComparison!.Lines.Should().ContainSingle(row => row.Dimension == dimension).Subject;
                line.Status.Should().Be(ProviderLedgerReconciliationCheckStatusDto.Blocked, dimension);
                line.ProviderAmount.Should().BeNull();
                line.Variance.Should().BeNull();
                line.Reason.Should().Contain("CAD");
            }

            detail.Breaks.Should().NotContain(row => row.Code.StartsWith("SHADOW_BOOK_", StringComparison.Ordinal));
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
    [InlineData("GBP", "GBp", true)]
    [InlineData("ZAR", "ZAr", true)]
    [InlineData("GBP", "gbp", false)]
    [InlineData("GBP", null, false)]
    public void CurrencyConflict_SeparatesAMinorUnitFromItsMajorCurrency(string ledger, string? provider, bool conflicts)
        => (ProviderLedgerReconciliationService.DescribeCurrencyConflict(ledger, provider) is not null).Should().Be(conflicts);

    [Fact]
    public async Task InternalSnapshotWithoutSecuritiesValue_BlocksTotalEquityInsteadOfReportingThePortfolioAsABreak()
    {
        var root = CreateTempRoot();
        try
        {
            await using var fixture = await CreateFixtureAsync(root, includeSecurityLookup: true,
                internalSecuritiesMarketValue: null, portfolioAdapter: new ForeignCurrencyPortfolioAdapter("USD"));

            var detail = await fixture.RunReconciliationAsync(
                fixture.AccountId, new ProviderLedgerReconciliationRequestDto(RequestedBy: "ops-user"));

            var equity = detail.Checks.Should().ContainSingle(row => row.CheckId == "total-equity").Subject;
            equity.Status.Should().Be(ProviderLedgerReconciliationCheckStatusDto.Blocked);
            equity.Variance.Should().BeNull("50,000 of cash is not comparable with 68,750 of equity");
            detail.Breaks.Select(static row => row.Code).Should().Contain("INTERNAL_TOTAL_EQUITY_INCOMPLETE")
                .And.NotContain("TOTAL_EQUITY_MISMATCH");
            detail.ShadowBookComparison!.Lines.Should().ContainSingle(row => row.Dimension == "total-equity")
                .Which.InternalAmount.Should().BeNull();
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task CustodianPositionInAnotherCurrency_BlocksValueButStillComparesQuantity()
    {
        var root = CreateTempRoot();
        try
        {
            // The custodian fixture line is USD; the provider reports the same digits in CAD.
            await using var fixture = await CreateFixtureAsync(root, includeSecurityLookup: true,
                recordCustodianPosition: true, portfolioAdapter: new ForeignCurrencyPortfolioAdapter("CAD"));

            var detail = await fixture.RunReconciliationAsync(
                fixture.AccountId, new ProviderLedgerReconciliationRequestDto(RequestedBy: "ops-user"));

            var lines = detail.ShadowBookComparison!.Lines;
            lines.Should().ContainSingle(row => row.Dimension == "position-quantity:AAPL")
                .Which.Status.Should().Be(ProviderLedgerReconciliationCheckStatusDto.Matched);
            lines.Should().ContainSingle(row => row.Dimension == "position-market-value:AAPL")
                .Which.Status.Should().Be(ProviderLedgerReconciliationCheckStatusDto.Blocked);
            // No primary check compares custodian lines, so the conflict must be raised here or nowhere.
            detail.Checks.Should().ContainSingle(row => row.CheckId == "shadow-book:position-market-value:AAPL")
                .Which.Status.Should().Be(ProviderLedgerReconciliationCheckStatusDto.Blocked);
            detail.Breaks.Should().Contain(row => row.Code.StartsWith("SHADOW_BOOK_POSITION_MARKET_VALUE")
                && row.Code.EndsWith("_CURRENCY_MISMATCH"));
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

    [Fact]
    public async Task MissingPositionMarketValue_BlocksAnOtherwiseMatchingTotalAndPreservesCashComparison()
    {
        var root = CreateTempRoot();
        try
        {
            await using var fixture = await CreateFixtureAsync(root, includeSecurityLookup: true,
                recordCustodianPosition: true,
                portfolioAdapter: new ForeignCurrencyPortfolioAdapter("USD", positionGaps:
                    BrokeragePositionGaps.MarketValue | BrokeragePositionGaps.UnrealizedPnl | BrokeragePositionGaps.AverageEntryPrice));

            var detail = await fixture.RunReconciliationAsync(
                fixture.AccountId, new ProviderLedgerReconciliationRequestDto(RequestedBy: "ops-user"));

            var check = detail.Checks.Single(row => row.CheckId == "securities-market-value");
            check.Status.Should().Be(ProviderLedgerReconciliationCheckStatusDto.Blocked);
            check.ActualAmount.Should().BeNull();
            check.Variance.Should().BeNull();
            foreach (var dimension in new[] { "positions-market-value", "unrealized-pnl", "position-market-value:AAPL", "position-cost-basis:AAPL" })
            {
                var line = detail.ShadowBookComparison!.Lines.Single(row => row.Dimension == dimension);
                line.Status.Should().Be(ProviderLedgerReconciliationCheckStatusDto.Blocked, dimension);
                line.ProviderAmount.Should().BeNull();
                line.Variance.Should().BeNull();
            }
            detail.Checks.Should().Contain(row => row.CheckId == "cash-balance"
                && row.Status == ProviderLedgerReconciliationCheckStatusDto.Matched);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public void PositionAmounts_DoNotTurnUnknownComponentsIntoZeroOrPartialTotals()
    {
        PostedLedgerAccountReconciliationSource.KnownPositionTotal([null]).Should().BeNull();
        PostedLedgerAccountReconciliationSource.KnownPositionTotal([10m, null, 0m]).Should().BeNull();
        PostedLedgerAccountReconciliationSource.KnownPositionTotal([0m, 0m]).Should().Be(0m);
        PostedLedgerAccountReconciliationSource.KnownPositionTotal([4.27m, -1m]).Should().Be(3.27m);
    }

    private sealed class ForeignCurrencyPortfolioAdapter(string currency,
        BrokerageBalanceGaps gaps = BrokerageBalanceGaps.None,
        BrokeragePositionGaps positionGaps = BrokeragePositionGaps.None) : IBrokeragePortfolioSync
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
                        currency) { Gaps = positionGaps }
                ],
                retrievedAt));
        }
    }
}
