using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Shared.Services;
using Xunit;

namespace Meridian.Tests.Application.Services;

public sealed class TreasuryCashBasisTests
{
    private static readonly DateOnly December1 = new(2026, 12, 1);

    [Fact]
    public void Build_UsdAndEurAccounts_TotalsOnlyTheReportingCurrency()
    {
        var result = TreasuryCashBasis.Build(
            [
                Account("USD", cash: 100m, observed: December1),
                Account("EUR", cash: 50m, observed: December1, pending: 12m)
            ],
            "USD");

        result.ReportingCash.Should().Be(100m, "EUR 50 is not USD and no FX basis is supplied");
        result.ReportingPendingSettlement.Should().Be(0m);
        result.Positions.Select(static position => position.Currency).Should().Equal("USD", "EUR");
        var eur = result.Positions[1];
        eur.IsReportingCurrency.Should().BeFalse();
        eur.ReportedCash.Should().Be(50m);
        eur.ReportedPendingSettlement.Should().Be(12m, "the source-reported EUR pending settlement survives in EUR");
        result.Highlights.Should().Contain(
            "Cash reported in other currencies (50.00 EUR with 12.00 EUR pending settlement) is shown separately and is not converted into USD.");
    }

    [Fact]
    public void Build_OtherCurrencyWithoutReportedPendingSettlement_NamesOnlyItsCash()
    {
        var result = TreasuryCashBasis.Build(
            [
                Account("USD", cash: 100m, observed: December1, pending: 0m),
                Account("EUR", cash: 50m, observed: December1, pending: 0m)
            ],
            "USD");

        result.Highlights.Should().ContainSingle().Which.Should().Be(
            "Cash reported in other currencies (50.00 EUR) is shown separately and is not converted into USD.");
    }

    [Fact]
    public void Build_ReportingInEur_MovesTheTotalToTheEurPosition()
    {
        var result = TreasuryCashBasis.Build(
            [
                Account("USD", cash: 100m, observed: December1),
                Account("EUR", cash: 50m, observed: December1, pending: 12m)
            ],
            " eur ");

        result.ReportingCurrency.Should().Be("EUR");
        result.ReportingCash.Should().Be(50m);
        result.ReportingPendingSettlement.Should().Be(12m);
        result.Positions[0].Currency.Should().Be("EUR", "the reporting currency is listed first");
    }

    [Fact]
    public void Build_AccountWithoutObservation_IsUnknownAndNotAZeroBalance()
    {
        var result = TreasuryCashBasis.Build(
            [
                Account("USD", cash: 100m, observed: December1),
                Account("USD", cash: 0m, observed: null),
                Account("GBP", cash: 0m, observed: null)
            ],
            "USD");

        var usd = result.Positions.Single(static position => position.Currency == "USD");
        usd.ReportedCash.Should().Be(100m);
        usd.AccountCount.Should().Be(2);
        usd.AccountsWithoutObservation.Should().Be(1);

        var gbp = result.Positions.Single(static position => position.Currency == "GBP");
        gbp.ReportedCash.Should().BeNull("no GBP account has reported a balance");
        gbp.ReportedPendingSettlement.Should().BeNull();
        gbp.LatestObservationDate.Should().BeNull();

        result.Highlights.Should().Contain(
            "2 account(s) have no balance observation; their cash is unknown and is not counted as zero.");
        result.Highlights.Should().NotContain(highlight => highlight.Contains("other currencies"),
            "an unobserved GBP account reports no cash to show separately");
    }

    [Fact]
    public void Build_ReportedZeroBalance_IsAnObservationOfZero()
    {
        var result = TreasuryCashBasis.Build([Account("USD", cash: 0m, observed: December1, pending: 0m)], "USD");

        var usd = result.Positions.Should().ContainSingle().Which;
        usd.ReportedCash.Should().Be(0m);
        usd.ReportedPendingSettlement.Should().Be(0m);
        usd.AccountsWithoutObservation.Should().Be(0);
        usd.AccountsWithoutPendingSettlement.Should().Be(0);
        result.Highlights.Should().BeEmpty();
        result.Note.Should().BeNull();
    }

    [Fact]
    public void Build_PendingSettlementReportedByOneOfTwoAccounts_SumsOnlyTheReportedOne()
    {
        var result = TreasuryCashBasis.Build(
            [
                Account("USD", cash: 2_500m, observed: December1, pending: 150m),
                Account("USD", cash: 750m, observed: December1)
            ],
            "USD");

        result.ReportingCash.Should().Be(3_250m);
        result.ReportingPendingSettlement.Should().Be(150m);
        result.Positions.Single().AccountsWithoutPendingSettlement.Should().Be(1);
        result.Highlights.Should().ContainSingle().Which.Should().Be(
            "Pending settlement was not reported for 1 of 2 observed account(s); the pending total covers only the accounts that reported it.");
    }

    [Fact]
    public void Build_SnapshotCurrencyDiffersFromAccountBaseCurrency_GroupsByTheReportedCurrency()
    {
        var result = TreasuryCashBasis.Build(
            [Account("USD", cash: 40m, observed: December1, pending: 0m, balanceCurrency: "CAD")],
            "USD");

        result.ReportingCash.Should().Be(0m, "the balance was reported in CAD");
        result.Positions.Should().ContainSingle().Which.Currency.Should().Be("CAD");
    }

    [Fact]
    public void Build_ObservationsOnDifferentDates_StatesTheDateRange()
    {
        var result = TreasuryCashBasis.Build(
            [
                Account("USD", cash: 10m, observed: new DateOnly(2026, 11, 3), pending: 0m),
                Account("USD", cash: 20m, observed: December1, pending: 0m)
            ],
            "USD");

        var usd = result.Positions.Single();
        usd.OldestObservationDate.Should().Be(new DateOnly(2026, 11, 3));
        usd.LatestObservationDate.Should().Be(December1);
        result.Highlights.Should().ContainSingle().Which.Should().Be(
            "Cash observations span 2026-11-03 to 2026-12-01; the total combines balances reported on different dates.");
    }

    [Fact]
    public void Build_BlankObservedCurrency_WithholdsBothTotalsWithoutLosingCoverage()
    {
        var result = TreasuryCashBasis.Build(
            [Account("USD", cash: 40m, observed: December1, pending: -15m, balanceCurrency: " ")], "USD");
        var position = result.Positions.Should().ContainSingle().Which;
        position.Currency.Should().Be(TreasuryCashBasis.UnspecifiedCurrency);
        position.ReportedCash.Should().BeNull();
        position.ReportedPendingSettlement.Should().BeNull();
        position.AccountsWithoutObservation.Should().Be(0);
        result.Note.Should().Contain("excluded").And.NotContain("40");
    }

    [Fact]
    public void Build_NoAccounts_ReturnsNoPositionsAndZeroTotals()
    {
        var result = TreasuryCashBasis.Build([], null);

        result.ReportingCurrency.Should().Be(TreasuryCashBasis.UnspecifiedCurrency);
        result.Positions.Should().BeEmpty();
        result.ReportingCash.Should().Be(0m);
        result.Note.Should().BeNull();
    }

    private static FundAccountSummary Account(
        string baseCurrency,
        decimal cash,
        DateOnly? observed,
        decimal? pending = null,
        string? balanceCurrency = null)
        => new(
            AccountId: Guid.NewGuid(),
            AccountType: AccountTypeDto.Bank,
            AccountCode: "ACC",
            DisplayName: "Account",
            BaseCurrency: baseCurrency,
            Institution: null,
            IsActive: true,
            CashBalance: cash,
            SecuritiesMarketValue: 0m,
            NetAssetValue: cash,
            LastSnapshotDate: observed,
            ReconciliationRuns: 0,
            OpenBreaks: 0,
            PortfolioId: null,
            LedgerReference: null,
            BankName: null,
            AccountNumberMasked: null,
            ReportedPendingSettlement: pending,
            BalanceCurrency: observed is null ? null : balanceCurrency ?? baseCurrency);
}
