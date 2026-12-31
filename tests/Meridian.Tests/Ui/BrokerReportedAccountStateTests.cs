using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.Ui.Shared.Services;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// A broker's statement about an account and the treasury margin figure built from it. The rule under
/// test throughout: what a broker did not report is unknown, never "no" and never zero.
/// </summary>
public sealed class BrokerReportedAccountStateTests
{
    private static readonly Guid Fund = Guid.Parse("5d1f3c02-9a6b-4f1e-8d27-0b9c4e6a7f31");
    private static readonly DateTimeOffset Synced = new(2026, 12, 7, 14, 30, 0, TimeSpan.Zero);
    private static readonly WorkstationBrokerageAccountLinkDto Link =
        new(Fund, "ibkr", "U100", "IB U100", Synced.AddDays(-30), ConnectionId: "ib-live");

    [Fact]
    public void From_NoPortfolio_ReportsNothing()
    {
        var state = BrokerReportedAccountState.From(Fund, Link, portfolio: null, Synced);

        state.ReportedAt.Should().BeNull();
        state.Cash.Should().BeNull();
        state.MarginDebit.Should().BeNull();
        state.TradingBlocked.Should().BeNull();
        state.ConnectionId.Should().Be("ib-live");
        state.SyncedAt.Should().Be(Synced);
    }

    [Fact]
    public void From_PortfolioWithoutAccountEvidence_KeepsTheGapsAndNoFigures()
    {
        var portfolio = Portfolio(account: null) with
        {
            CompletenessIssues = ["Broker cash (TotalCashValue) was not reported; the cash figure is a placeholder, not a balance."]
        };

        var state = BrokerReportedAccountState.From(Fund, Link, portfolio, Synced);

        state.ReportedAt.Should().BeNull();
        state.Cash.Should().BeNull("the zero on the balance is a placeholder, not the broker's figure");
        state.MarginDebit.Should().BeNull();
        state.CompletenessIssues.Should().ContainSingle().Which.Should().StartWith("Broker cash");
    }

    [Fact]
    public void From_AccountEvidenceForAnotherAccount_IsNotAttributedToThisOne()
    {
        var state = BrokerReportedAccountState.From(Fund, Link, Portfolio(Account(cash: 5_000m) with { AccountId = "U999" }), Synced);

        state.ReportedAt.Should().BeNull();
        state.Cash.Should().BeNull();
    }

    // Whether a cash figure can show a loan is the gateway's knowledge. Nothing is derived here.
    [Theory]
    [InlineData(-12_500.50)]
    [InlineData(0)]
    [InlineData(40_000)]
    public void From_NoLoanFigure_LeavesTheDebitUnknownWhateverTheCash(decimal cash)
    {
        var state = BrokerReportedAccountState.From(Fund, Link, Portfolio(Account(cash)), Synced);

        state.Cash.Should().Be(cash);
        state.MarginDebit.Should().BeNull();
    }

    // A gateway can restate a short position as a borrow row. Only a row that adds a term is a report.
    [Fact]
    public void From_BorrowRows_AreABorrowReportOnlyWhenOneStatesATermForThisAccount()
    {
        BrokerageBorrowPositionSnapshotDto shortOnly = new("XYZ", -100m, BrokerageBorrowStatus.Unknown, "USD", AccountId: "U100");

        bool Reported(params BrokerageBorrowPositionSnapshotDto[]? rows) => BrokerReportedAccountState.From(
            Fund, Link, Portfolio(Account(cash: 10m)) with { BorrowPositions = rows }, Synced).BorrowTermsReported;

        Reported(null).Should().BeFalse();
        Reported([]).Should().BeFalse();
        Reported(shortOnly).Should().BeFalse();
        Reported(shortOnly with { BorrowRate = 0m }).Should().BeTrue("a reported zero rate is a report");
        Reported(shortOnly with { Status = BrokerageBorrowStatus.Recalled }).Should().BeTrue();
        Reported(shortOnly with { BorrowRate = 0.03m, AccountId = "U999" }).Should().BeFalse("the terms are another account's");
    }

    [Fact]
    public void From_BorrowRows_KeepTermsAvailabilityAndCollateralApart()
    {
        BrokerageBorrowPositionSnapshotDto row = new("XYZ", -100m, BrokerageBorrowStatus.Unknown, "USD", AccountId: "U100");

        (bool Terms, bool Available, bool Collateral) Reported(BrokerageBorrowPositionSnapshotDto borrow)
        {
            var state = BrokerReportedAccountState.From(
                Fund, Link, Portfolio(Account(cash: 10m)) with { BorrowPositions = [borrow] }, Synced);
            return (state.BorrowTermsReported, state.BorrowAvailabilityReported, state.CollateralReported);
        }

        Reported(row).Should().Be((false, false, false));
        Reported(row with { BorrowRate = 0.03m }).Should().Be((true, false, false));
        Reported(row with { AvailableQuantity = 0m }).Should().Be((false, true, false), "a reported zero is a report");
        Reported(row with { Collateral = 5_000m }).Should().Be((false, false, true));
        Reported(row with { Collateral = 5_000m, AvailableQuantity = 1m, AccountId = "U999" }).Should().Be((false, false, false));
    }

    [Fact]
    public void From_ReportedZeroLoan_IsAReportedZero()
    {
        var state = BrokerReportedAccountState.From(Fund, Link, Portfolio(Account(cash: 40_000m) with { MarginLoan = 0m }), Synced);

        state.MarginDebit.Should().Be(0m);
    }

    [Fact]
    public void From_ReportedLoanFigure_IsUsedAsReported()
    {
        // A broker can report a loan that differs from the cash debit, for example across currencies.
        var state = BrokerReportedAccountState.From(Fund, Link, Portfolio(Account(cash: -1_000m) with { MarginLoan = 1_750m }), Synced);

        state.MarginDebit.Should().Be(1_750m);
    }

    [Fact]
    public void From_SourceWithoutBlockFlags_LeavesBlocksUnknown()
    {
        var account = Account(cash: 10m) with
        {
            SourceAttributes = new Dictionary<string, string> { [BrokerReportedAccountState.BlocksNotReportedAttribute] = "false" }
        };

        var state = BrokerReportedAccountState.From(Fund, Link, Portfolio(account), Synced);

        state.AccountBlocked.Should().BeNull("the snapshot's default false is not the broker's statement");
        state.TransfersBlocked.Should().BeNull();
        state.TradingBlocked.Should().BeNull();
        state.ShortingEnabled.Should().BeNull();
        state.MarginRegime.Should().BeNull("an unknown margin type is not a type");
    }

    [Fact]
    public void From_SourceWithBlockFlags_ReportsThem()
    {
        var account = Account(cash: 10m) with
        {
            AccountBlocked = true,
            TransfersBlocked = false,
            TradingBlocked = true,
            ShortingEnabled = false,
            MarginRegime = BrokerageMarginRegime.PortfolioMargin,
            OptionsTradingLevel = 3,
            Restrictions = ["closing_only"]
        };

        var state = BrokerReportedAccountState.From(Fund, Link, Portfolio(account), Synced);

        state.AccountBlocked.Should().BeTrue();
        state.TransfersBlocked.Should().BeFalse();
        state.TradingBlocked.Should().BeTrue();
        state.ShortingEnabled.Should().BeFalse();
        state.MarginRegime.Should().Be("PortfolioMargin");
        state.OptionsTradingLevel.Should().Be(3);
        state.Restrictions.Should().Equal("closing_only");
        state.ReportedAt.Should().Be(Synced.AddMinutes(-1));
    }

    // ---- Balances the adapters already read ----

    [Fact]
    public void From_SettledCashAndMarginFigures_AreRetainedAsReported()
    {
        var account = Account(cash: 40_000m) with
        {
            SettledCash = 31_250.75m,
            UnsettledCash = 8_749.25m,
            InitialMargin = 90_000m,
            RegTBuyingPower = 320_000m,
            SpecialMemorandumAccount = 160_000m,
            LongMarketValue = 260_000m,
            ShortMarketValue = -50_000m
        };

        var state = BrokerReportedAccountState.From(Fund, Link, Portfolio(account), Synced);

        state.SettledCash.Should().Be(31_250.75m);
        state.UnsettledCash.Should().Be(8_749.25m);
        state.InitialMargin.Should().Be(90_000m);
        state.RegTBuyingPower.Should().Be(320_000m);
        state.SpecialMemorandumAccount.Should().Be(160_000m);
        state.LongMarketValue.Should().Be(260_000m);
        state.ShortMarketValue.Should().Be(-50_000m, "the broker's sign is kept");
        state.Cash.Should().Be(40_000m, "settled cash never replaces the cash figure");
        state.BuyingPower.Should().Be(400_000m, "Regulation T buying power is a separate figure");
    }

    [Fact]
    public void From_FiguresTheBrokerOmitted_StayUnknown_AndAreNotDerivedFromCash()
    {
        var state = BrokerReportedAccountState.From(Fund, Link, Portfolio(Account(cash: 40_000m)), Synced);

        state.SettledCash.Should().BeNull("total cash is not evidence of settled cash");
        state.UnsettledCash.Should().BeNull();
        state.InitialMargin.Should().BeNull();
        state.RegTBuyingPower.Should().BeNull();
        state.SpecialMemorandumAccount.Should().BeNull();
    }

    [Fact]
    public void From_ReportedZeroSettledCash_IsAReportedZero()
    {
        var state = BrokerReportedAccountState.From(Fund, Link, Portfolio(Account(cash: 5_000m) with { SettledCash = 0m }), Synced);

        state.SettledCash.Should().Be(0m);
    }

    [Fact]
    public void From_AnAccountWithNoReportedCurrency_WithholdsEveryAmountThatNeedsOne()
    {
        var account = Account(cash: 40_000m) with
        {
            SettledCash = 31_250.75m,
            InitialMargin = 90_000m,
            MarginLoan = 1_500m,
            TransfersBlocked = true,
            Gaps = BrokerageBalanceGaps.Currency
        };

        var state = BrokerReportedAccountState.From(Fund, Link, Portfolio(account), Synced);

        state.Currency.Should().BeNull();
        state.SettledCash.Should().BeNull("an amount with no denomination cannot be placed in a currency");
        state.InitialMargin.Should().BeNull();

        var report = BrokeragePortfolioSyncService.DescribeProfileReport(state, account.AsOf, BrokerObservationFreshnessDto.Current);
        report.TransfersBlocked.Should().BeTrue();
        report.SettledCash.Should().BeNull();
        report.MarginDebit.Should().BeNull();
        report.BuyingPower.Should().BeNull();
    }

    [Fact]
    public void From_CarriesTheEnvironmentTheLinkStates_AndNothingWhenItStatesNone()
    {
        var paper = Link with { Environment = " paper " };

        BrokerReportedAccountState.From(Fund, paper, Portfolio(Account(cash: 1m)), Synced).Environment.Should().Be("paper");
        BrokerReportedAccountState.From(Fund, paper, portfolio: null, Synced).Environment.Should().Be("paper");
        BrokerReportedAccountState.From(Fund, Link, Portfolio(Account(cash: 1m)), Synced).Environment.Should().BeNull();
    }

    // ---- Treasury margin ----

    [Fact]
    public void Margin_SumsReportedDebitPerCurrency_AndNeverAcrossCurrencies()
    {
        var result = TreasuryMarginBasis.Build(
        [
            MarginAccount("USD", State(cash: -12_500m, "USD", Synced.AddHours(-3))),
            MarginAccount("USD", State(cash: 40_000m, "USD", Synced.AddHours(-1))),
            MarginAccount("EUR", State(cash: -7_000m, "EUR", Synced.AddHours(-2)))
        ], "USD");

        // Hand-computed: USD 12,500 + 0; EUR 7,000 stays EUR.
        result.ReportingMarginDebit.Should().Be(12_500m);
        result.Positions.Should().Equal(
            new TreasuryMarginPositionDto("USD", true, 12_500m, 2, 0, Synced.AddHours(-3), Synced.AddHours(-1)),
            new TreasuryMarginPositionDto("EUR", false, 7_000m, 1, 0, Synced.AddHours(-2), Synced.AddHours(-2)));
        result.Highlights.Should().Equal(
            "Margin debit reported in other currencies (7,000.00 EUR) is shown separately and is not converted into USD.",
            "Reported cash is already net of the margin debit for 2 brokerage account(s); taking the debit off cash again would count the loan twice.");
    }

    [Fact]
    public void Margin_BrokerThatReportedNothing_IsUnknownNotZero()
    {
        var result = TreasuryMarginBasis.Build(
        [
            MarginAccount("USD", state: null),
            MarginAccount("USD", BrokerReportedAccountState.NotReported(Guid.NewGuid(), Link, Synced))
        ], "USD");

        result.ReportingMarginDebit.Should().Be(0m, "the legacy total has no way to say unknown");
        var position = result.Positions.Should().ContainSingle().Subject;
        position.ReportedMarginDebit.Should().BeNull("no broker reported, so the debit is not known to be zero");
        position.AccountsWithoutObservation.Should().Be(2);
        position.OldestObservationAt.Should().BeNull();
        result.Highlights.Should().Equal(
            "2 brokerage accounts' margin debit is unknown (no broker report, or figures that cannot show a loan) and is not counted as zero.");
    }

    [Fact]
    public void Margin_BrokerWhoseFiguresCannotShowALoan_IsUnknownNotZero()
    {
        // Cash was reported (a net credit) but the broker gives no loan figure.
        var netCredit = BrokerReportedAccountState.From(Fund, Link, Portfolio(Account(cash: 40_000m)), Synced);

        var position = TreasuryMarginBasis.Build([MarginAccount("USD", netCredit)], "USD").Positions.Single();

        position.ReportedMarginDebit.Should().BeNull();
        position.AccountsWithoutObservation.Should().Be(1);
    }

    [Fact]
    public void Margin_ReportedCashWithNoDebit_IsAReportedZero()
    {
        var result = TreasuryMarginBasis.Build([MarginAccount("USD", State(cash: 1_000m, "USD", Synced))], "USD");

        result.Positions.Single().ReportedMarginDebit.Should().Be(0m);
        result.Highlights.Should().BeEmpty();
    }

    [Fact]
    public void Margin_OneObservedAndOneNot_SumsOnlyTheObservedAndSaysSo()
    {
        var result = TreasuryMarginBasis.Build(
        [
            MarginAccount("USD", State(cash: -500m, "USD", Synced)),
            MarginAccount("USD", state: null)
        ], "USD");

        var position = result.Positions.Single();
        position.ReportedMarginDebit.Should().Be(500m);
        (position.AccountCount, position.AccountsWithoutObservation).Should().Be((2, 1));
        result.Highlights.Should().Equal(
            "Reported cash is already net of the margin debit for 1 brokerage account(s); taking the debit off cash again would count the loan twice.",
            "1 brokerage account's margin debit is unknown (no broker report, or figures that cannot show a loan) and is not counted as zero.");
    }

    [Fact]
    public void Margin_NoBrokerageAccounts_HasNoPositions()
    {
        var result = TreasuryMarginBasis.Build([], "USD");

        result.Positions.Should().BeEmpty();
        result.ReportingMarginDebit.Should().Be(0m);
    }

    [Theory]
    [InlineData(AccountTypeDto.Brokerage, true)]
    [InlineData(AccountTypeDto.PrimeBroker, true)]
    [InlineData(AccountTypeDto.Margin, true)]
    [InlineData(AccountTypeDto.Bank, false)]
    [InlineData(AccountTypeDto.Custody, false)]
    public void Margin_OnlyBrokerageAccountsCanCarryIt(AccountTypeDto type, bool expected)
        => TreasuryMarginBasis.CanCarryMargin(type).Should().Be(expected);

    // ---- Fixtures ----

    private static TreasuryMarginAccount MarginAccount(string baseCurrency, BrokerReportedAccountStateDto? state)
        => new(Guid.NewGuid(), baseCurrency, state);

    // A single-currency broker: the loan is the cash debit, and no debit is a reported zero.
    private static BrokerReportedAccountStateDto State(decimal cash, string currency, DateTimeOffset reportedAt)
        => BrokerReportedAccountState.From(Fund, Link,
            Portfolio(Account(cash) with { Currency = currency, AsOf = reportedAt, MarginLoan = Math.Max(0m, -cash) }), Synced);

    private static BrokerageAccountSnapshotDto Account(decimal cash)
        => new("ibkr", "U100", Synced.AddMinutes(-1), "USD", "active", BrokerageMarginRegime.Unknown,
            Cash: cash, Equity: 250_000m, BuyingPower: 400_000m);

    private static BrokeragePortfolioSnapshotDto Portfolio(BrokerageAccountSnapshotDto? account)
        => new(
            new BrokerageExternalAccountDto("ibkr", "U100", "IB U100", "active", "USD", Synced),
            new BrokerageBalanceSnapshotDto(account?.Cash ?? 0m, account?.Equity ?? 0m, account?.BuyingPower ?? 0m, "USD"),
            [],
            Synced,
            AccountSnapshot: account);
}
