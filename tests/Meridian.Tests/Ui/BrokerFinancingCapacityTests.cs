using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Shared.Services;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// Borrowing and margin room across linked broker accounts. Expected figures are worked by hand in
/// each test. The rules under test: nothing unreported is zero, buying power is neither cash nor
/// debt, currencies and environments are never added together, and one broker account is one debt.
/// </summary>
public sealed class BrokerFinancingCapacityTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 15, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(30);
    private static readonly Guid A = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly Guid B = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000002");
    private static readonly Guid C = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000003");

    [Fact]
    public void AMarginAccount_ShowsBorrowingBesideHeadroom_AndBuyingPowerAsNeither()
    {
        // Equity 250,000; maintenance 60,000; the account sync supplied excess liquidity 190,000.
        var state = State(A, "alpaca", "PA-1") with
        {
            Cash = -12_500m,
            Equity = 250_000m,
            BuyingPower = 400_000m,
            MarginDebit = 12_500m,
            MaintenanceMargin = 60_000m,
            ExcessLiquidity = 190_000m,
            InitialMargin = 90_000m,
            RegTBuyingPower = 320_000m
        };

        var report = BrokerFinancingCapacity.Build([state], Now, StaleAfter);

        var account = report.Accounts.Should().ContainSingle().Subject;
        account.Borrowed.Should().Be(12_500m);
        account.MaintenanceHeadroom.Should().Be(190_000m);
        account.HeadroomBasis.Should().Be(BrokerHeadroomBasisDto.ExcessLiquidityFromSync);
        account.HeadroomShareOfEquity.Should().Be(0.76m, "190,000 / 250,000");
        account.BorrowedShareOfEquity.Should().Be(0.05m, "12,500 / 250,000");
        account.BuyingPower.Should().Be(400_000m);
        account.RegTBuyingPower.Should().Be(320_000m);
        account.Cash.Should().Be(-12_500m);
        account.SettledCash.Should().BeNull("this broker reported no settled figure");
        account.Freshness.Should().Be(BrokerObservationFreshnessDto.Current);

        var total = report.Currencies.Should().ContainSingle().Subject;
        total.Borrowed.Should().Be(12_500m, "buying power of 400,000 is capacity and adds nothing to what is borrowed");
        total.SettledCash.Should().BeNull();
        total.AccountsWithoutSettledCash.Should().Be(1);
        total.SmallestMaintenanceHeadroom.Should().Be(190_000m);
        total.AccountsBelowMaintenance.Should().Be(0);
        report.Notes.Should().BeEmpty();
    }

    [Fact]
    public void Headroom_WithNoExcessLiquidityFigure_IsCalculatedFromTwoReportedFigures_AndSaysSo()
    {
        var state = State(A, "ibkr", "U100") with { Equity = 80_000m, MaintenanceMargin = 30_000.25m };

        var account = BrokerFinancingCapacity.Build([state], Now, StaleAfter).Accounts.Single();

        account.MaintenanceHeadroom.Should().Be(49_999.75m, "80,000 - 30,000.25");
        account.HeadroomBasis.Should().Be(BrokerHeadroomBasisDto.EquityLessMaintenanceMargin);
    }

    [Theory]
    [InlineData(null, 30_000)]
    [InlineData(80_000, null)]
    public void Headroom_WithOnlyOneOfEquityAndMaintenance_IsNotAvailable(int? equity, int? maintenance)
    {
        var state = State(A, "ibkr", "U100") with { Equity = equity, MaintenanceMargin = maintenance };

        var report = BrokerFinancingCapacity.Build([state], Now, StaleAfter);

        report.Accounts.Single().MaintenanceHeadroom.Should().BeNull();
        report.Accounts.Single().HeadroomBasis.Should().Be(BrokerHeadroomBasisDto.NotAvailable);
        report.Currencies.Single().SmallestMaintenanceHeadroom.Should().BeNull();
        report.Currencies.Single().AccountsWithoutHeadroom.Should().Be(1);
    }

    [Fact]
    public void AnAccountBelowMaintenance_IsCountedAndSaid_AndTheSmallestHeadroomIsTheDeficit()
    {
        var healthy = State(A, "alpaca", "PA-1") with { Equity = 100_000m, MaintenanceMargin = 25_000m, MarginDebit = 0m };
        // Equity 40,000 against a requirement of 46,500: 6,500 short.
        var called = State(B, "ibkr", "U200") with { Equity = 40_000m, MaintenanceMargin = 46_500m, MarginDebit = 55_000m };

        var report = BrokerFinancingCapacity.Build([healthy, called], Now, StaleAfter);

        var below = report.Accounts.Single(account => account.FundAccountId == B);
        below.MaintenanceHeadroom.Should().Be(-6_500m);
        below.HeadroomShareOfEquity.Should().Be(-0.1625m, "-6,500 / 40,000");
        below.BorrowedShareOfEquity.Should().Be(1.375m, "55,000 / 40,000");
        below.Notes.Should().Contain("The reported figures put this account below its maintenance requirement.");
        var total = report.Currencies.Single();
        total.Borrowed.Should().Be(55_000m, "0 + 55,000");
        total.Equity.Should().Be(140_000m, "100,000 + 40,000");
        total.AccountsBelowMaintenance.Should().Be(1);
        total.SmallestMaintenanceHeadroom.Should().Be(-6_500m,
            "the other account's 75,000 of room is not netted against it: it is at another broker");
        report.Notes.Should().Contain("1 account is below the maintenance requirement on the reported figures.");
    }

    [Fact]
    public void UnreportedBorrowing_IsNeverZero_AndAReportedZeroIsCounted()
    {
        var unknown = State(A, "ibkr", "U100") with { Cash = 40_000m, MarginDebit = null };
        var none = State(B, "alpaca", "PA-1") with { Cash = 5_000m, MarginDebit = 0m };

        var report = BrokerFinancingCapacity.Build([unknown, none], Now, StaleAfter);

        var total = report.Currencies.Single();
        total.Borrowed.Should().Be(0m, "one broker reported no loan");
        total.AccountsWithoutBorrowed.Should().Be(1);
        report.Accounts.Single(account => account.FundAccountId == A).Notes
            .Should().Contain("The broker's figures do not show whether there is a loan.");

        var onlyUnknown = BrokerFinancingCapacity.Build([unknown], Now, StaleAfter).Currencies.Single();
        onlyUnknown.Borrowed.Should().BeNull("no broker's figures show a loan or its absence");
        onlyUnknown.AccountsWithoutBorrowed.Should().Be(1);
    }

    [Fact]
    public void Currencies_AreTotalledSeparately_AndNeverConverted()
    {
        var usd = State(A, "alpaca", "PA-1") with { MarginDebit = 12_500m, SettledCash = 1_000m };
        var eur = State(B, "ibkr", "U200") with { Currency = "eur", MarginDebit = 8_000m, SettledCash = 2_500.50m };
        var usdToo = State(C, "ibkr", "U300") with { MarginDebit = 2_500.25m, SettledCash = 300m };

        var report = BrokerFinancingCapacity.Build([usd, eur, usdToo], Now, StaleAfter);

        report.Currencies.Select(total => (total.Currency, total.Borrowed, total.SettledCash, total.AccountCount)).Should().Equal(
            ("EUR", 8_000m, 2_500.50m, 1),
            ("USD", 15_000.25m, 1_300m, 2));
    }

    [Fact]
    public void PaperAndLiveAccounts_AreNeverAddedTogether_AndAnUnstatedEnvironmentIsItsOwnGroup()
    {
        var paper = State(A, "alpaca", "PA-1") with { Environment = "paper", MarginDebit = 900_000m };
        var live = State(B, "alpaca", "LV-1") with { Environment = "LIVE", MarginDebit = 12_500m };
        var unstated = State(C, "ibkr", "U100") with { Environment = null, MarginDebit = 700m };

        var report = BrokerFinancingCapacity.Build([paper, live, unstated], Now, StaleAfter);

        report.Currencies.Select(total => (total.Environment, total.Borrowed)).Should().Equal(
            ("Live", 12_500m),
            ("Paper", 900_000m),
            ("Unknown", 700m));
        report.Notes.Should().Contain("Accounts in different environments are totalled separately and never added together.");
    }

    [Fact]
    public void AStaleReport_IsMarked_CountedAndStillTheLastKnownFigure()
    {
        var current = State(A, "alpaca", "PA-1") with { ReportedAt = Now.AddMinutes(-30), MarginDebit = 1_000m };
        var stale = State(B, "ibkr", "U200") with { ReportedAt = Now.AddMinutes(-30).AddSeconds(-1), MarginDebit = 4_000m };

        var report = BrokerFinancingCapacity.Build([current, stale], Now, StaleAfter);

        report.Accounts.Single(account => account.FundAccountId == A).Freshness.Should().Be(BrokerObservationFreshnessDto.Current,
            "a report exactly at the limit is within it");
        report.Accounts.Single(account => account.FundAccountId == B).Freshness.Should().Be(BrokerObservationFreshnessDto.Stale);
        var total = report.Currencies.Single();
        total.StaleAccountCount.Should().Be(1);
        total.Borrowed.Should().Be(5_000m);
        total.OldestObservationAt.Should().Be(Now.AddMinutes(-30).AddSeconds(-1));
        total.LatestObservationAt.Should().Be(Now.AddMinutes(-30));
        report.StaleAfterMinutes.Should().Be(30);
        report.Notes.Should().Contain("1 account's report is older than 30 minutes, or dated in the future. Totals include those last-known figures.");
    }

    [Fact]
    public void AnAccountWithNoRetainedReport_IsInNoTotal_AndShowsNoAmount()
    {
        var reported = State(A, "alpaca", "PA-1") with { MarginDebit = 1_000m };
        var never = State(B, "ibkr", "U200") with { ReportedAt = null, Currency = null, MarginDebit = null, Equity = null };
        // Figures without a denomination cannot be placed in any currency's total.
        var noCurrency = State(C, "ibkr", "U300") with { Currency = null, MarginDebit = 9_999m, Equity = 50_000m };

        var report = BrokerFinancingCapacity.Build([reported, never, noCurrency], Now, StaleAfter);

        report.Currencies.Should().ContainSingle().Which.Borrowed.Should().Be(1_000m);
        report.AccountsNotReported.Should().Be(2);
        foreach (var id in new[] { B, C })
        {
            var row = report.Accounts.Single(account => account.FundAccountId == id);
            row.Freshness.Should().Be(BrokerObservationFreshnessDto.NotReported);
            row.Borrowed.Should().BeNull();
            row.Equity.Should().BeNull();
            row.Currency.Should().BeNull();
        }
        report.Notes.Should().Contain(
            "2 accounts have no retained broker report with a currency and are in no total. Unknown borrowing is not zero.");
    }

    [Fact]
    public void OneBrokerAccountLinkedTwice_IsOneDebt_AndTheNewerReportRepresentsIt()
    {
        // The sync records "ibkr"; an older link recorded the alias. Both name the same broker account.
        var older = State(A, "ib", "U100") with { ReportedAt = Now.AddMinutes(-20), MarginDebit = 10_000m };
        var newer = State(B, "ibkr", "U100") with { ReportedAt = Now.AddMinutes(-5), MarginDebit = 12_000m };

        var report = BrokerFinancingCapacity.Build([older, newer], Now, StaleAfter);

        report.Currencies.Single().Borrowed.Should().Be(12_000m, "not 22,000");
        report.Currencies.Single().AccountCount.Should().Be(1);
        report.Accounts.Single(account => account.FundAccountId == B).CountedInTotals.Should().BeTrue();
        var repeated = report.Accounts.Single(account => account.FundAccountId == A);
        repeated.CountedInTotals.Should().BeFalse();
        repeated.Borrowed.Should().Be(10_000m, "the row stays visible as reported");
        report.Notes.Should().Contain("1 row repeats a broker account that is linked more than once and is counted once.");
    }

    // The newest link read carried no currency, so it can enter no total. The debt must not vanish
    // with it: the older report that can be totalled stands for the account.
    [Fact]
    public void ADuplicateWhoseNewestReportHasNoCurrency_IsRepresentedByTheOneThatCanBeTotalled()
    {
        var usable = State(A, "alpaca", "PA-1") with { ReportedAt = Now.AddMinutes(-20), MarginDebit = 10_000m };
        var newestWithoutCurrency = State(B, "alpaca", "PA-1") with { ReportedAt = Now.AddMinutes(-5), Currency = null, MarginDebit = 12_000m };

        var report = BrokerFinancingCapacity.Build([usable, newestWithoutCurrency], Now, StaleAfter);

        report.Currencies.Single().Borrowed.Should().Be(10_000m);
        report.Accounts.Single(account => account.FundAccountId == A).CountedInTotals.Should().BeTrue();
        report.Accounts.Single(account => account.FundAccountId == B).CountedInTotals.Should().BeFalse();
        report.AccountsNotReported.Should().Be(0, "the account is represented by a row that reported");
    }

    // An older link states no environment. It cannot prove it is a different account from the
    // paper link to the same number, so the two are one account and one debt.
    [Fact]
    public void ALinkWithNoStatedEnvironment_AndAnotherLinkToTheSameNumber_AreOneAccount()
    {
        var legacy = State(A, "alpaca", "PA-1") with { Environment = null, ReportedAt = Now.AddMinutes(-20), MarginDebit = 10_000m };
        var paper = State(B, "alpaca", "PA-1") with { Environment = "paper", ReportedAt = Now.AddMinutes(-5), MarginDebit = 12_000m };

        var report = BrokerFinancingCapacity.Build([legacy, paper], Now, StaleAfter);

        var total = report.Currencies.Should().ContainSingle().Subject;
        total.Environment.Should().Be("Paper");
        total.Borrowed.Should().Be(12_000m, "not 10,000 in one total and 12,000 in another");
        report.Accounts.Single(account => account.FundAccountId == A).CountedInTotals.Should().BeFalse();
    }

    [Fact]
    public void AReportDatedInTheFuture_IsNotCurrent()
    {
        var withinClockDifference = State(A, "alpaca", "PA-1") with { ReportedAt = Now.AddMinutes(5) };
        var future = State(B, "alpaca", "PA-2") with { ReportedAt = Now.AddMinutes(5).AddSeconds(1) };

        var report = BrokerFinancingCapacity.Build([withinClockDifference, future], Now, StaleAfter);

        report.Accounts.Single(account => account.FundAccountId == A).Freshness.Should().Be(BrokerObservationFreshnessDto.Current);
        var row = report.Accounts.Single(account => account.FundAccountId == B);
        row.Freshness.Should().Be(BrokerObservationFreshnessDto.Stale);
        row.Notes.Should().Contain("This report is dated in the future, so its age is unknown; sync the account for present figures.");
    }

    [Fact]
    public void ALimitUnderAMinute_IsNeverShownAsZeroMinutes()
    {
        BrokerFinancingCapacity.Build([], Now, TimeSpan.FromSeconds(20)).StaleAfterMinutes.Should().Be(1);
    }

    [Fact]
    public void TheSameAccountNumberInPaperAndLive_IsTwoAccounts()
    {
        var paper = State(A, "alpaca", "ACC-1") with { Environment = "paper", MarginDebit = 5m };
        var live = State(B, "alpaca", "ACC-1") with { Environment = "live", MarginDebit = 7m };

        var report = BrokerFinancingCapacity.Build([paper, live], Now, StaleAfter);

        report.Accounts.Should().OnlyContain(account => account.CountedInTotals);
        report.Currencies.Should().HaveCount(2);
    }

    [Fact]
    public void AShareOfZeroOrNegativeEquity_HasNoReading()
    {
        var wiped = State(A, "alpaca", "PA-1") with { Equity = 0m, MaintenanceMargin = 1_000m, MarginDebit = 5_000m };
        var negative = State(B, "alpaca", "PA-2") with { Equity = -2_000m, MaintenanceMargin = 1_000m, MarginDebit = 5_000m };

        var report = BrokerFinancingCapacity.Build([wiped, negative], Now, StaleAfter);

        report.Accounts.Should().OnlyContain(account => account.HeadroomShareOfEquity == null && account.BorrowedShareOfEquity == null);
        report.Accounts.Select(account => account.MaintenanceHeadroom).Should().Equal(-1_000m, -3_000m);
    }

    [Fact]
    public void AnIncompleteRead_IsSaidOnTheRow()
    {
        var report = BrokerFinancingCapacity.Build([State(A, "alpaca", "PA-1") with { IsComplete = false }], Now, StaleAfter);

        report.Accounts.Single().Notes.Should().Contain("The broker did not certify this read as complete.");
    }

    [Fact]
    public void NoAccounts_IsAnEmptyReport_AndANonPositiveLimitIsRefused()
    {
        var report = BrokerFinancingCapacity.Build([], Now, StaleAfter);

        report.Accounts.Should().BeEmpty();
        report.Currencies.Should().BeEmpty();
        report.AccountsNotReported.Should().Be(0);
        var act = () => BrokerFinancingCapacity.Build([], Now, TimeSpan.Zero);
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    private static BrokerReportedAccountStateDto State(Guid fundAccountId, string provider, string externalAccountId)
        => new(
            fundAccountId, provider, externalAccountId, ConnectionId: null, SyncedAt: Now.AddMinutes(-1), ReportedAt: Now.AddMinutes(-2),
            Status: "active", MarginRegime: "RegulationT", TradingBlocked: null, AccountBlocked: null, TransfersBlocked: null,
            ShortingEnabled: null, OptionsApprovedLevel: null, OptionsTradingLevel: null, Restrictions: [], Currency: "USD",
            Cash: null, Equity: null, BuyingPower: null, MarginDebit: null, MaintenanceMargin: null, ExcessLiquidity: null,
            IsComplete: true, CompletenessIssues: [])
        { Environment = "live" };
}
