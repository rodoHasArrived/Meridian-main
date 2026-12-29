using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Meridian.Execution.Sdk;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.FinancialOperations.Reconciliation.Financing;
using Meridian.Ui.Shared.Endpoints;
using Meridian.Ui.Shared.Services;
using Xunit;

namespace Meridian.Tests.Reconciliation.Financing;

/// <summary>
/// Scenarios for the cross-account financing cost read. Expected amounts are written out by hand
/// from the synthetic statement rows in each test, never derived by calling the service.
/// </summary>
public sealed class FinancingCostReadServiceTests : IDisposable
{
    private static readonly DateTimeOffset July31 = new(2026, 7, 31, 21, 0, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"meridian-financing-cost-{Guid.NewGuid():N}");

    [Fact]
    public async Task TwoPrimes_ChargedFinancing_IsReportedPerAccountAndTotalledPerCurrency()
    {
        // A portfolio manager financing the same book at two primes wants the charges side by side.
        await WriteAsync("ib-july", Artifact("ib-flex", "U1", July31, marginLoan: 250_000m, events:
        [
            Charged("INT-1", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 7, 3), "USD", -1_180.25m, "U1"),
            Charged("BF-1", BrokerageActivitySubtype.BorrowFee, new DateOnly(2026, 7, 10), "USD", -42.10m, "U1", "GME"),
            Charged("BF-2", BrokerageActivitySubtype.BorrowFee, new DateOnly(2026, 7, 11), "USD", -41.90m, "U1", "GME"),
            Charged("CR-1", BrokerageActivitySubtype.CreditInterest, new DateOnly(2026, 7, 3), "USD", 15.00m, "U1")
        ]));
        await WriteAsync("alpaca-july", Artifact("alpaca", "A1", July31, marginLoan: 100_000m, events:
        [
            Feed("a-int-1", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 7, 31), "USD", -610.00m),
            Feed("a-reb-1", BrokerageActivitySubtype.BorrowRebate, new DateOnly(2026, 7, 31), "USD", 4.50m)
        ]));

        var center = await CreateService().GetAsync();

        center.AccountCount.Should().Be(2);
        var ib = center.Accounts.Single(account => account.ProviderId == "ib-flex");
        ib.ReportedMarginLoan.Should().Be(250_000m);
        ib.PrincipalCurrency.Should().Be("USD");
        var ibUsd = ib.Currencies.Should().ContainSingle().Subject;
        ibUsd.MarginInterest.Should().Be(-1_180.25m);
        ibUsd.BorrowFees.Should().Be(-84.00m);
        ibUsd.CreditInterest.Should().Be(15.00m);
        ibUsd.BorrowRebates.Should().BeNull("no rebate was reported, which is not the same as a rebate of zero");
        ibUsd.ChargedNet.Should().Be(-1_249.25m);
        ibUsd.ChargedEventCount.Should().Be(4);
        ibUsd.FirstEventDate.Should().Be(new DateOnly(2026, 7, 3));
        ibUsd.LastEventDate.Should().Be(new DateOnly(2026, 7, 11));

        var alpaca = center.Accounts.Single(account => account.ProviderId == "alpaca");
        alpaca.Currencies.Single().ChargedNet.Should().Be(-605.50m);

        var usd = center.CurrencyTotals.Should().ContainSingle().Subject;
        usd.Currency.Should().Be("USD");
        usd.AccountCount.Should().Be(2);
        usd.MarginInterest.Should().Be(-1_790.25m);
        usd.BorrowFees.Should().Be(-84.00m);
        usd.CreditInterest.Should().Be(15.00m);
        usd.BorrowRebates.Should().Be(4.50m);
        usd.ChargedNet.Should().Be(-1_854.75m);
        center.DuplicateEventsSuppressed.Should().Be(0);
        center.UnattributedEventCount.Should().Be(0);
    }

    [Fact]
    public async Task OverlappingStatements_CountEachProviderEventOnce()
    {
        // A month-to-date statement fetched on the 15th and again at month end repeats the first
        // half of the month. Financing expense must be recognised once.
        await WriteAsync("mtd-15", Artifact("ib-flex", "U1", new DateTimeOffset(2026, 7, 15, 21, 0, 0, TimeSpan.Zero), marginLoan: 240_000m, events:
        [
            Charged("INT-1", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 7, 3), "USD", -1_180.25m, "U1"),
            Charged("BF-1", BrokerageActivitySubtype.BorrowFee, new DateOnly(2026, 7, 10), "USD", -42.10m, "U1")
        ]));
        await WriteAsync("mtd-31", Artifact("ib-flex", "U1", July31, marginLoan: 250_000m, events:
        [
            Charged("int-1", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 7, 3), "USD", -1_180.25m, "U1"),
            Charged("BF-1", BrokerageActivitySubtype.BorrowFee, new DateOnly(2026, 7, 10), "USD", -42.10m, "U1"),
            Charged("BF-2", BrokerageActivitySubtype.BorrowFee, new DateOnly(2026, 7, 20), "USD", -40.00m, "U1")
        ]));

        var center = await CreateService().GetAsync();

        var account = center.Accounts.Should().ContainSingle().Subject;
        var usd = account.Currencies.Single();
        usd.MarginInterest.Should().Be(-1_180.25m);
        usd.BorrowFees.Should().Be(-82.10m);
        usd.ChargedNet.Should().Be(-1_262.35m);
        usd.ChargedEventCount.Should().Be(3);
        center.DuplicateEventsSuppressed.Should().Be(2);
        account.ReportedMarginLoan.Should().Be(250_000m, "principal context comes from the most recently retained statement");
        account.EvidencePaths.Should().HaveCount(1, "the older statement added nothing that was not already counted");
        center.EvidenceFileCount.Should().Be(1);
    }

    [Fact]
    public async Task AccruedInterest_IsReportedBesideChargedInterestAndNeverAddedToIt()
    {
        // The provider reports July's interest twice: day by day as it accrues, then once when it
        // is charged. Adding both would double the expense.
        await WriteAsync("ib-july", Artifact("ib-flex", "U1", July31, marginLoan: 250_000m, events:
        [
            Sectioned("ACC-1", "InterestAccrual", new DateOnly(2026, 7, 30), -38.00m, "U1"),
            Sectioned("ACC-2", "InterestAccrual", new DateOnly(2026, 7, 31), -38.50m, "U1"),
            Sectioned("INT-1", "InterestDetail", new DateOnly(2026, 7, 31), -1_180.25m, "U1")
        ]));

        var center = await CreateService().GetAsync();

        var account = center.Accounts.Single();
        var usd = account.Currencies.Single();
        usd.MarginInterest.Should().Be(-1_180.25m);
        usd.ChargedNet.Should().Be(-1_180.25m);
        usd.ChargedEventCount.Should().Be(1);
        usd.AccruedNotCharged.Should().Be(-76.50m);
        usd.AccruedEventCount.Should().Be(2);
        usd.UnclassifiedBasis.Should().BeNull();
        account.Notes.Should().Contain(note => note.Contains("Accrued interest", StringComparison.Ordinal));
        center.CurrencyTotals.Single().ChargedNet.Should().Be(-1_180.25m);
    }

    [Fact]
    public async Task InterestWithNoStatedBasis_IsHeldOutOfChargedTotals_WhileBorrowFeesStillCount()
    {
        // Evidence retained before statements recorded their source section: interest might be an
        // accrual or a charge, and guessing either way misstates the expense.
        await WriteAsync("legacy", Artifact("ib-flex", "U1", July31, marginLoan: 250_000m, events:
        [
            Legacy("INT-OLD", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 6, 30), "USD", -900.00m, "U1"),
            Legacy("BF-OLD", BrokerageActivitySubtype.BorrowFee, new DateOnly(2026, 6, 30), "USD", -12.00m, "U1")
        ]));

        var center = await CreateService().GetAsync();

        var usd = center.Accounts.Single().Currencies.Single();
        usd.MarginInterest.Should().BeNull();
        usd.UnclassifiedBasis.Should().Be(-900.00m);
        usd.UnclassifiedEventCount.Should().Be(1);
        usd.BorrowFees.Should().Be(-12.00m);
        usd.ChargedNet.Should().Be(-12.00m);
        center.Accounts.Single().Notes.Should().Contain(note => note.Contains("accrued or charged", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LegacyUnclassifiedCopy_IsSupersededByANewerClassifiedCopyOfTheSameEvent()
    {
        // June's charge was retained before statements recorded their section. A later overlapping
        // statement reports the same event with its section, and a July accrual with the same id
        // as nothing else. The June charge must appear once, as charged.
        await WriteAsync("legacy", Artifact("ib-flex", "U1", new DateTimeOffset(2026, 6, 30, 21, 0, 0, TimeSpan.Zero), marginLoan: 1m, events:
        [
            Legacy("INT-JUN", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 6, 30), "USD", -900.00m, "U1"),
            Legacy("INT-ONLY-LEGACY", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 6, 15), "USD", -7.00m, "U1")
        ]));
        await WriteAsync("newer", Artifact("ib-flex", "U1", July31, marginLoan: 1m, events:
        [
            Sectioned("INT-JUN", "InterestDetail", new DateOnly(2026, 6, 30), -900.00m, "U1"),
            Sectioned("ACC-JUL", "InterestAccrual", new DateOnly(2026, 7, 31), -38.00m, "U1")
        ]));

        var center = await CreateService().GetAsync();

        var usd = center.Accounts.Single().Currencies.Single();
        usd.MarginInterest.Should().Be(-900.00m);
        usd.AccruedNotCharged.Should().Be(-38.00m);
        usd.UnclassifiedBasis.Should().Be(-7.00m, "only the event with no classified copy stays unclassified");
        usd.UnclassifiedEventCount.Should().Be(1);
        center.DuplicateEventsSuppressed.Should().Be(1);
    }

    [Fact]
    public async Task ActivityOnlyStatement_JoinsTheAccountItWasImportedFor()
    {
        // Scheduled fetches pull activity only: no account section. The charges must still land on
        // the account, under the provider a retained snapshot already gives it.
        var fund = Guid.NewGuid().ToString("D");
        await WriteAsync("portfolio", Artifact("alpaca", "A1", new DateTimeOffset(2026, 7, 1, 21, 0, 0, TimeSpan.Zero), marginLoan: 100_000m, events: []) with
        { FundAccountId = fund });
        await WriteAsync("scheduled", ActivityOnly("alpaca-activity", "A1", July31, fund,
        [
            Feed("a-int-1", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 7, 31), "USD", -610.00m)
        ]));
        // A different fund account's activity-only import for an account id that happens to match.
        await WriteAsync("other-fund", ActivityOnly("alpaca-activity", "A1", July31, Guid.NewGuid().ToString("D"),
        [
            Feed("b-int-1", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 7, 31), "USD", -9_999.00m)
        ]));

        var center = await CreateService().GetAsync(
            isAccountVisible: owner => owner.FundAccountId == fund && owner.AccountId == "A1");

        var account = center.Accounts.Should().ContainSingle().Subject;
        account.ProviderId.Should().Be("alpaca");
        account.ReportedMarginLoan.Should().Be(100_000m);
        account.Currencies.Single().MarginInterest.Should().Be(-610.00m);
        center.UnattributedEventCount.Should().Be(0);
        center.EvidenceFileCount.Should().Be(2);
    }

    [Fact]
    public async Task ActivityOnlyStatement_WithNoSnapshotAnywhere_ReportsChargesWithAnUnknownLoan()
    {
        await WriteAsync("scheduled", ActivityOnly("alpaca-activity", "A1", July31, null,
        [
            Feed("a-int-1", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 7, 31), "USD", -610.00m)
        ]));

        var account = (await CreateService().GetAsync()).Accounts.Should().ContainSingle().Subject;

        account.ProviderId.Should().Be("alpaca-activity");
        account.AccountId.Should().Be("A1");
        account.ReportedMarginLoan.Should().BeNull();
        account.PrincipalAsOf.Should().BeNull();
        account.Currencies.Single().ChargedNet.Should().Be(-610.00m);
        account.Notes.Should().Contain(note => note.Contains("margin loan is not known", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ActivityOnlyStatement_WhoseRowsNameTwoAccounts_IsNotAttributed()
    {
        var artifact = ActivityOnly("alpaca-activity", "A1", July31, null,
        [
            Feed("a-int-1", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 7, 31), "USD", -610.00m)
        ]);
        await WriteAsync("mixed", artifact with { Records = [.. artifact.Records, Row("A2")] });

        var center = await CreateService().GetAsync();

        center.Accounts.Should().BeEmpty();
        center.UnattributedEventCount.Should().Be(1);
    }

    [Theory]
    [InlineData("GBp", "GBP")]
    [InlineData("USd", "USD")]
    [InlineData("ZAr", "ZAR")]
    public async Task AmbiguousUnitsCannotHideAMajorCurrencyChargeOrSupplyPrincipal(string minor, string major)
    {
        var date = new DateOnly(2026, 7, 3);
        await WriteAsync("earlier", Artifact("ib-flex", "U1", July31.AddDays(-1), 30m,
            [Charged("same", BrokerageActivitySubtype.MarginInterest, date, major, -2m, "U1")]));
        var recent = Artifact("ib-flex", "U1", July31, 3000m,
            [Charged("same", BrokerageActivitySubtype.MarginInterest, date, minor, -200m, "U1")]);
        await WriteAsync("later", recent with
        {
            AccountSnapshots = [Snapshot("ib-flex", "U1", July31, 3000m) with { Currency = minor }],
            BorrowPositions = [new("ABC", -1m, BrokerageBorrowStatus.EasyToBorrow, minor,
                DailyCost: 10m, Collateral: 800m, AccountId: "U1")]
        });

        var center = await CreateService().GetAsync();
        var account = center.Accounts.Single();
        account.PrincipalCurrency.Should().BeNull();
        account.ReportedMarginLoan.Should().BeNull();
        account.BorrowPositions.Single().Currency.Should().BeNull();
        account.BorrowPositions.Single().DailyCost.Should().BeNull();
        account.BorrowPositions.Single().Collateral.Should().BeNull();
        account.BorrowFeeChecks.Should().BeEmpty();
        center.CurrencyTotals.Single().Currency.Should().Be(major);
        center.CurrencyTotals.Single().ChargedNet.Should().Be(-2m);
        center.DuplicateEventsSuppressed.Should().Be(0);
        account.Notes.Should().Contain(note => note.Contains("ambiguous", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MultiCurrencyAccount_KeepsEachCurrencyApart()
    {
        await WriteAsync("ib-july", Artifact("ib-flex", "U1", July31, marginLoan: 250_000m, events:
        [
            Charged("INT-USD", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 7, 3), "USD", -1_000.00m, "U1"),
            Charged("INT-EUR", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 7, 3), "eur", -300.00m, "U1"),
            Charged("INT-NONE", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 7, 3), "", -5.00m, "U1")
        ]));

        var center = await CreateService().GetAsync();

        var account = center.Accounts.Single();
        account.Currencies.Select(row => row.Currency).Should().Equal(null, "EUR", "USD");
        account.Currencies.Single(row => row.Currency == "EUR").ChargedNet.Should().Be(-300.00m);
        account.Currencies.Single(row => row.Currency == "USD").ChargedNet.Should().Be(-1_000.00m);
        account.Currencies.Single(row => row.Currency is null).ChargedNet.Should().Be(-5.00m);
        center.CurrencyTotals.Should().HaveCount(3);
        center.CurrencyTotals.Should().NotContain(total => total.ChargedNet == -1_305.00m || total.ChargedNet == -1_300.00m,
            "no figure may add amounts stated in different currencies");
        account.Notes.Should().Contain(note => note.Contains("no currency", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MissingIsNotZero_ForLoanBalanceChargesAndReversals()
    {
        // U1: no loan balance reported and no financing events. U2: a charge and its full reversal.
        await WriteAsync("u1", Artifact("ib-flex", "U1", July31, marginLoan: null, events: []));
        await WriteAsync("u2", Artifact("ib-flex", "U2", July31, marginLoan: 0m, events:
        [
            Charged("INT-1", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 7, 3), "USD", -75.00m, "U2"),
            Charged("INT-1-REV", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 7, 5), "USD", 75.00m, "U2")
        ]));

        var center = await CreateService().GetAsync();

        var u1 = center.Accounts.Single(account => account.AccountId == "U1");
        u1.ReportedMarginLoan.Should().BeNull();
        u1.Currencies.Should().BeEmpty("no financing event was reported, so there is no amount to show");
        u1.Notes.Should().Contain(note => note.Contains("did not report a margin loan", StringComparison.Ordinal));

        var u2 = center.Accounts.Single(account => account.AccountId == "U2");
        u2.ReportedMarginLoan.Should().Be(0m, "a reported zero balance is a fact, not a gap");
        u2.Currencies.Single().MarginInterest.Should().Be(0m);
        u2.Currencies.Single().ChargedNet.Should().Be(0m);
        u2.Currencies.Single().ChargedEventCount.Should().Be(2);
    }

    [Fact]
    public async Task VisibilityFilter_HidesAnotherTenantsFinancing_EvenInsideASharedDelivery()
    {
        var tenantAFund = Guid.NewGuid();
        var tenantBFund = Guid.NewGuid();
        await WriteAsync("a", Artifact("alpaca", "A1", July31, marginLoan: 100_000m, events:
        [
            Feed("a-int-1", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 7, 31), "USD", -610.00m)
        ]) with
        { FundAccountId = tenantAFund.ToString("D") });
        await WriteAsync("b", Artifact("ib-flex", "U9", July31, marginLoan: 900_000m, events:
        [
            Charged("INT-B", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 7, 31), "USD", -4_400.00m, "U9"),
            Charged("INT-B-ORPHAN", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 7, 31), "USD", -9.00m, "U-NOT-IN-FILE")
        ]) with
        { FundAccountId = tenantBFund.ToString("D") });
        // One delivery covering two accounts, imported for tenant A's fund account. Tenant A's fund
        // account is bound to U1 only; the U2 rows in the same file are not tenant A's to see.
        await WriteAsync("a-multi", MultiAccountArtifact("ib-flex", ["U1", "U2"], July31,
        [
            Charged("INT-U1", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 7, 31), "USD", -50.00m, "U1"),
            Charged("INT-U2", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 7, 31), "USD", -70.00m, "U2")
        ]) with
        { FundAccountId = tenantAFund.ToString("D") });
        var tenantAOwns = new Dictionary<Guid, HashSet<string>>
        {
            [tenantAFund] = new(StringComparer.OrdinalIgnoreCase) { "A1", "U1" }
        };

        var center = await CreateService().GetAsync(
            isAccountVisible: owner => ReconciliationWorkstationEndpoints.IsMarginEvidenceVisible(
                tenantAOwns, new MarginEvidenceOwner(owner.FundAccountId, owner.ProviderId, owner.AccountId)));

        center.Accounts.Select(account => account.AccountId).Should().BeEquivalentTo(["A1", "U1"]);
        center.CurrencyTotals.Single().ChargedNet.Should().Be(-660.00m);
        center.UnattributedEventCount.Should().Be(0,
            "a hidden account's events are withheld, and another tenant's unattributable event is not this caller's data problem");
        center.Accounts.SelectMany(account => account.EvidencePaths).Should().NotContain(path => path.Contains("/b/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MultiAccountDelivery_EventNamingNoAccount_IsCountedAsUnattributedAndNotGuessed()
    {
        await WriteAsync("multi", MultiAccountArtifact("ib-flex", ["U1", "U2"], July31,
        [
            Charged("INT-U1", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 7, 31), "USD", -50.00m, "U1"),
            Feed("INT-NOBODY", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 7, 31), "USD", -999.00m),
            Charged("INT-ELSEWHERE", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 7, 31), "USD", -1.00m, "U7")
        ]));

        var center = await CreateService().GetAsync();

        center.UnattributedEventCount.Should().Be(2);
        center.Accounts.Single(account => account.AccountId == "U1").Currencies.Single().ChargedNet.Should().Be(-50.00m);
        center.Accounts.Single(account => account.AccountId == "U2").Currencies.Should().BeEmpty();
        center.NextAction.Should().Contain("could not be tied to an account");
    }

    [Fact]
    public async Task DateWindow_IsInclusiveAtBothEnds()
    {
        await WriteAsync("ib", Artifact("ib-flex", "U1", July31, marginLoan: 250_000m, events:
        [
            Charged("JUN-30", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 6, 30), "USD", -1.00m, "U1"),
            Charged("JUL-01", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 7, 1), "USD", -10.00m, "U1"),
            Charged("JUL-31", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 7, 31), "USD", -100.00m, "U1"),
            Charged("AUG-01", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 8, 1), "USD", -1_000.00m, "U1")
        ]));
        var service = CreateService();

        var july = await service.GetAsync(new DateOnly(2026, 7, 1), new DateOnly(2026, 7, 31));
        var fromAugust = await service.GetAsync(fromDate: new DateOnly(2026, 8, 1));
        var act = () => service.GetAsync(new DateOnly(2026, 8, 1), new DateOnly(2026, 7, 1));

        july.Accounts.Single().Currencies.Single().ChargedNet.Should().Be(-110.00m);
        july.FromDate.Should().Be(new DateOnly(2026, 7, 1));
        fromAugust.Accounts.Single().Currencies.Single().ChargedNet.Should().Be(-1_000.00m);
        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task RowsSharingASynthesisedIdInsideOneStatement_AreNotTakenForARepeat()
    {
        // Rows with no provider id get one synthesised from date, symbol and amount, so an accrual
        // and a charge of the same amount on one day, or a USD and a EUR charge, share it.
        await WriteAsync("ib", Artifact("ib-flex", "U1", July31, marginLoan: 250_000m, events:
        [
            Sectioned("ib-flex:Interest:2026-07-31::::-38.00", "InterestAccrual", new DateOnly(2026, 7, 31), -38.00m, "U1"),
            Sectioned("ib-flex:Interest:2026-07-31::::-38.00", "InterestDetail", new DateOnly(2026, 7, 31), -38.00m, "U1"),
            Charged("ib-flex:Interest:2026-07-31::::-5.00", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 7, 31), "EUR", -5.00m, "U1"),
            Charged("ib-flex:Interest:2026-07-31::::-5.00", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 7, 31), "GBP", -5.00m, "U1"),
            Charged("SAME", BrokerageActivitySubtype.BorrowFee, new DateOnly(2026, 7, 31), "USD", -2.00m, "U1"),
            Charged("SAME", BrokerageActivitySubtype.BorrowFee, new DateOnly(2026, 7, 31), "USD", -2.00m, "U1")
        ]));

        var center = await CreateService().GetAsync();

        var account = center.Accounts.Single();
        var usd = account.Currencies.Single(row => row.Currency == "USD");
        usd.MarginInterest.Should().Be(-38.00m);
        usd.AccruedNotCharged.Should().Be(-38.00m);
        usd.BorrowFees.Should().Be(-4.00m, "two rows in one statement are two charges, not a re-import");
        account.Currencies.Single(row => row.Currency == "EUR").ChargedNet.Should().Be(-5.00m);
        account.Currencies.Single(row => row.Currency == "GBP").ChargedNet.Should().Be(-5.00m);
        center.DuplicateEventsSuppressed.Should().Be(0);
    }

    [Fact]
    public async Task EventRestatedWithANewDate_IsCountedOnlyAtTheDateInTheNewestStatement()
    {
        await WriteAsync("older", Artifact("ib-flex", "U1", new DateTimeOffset(2026, 3, 31, 21, 0, 0, TimeSpan.Zero), marginLoan: 1m, events:
        [
            Charged("E1", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 3, 31), "USD", -100.00m, "U1")
        ]));
        await WriteAsync("newer", Artifact("ib-flex", "U1", new DateTimeOffset(2026, 4, 30, 21, 0, 0, TimeSpan.Zero), marginLoan: 1m, events:
        [
            Charged("E1", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 4, 1), "USD", -100.00m, "U1")
        ]));
        var service = CreateService();

        var march = await service.GetAsync(toDate: new DateOnly(2026, 3, 31));
        var april = await service.GetAsync(fromDate: new DateOnly(2026, 4, 1));

        march.Accounts.Single().Currencies.Should().BeEmpty("the March copy was superseded by the newer statement");
        april.Accounts.Single().Currencies.Single().ChargedNet.Should().Be(-100.00m);
    }

    [Fact]
    public async Task SingleAccountDeliveryWithABlankAccountId_ReportsItsEventsAsUnattributed()
    {
        await WriteAsync("blank", Artifact("ib-flex", "", July31, marginLoan: null, events:
        [
            Feed("INT-1", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 7, 31), "USD", -50.00m)
        ]));

        var center = await CreateService().GetAsync();

        center.Accounts.Should().BeEmpty();
        center.UnattributedEventCount.Should().Be(1, "the event is surfaced as a data problem, not dropped silently");
    }

    [Fact]
    public async Task IncompleteActivityPaging_IsCarriedOntoTheAccount()
    {
        var artifact = Artifact("alpaca", "A1", July31, marginLoan: 100_000m, events:
        [
            Feed("a-int-1", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 7, 31), "USD", -610.00m)
        ]) with
        { ActivityCursors = [new BrokerageActivityCursorDto("a-int-1", July31, 3, 300, IsComplete: false)] };
        await WriteAsync("alpaca", artifact);

        var account = (await CreateService().GetAsync()).Accounts.Single();

        account.ActivityComplete.Should().BeFalse();
        account.Notes.Should().Contain(note => note.Contains("paging did not complete", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NewestStatementCutShort_WarnsEvenWhenItSuppliedNoFinancingRow()
    {
        // An older complete statement supplied the charge. The newest fetch for the account stopped
        // paging early and returned nothing new, which is exactly when charges may be missing.
        var fund = Guid.NewGuid().ToString("D");
        await WriteAsync("older", Artifact("alpaca", "A1", new DateTimeOffset(2026, 7, 15, 21, 0, 0, TimeSpan.Zero), marginLoan: 100_000m, events:
        [
            Feed("a-int-1", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 7, 15), "USD", -300.00m)
        ]) with
        {
            FundAccountId = fund,
            ActivityCursors = [new BrokerageActivityCursorDto("a-int-1", July31, 1, 10, IsComplete: true)]
        });
        await WriteAsync("newest", ActivityOnly("alpaca-activity", "A1", July31, fund,
        [
            Feed("a-int-1", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 7, 15), "USD", -300.00m)
        ]) with
        { ActivityCursors = [new BrokerageActivityCursorDto("a-int-1", July31, 3, 300, IsComplete: false)] });

        var account = (await CreateService().GetAsync()).Accounts.Single();

        account.Currencies.Single().ChargedNet.Should().Be(-300.00m);
        account.ActivityComplete.Should().BeFalse();
        account.Notes.Should().Contain(note => note.Contains("paging did not complete", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OldIncompleteStatementReplacedByAComplete_DoesNotWarnWhenItSuppliedNothing()
    {
        await WriteAsync("old-cut-short", Artifact("alpaca", "A1", new DateTimeOffset(2026, 7, 15, 21, 0, 0, TimeSpan.Zero), marginLoan: 100_000m, events:
        [
            Feed("a-int-1", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 7, 15), "USD", -300.00m)
        ]) with
        { ActivityCursors = [new BrokerageActivityCursorDto("a-int-1", July31, 3, 300, IsComplete: false)] });
        await WriteAsync("newer-complete", Artifact("alpaca", "A1", July31, marginLoan: 100_000m, events:
        [
            Feed("a-int-1", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 7, 15), "USD", -300.00m),
            Feed("a-int-2", BrokerageActivitySubtype.MarginInterest, new DateOnly(2026, 7, 31), "USD", -310.00m)
        ]) with
        { ActivityCursors = [new BrokerageActivityCursorDto("a-int-2", July31, 4, 400, IsComplete: true)] });

        var account = (await CreateService().GetAsync()).Accounts.Single();

        account.Currencies.Single().ChargedNet.Should().Be(-610.00m);
        account.ActivityComplete.Should().BeTrue();
    }

    [Fact]
    public async Task BorrowPositions_CarryTheProvidersRateAndDailyCost_AndLeaveUnreportedFieldsEmpty()
    {
        var artifact = Artifact("ib-flex", "U1", July31, marginLoan: 250_000m, events: []) with
        {
            BorrowPositions =
            [
                new BrokerageBorrowPositionSnapshotDto("GME", -500m, BrokerageBorrowStatus.HardToBorrow, "USD",
                    BorrowRate: 18.5m, DailyCost: 4.21m, Collateral: 12_500m, RecallDate: new DateOnly(2026, 8, 14), AccountId: "U1"),
                new BrokerageBorrowPositionSnapshotDto("AMC", -100m, BrokerageBorrowStatus.Unknown, "USD", AccountId: "U1"),
                new BrokerageBorrowPositionSnapshotDto("TSLA", -10m, BrokerageBorrowStatus.EasyToBorrow, "USD", BorrowRate: 0.25m, AccountId: "U-OTHER")
            ]
        };
        await WriteAsync("ib", artifact);

        var account = (await CreateService().GetAsync()).Accounts.Single();

        account.BorrowPositions.Select(position => position.Symbol).Should().Equal("AMC", "GME");
        var gme = account.BorrowPositions.Single(position => position.Symbol == "GME");
        gme.BorrowRate.Should().Be(18.5m);
        gme.DailyCost.Should().Be(4.21m);
        gme.Collateral.Should().Be(12_500m);
        gme.RecallDate.Should().Be(new DateOnly(2026, 8, 14));
        var amc = account.BorrowPositions.Single(position => position.Symbol == "AMC");
        amc.BorrowRate.Should().BeNull();
        amc.DailyCost.Should().BeNull();
    }

    [Fact]
    public async Task BorrowFeeCheck_ComparesStatedDailyCostWithTheLatestChargedFeeDay()
    {
        // Snapshot July 31. GME states 4.21/day and was charged 4.20 on Jul 30 (within 5% / 0.01): Matched.
        // AMC states 1.00/day but was charged 1.60 on Jul 31: Differs by 0.60.
        // TSLA states 0.50/day and no fee was charged in the dates: NoFeeCharged.
        // BBBY was charged on Jul 29 but the statement has no borrow for it: FeeWithoutBorrow.
        // NVDA states no daily cost: CostNotReported. Earlier GME days must not be summed into the latest day.
        var artifact = Artifact("ib-flex", "U1", July31, marginLoan: 0m, events:
        [
            Charged("BF-G1", BrokerageActivitySubtype.BorrowFee, new DateOnly(2026, 7, 28), "USD", -9.00m, "U1", "GME"),
            Charged("BF-G2", BrokerageActivitySubtype.BorrowFee, new DateOnly(2026, 7, 30), "USD", -2.50m, "U1", "GME"),
            Charged("BF-G3", BrokerageActivitySubtype.BorrowFee, new DateOnly(2026, 7, 30), "USD", -1.70m, "U1", "gme"),
            Charged("BF-A1", BrokerageActivitySubtype.BorrowFee, new DateOnly(2026, 7, 31), "USD", -1.60m, "U1", "AMC"),
            Charged("BF-B1", BrokerageActivitySubtype.BorrowFee, new DateOnly(2026, 7, 29), "USD", -0.75m, "U1", "BBBY")
        ]) with
        {
            BorrowPositions =
            [
                new BrokerageBorrowPositionSnapshotDto("GME", -500m, BrokerageBorrowStatus.HardToBorrow, "USD", DailyCost: 4.21m, AccountId: "U1"),
                new BrokerageBorrowPositionSnapshotDto("AMC", -100m, BrokerageBorrowStatus.HardToBorrow, "USD", DailyCost: 1.00m, AccountId: "U1"),
                new BrokerageBorrowPositionSnapshotDto("TSLA", -10m, BrokerageBorrowStatus.EasyToBorrow, "USD", DailyCost: 0.50m, AccountId: "U1"),
                new BrokerageBorrowPositionSnapshotDto("NVDA", -5m, BrokerageBorrowStatus.EasyToBorrow, "USD", AccountId: "U1")
            ]
        };
        await WriteAsync("ib", artifact);

        var checks = (await CreateService().GetAsync()).Accounts.Single().BorrowFeeChecks!;

        checks.Select(check => (check.Symbol, check.Status)).Should().Equal(
            ("AMC", "Differs"), ("TSLA", "NoFeeCharged"), ("BBBY", "FeeWithoutBorrow"), ("NVDA", "CostNotReported"), ("GME", "Matched"));
        var gme = checks.Single(check => check.Symbol == "GME");
        gme.LatestDailyFee.Should().Be(4.20m, "2.50 + 1.70 on Jul 30; the Jul 28 charge is another day");
        gme.LatestFeeDate.Should().Be(new DateOnly(2026, 7, 30));
        gme.ChargedFeeDays.Should().Be(2);
        gme.Variance.Should().Be(-0.01m);
        gme.Tolerance.Should().Be(0.2105m, "5% of 4.21");
        var amc = checks.Single(check => check.Symbol == "AMC");
        amc.Variance.Should().Be(0.60m);
        amc.Tolerance.Should().Be(0.05m);
        checks.Single(check => check.Symbol == "TSLA").LatestDailyFee.Should().BeNull();
        checks.Single(check => check.Symbol == "BBBY").LatestDailyFee.Should().Be(0.75m);
        checks.Single(check => check.Symbol == "NVDA").Variance.Should().BeNull("an unstated cost is not compared as zero");
    }

    [Fact]
    public async Task BorrowFeeCheck_StaleFeeAccrualsAndOtherCurrencies_AreNotComparedWithTheSnapshot()
    {
        // The only GME fee is 10 days before the snapshot: a different position, not a mismatch.
        // An accrued borrow line is not a charge. A EUR fee for the same symbol does not match a USD borrow.
        var artifact = Artifact("ib-flex", "U1", July31, marginLoan: 0m, events:
        [
            Charged("BF-OLD", BrokerageActivitySubtype.BorrowFee, new DateOnly(2026, 7, 21), "USD", -9.99m, "U1", "GME"),
            Event("BF-ACC", BrokerageActivitySubtype.BorrowFee, new DateOnly(2026, 7, 31), "USD", -3.00m, "SAP",
                new Dictionary<string, string> { ["accountId"] = "U1", ["sourceSection"] = "BorrowFeeAccrual" }),
            Charged("BF-EUR", BrokerageActivitySubtype.BorrowFee, new DateOnly(2026, 7, 31), "EUR", -0.40m, "U1", "SAP")
        ]) with
        {
            BorrowPositions =
            [
                new BrokerageBorrowPositionSnapshotDto("GME", -500m, BrokerageBorrowStatus.HardToBorrow, "USD", DailyCost: 4.21m, AccountId: "U1"),
                new BrokerageBorrowPositionSnapshotDto("SAP", -20m, BrokerageBorrowStatus.EasyToBorrow, "USD", DailyCost: 0.40m, AccountId: "U1")
            ]
        };
        await WriteAsync("ib", artifact);

        var checks = (await CreateService().GetAsync()).Accounts.Single().BorrowFeeChecks!;

        checks.Single(check => check.Symbol == "GME").Status.Should().Be("DatesTooFarApart");
        var sapUsd = checks.Single(check => check.Symbol == "SAP" && check.Currency == "USD");
        sapUsd.Status.Should().Be("NoFeeCharged", "the USD fee was only accrued, and the charged fee was in EUR");
        checks.Single(check => check.Symbol == "SAP" && check.Currency == "EUR").Status.Should().Be("FeeWithoutBorrow");
    }

    [Fact]
    public async Task GetAsync_RestatedFeeAndMixedBases_ShowsOnlyTheEventsBehindEachSum()
    {
        var day = new DateOnly(2026, 7, 30);
        var fee = Charged("fee", BrokerageActivitySubtype.BorrowFee, day, "USD", -1.234567890123456789m, "U1", "XYZ")
            with
        {
            EffectiveAt = new DateTimeOffset(2026, 7, 31, 1, 0, 0, TimeSpan.FromHours(2))
        };
        await WriteAsync("prior", Artifact("ib-flex", "U1", July31.AddDays(-1), null,
        [
            fee with { NetAmount = -99m },
            Charged("moved", BrokerageActivitySubtype.MarginInterest, day, "USD", -50m, "U1")
        ]));
        await WriteAsync("latest", Artifact("ib-flex", "U1", July31, null,
        [
            fee,
            Charged("moved", BrokerageActivitySubtype.MarginInterest, day.AddDays(1), "USD", -50m, "U1"),
            Charged("credit", BrokerageActivitySubtype.CreditInterest, day, "USD", 1m, "U1"),
            Sectioned("pending", "InterestAccrual", day, -3.25m, "U1"),
            Legacy("unknown", BrokerageActivitySubtype.MarginInterest, day, "USD", 0m, "U1"),
            Charged("fee", BrokerageActivitySubtype.BorrowFee, day, "EUR", -2m, "U1", "XYZ")
        ]));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var center = await CreateService().GetAsync(fromDate: day, toDate: day, includeEvents: true, ct: timeout.Token);

        var currencies = center.Accounts.Single().Currencies;
        var usd = currencies.Single(row => row.Currency == "USD");
        var evidence = usd.Evidence!;
        usd.ChargedNet.Should().Be(-0.234567890123456789m);
        evidence.ChargedNet.Should().Be("-0.234567890123456789");
        evidence.AccruedNotCharged.Should().Be("-3.25");
        evidence.UnclassifiedBasis.Should().Be("0");
        evidence.Events.Select(item => item.EventId).Should().BeEquivalentTo(["fee", "credit", "pending", "unknown"]);
        var charged = evidence.Events.First();
        charged.EventId.Should().Be("fee");
        charged.SignedAmount.Should().Be("-1.234567890123456789");
        charged.Symbol.Should().Be("XYZ");
        charged.Kind.Should().Be("BorrowFee");
        charged.Basis.Should().Be("Charged");
        charged.EffectiveAtUtc.Should().Be(new DateTimeOffset(2026, 7, 30, 23, 0, 0, TimeSpan.Zero));
        charged.EffectiveAtUtc.Offset.Should().Be(TimeSpan.Zero);
        charged.RetainedAtUtc.Should().Be(July31.AddHours(1));
        evidence.Events.Should().OnlyContain(item =>
            item.EvidencePath == "reconciliation/statement-connector-imports/latest/canonical-evidence.json");
        evidence.Events.Single(item => item.EventId == "pending").Basis.Should().Be("Accrued");
        evidence.Events.Single(item => item.EventId == "unknown").Basis.Should().Be("Unclassified");
        var eur = currencies.Single(row => row.Currency == "EUR").Evidence!;
        eur.Events.Single().SignedAmount.Should().Be("-2");
        eur.UnclassifiedBasis.Should().BeNull();
        eur.AccruedNotCharged.Should().BeNull();
    }

    [Fact]
    public async Task GetAsync_MoreThanFiftyEvents_LimitsDetailPerCurrencyWithoutTruncatingTotals()
    {
        var day = new DateOnly(2026, 7, 29);
        // A later event arrives after 51 equal timestamps. Keep it and the first 49 tied rows.
        var rows = Enumerable.Range(1, 51)
            .Select(i => Charged($"row-{i}", BrokerageActivitySubtype.MarginInterest, day, "USD", -1m, "U1"))
            .Append(Charged("latest", BrokerageActivitySubtype.MarginInterest, day.AddDays(1), "USD", -5m, "U1"))
            .Append(Charged("gbp", BrokerageActivitySubtype.MarginInterest, day, "GBP", -2m, "U1"))
            .ToArray();
        await WriteAsync("many", Artifact("ib-flex", "U1", July31, null, rows));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var service = CreateService();
        var center = await service.GetAsync(includeEvents: true, ct: timeout.Token);

        var currencies = center.Accounts.Single().Currencies;
        var usd = currencies.Single(row => row.Currency == "USD");
        usd.ChargedEventCount.Should().Be(52);
        usd.ChargedNet.Should().Be(-56m);
        usd.Evidence!.ChargedNet.Should().Be("-56");
        usd.Evidence.Events.Select(item => item.EventId).Should()
            .Equal(Enumerable.Range(1, 49).Select(i => $"row-{i}").Prepend("latest"));
        currencies.Single(row => row.Currency == "GBP").Evidence!.Events.Single().EventId.Should().Be("gbp");

        var narrowed = await service.GetAsync(fromDate: day.AddDays(1), includeEvents: true, ct: timeout.Token);
        var latest = narrowed.Accounts.Single().Currencies.Single().Evidence!;
        latest.ChargedNet.Should().Be("-5");
        latest.Events.Single().EventId.Should().Be("latest");
    }

    [Fact]
    public async Task GetAsync_CancelledEvidenceRead_DoesNotReturnAPartialExplanation()
    {
        await WriteAsync("cancel", Artifact("ib-flex", "U1", July31, null, []));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var read = () => CreateService().GetAsync(includeEvents: true, ct: cancellation.Token);

        await read.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task NoRetainedEvidence_ReturnsAnEmptyReadWithAnImportInstruction()
    {
        var center = await CreateService().GetAsync();

        center.Accounts.Should().BeEmpty();
        center.CurrencyTotals.Should().BeEmpty();
        center.NextAction.Should().Contain("Import or schedule");
    }

    private FinancingCostReadService CreateService()
        => new(new StatementCanonicalEvidenceReader(_root));

    private async Task WriteAsync(string folder, StatementCanonicalEvidenceArtifact artifact)
    {
        var path = Path.Combine(_root, "reconciliation", "statement-connector-imports", folder, "canonical-evidence.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
        options.Converters.Add(new JsonStringEnumConverter());
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(artifact, options));
    }

    private static StatementCanonicalEvidenceArtifact Artifact(
        string providerId,
        string accountId,
        DateTimeOffset asOf,
        decimal? marginLoan,
        IReadOnlyList<BrokerageActivityEventDto> events)
        => new(
            ConnectorId: providerId,
            ProfileId: "test",
            RetainedAtUtc: asOf.AddHours(1),
            Fingerprint: new StatementFormatFingerprint("hash", [], "json"),
            Records: [],
            AccountSnapshots: [Snapshot(providerId, accountId, asOf, marginLoan)],
            ActivityEvents: events,
            ActivityCursors: [],
            TaxLots: [],
            BorrowPositions: []);

    private static StatementCanonicalEvidenceArtifact MultiAccountArtifact(
        string providerId,
        IReadOnlyList<string> accountIds,
        DateTimeOffset asOf,
        IReadOnlyList<BrokerageActivityEventDto> events)
        => Artifact(providerId, accountIds[0], asOf, marginLoan: null, events) with
        {
            AccountSnapshots = accountIds.Select(accountId => Snapshot(providerId, accountId, asOf, null)).ToArray()
        };

    /// <summary>A statement fetched for activity only: canonical rows name the account, no account section.</summary>
    private static StatementCanonicalEvidenceArtifact ActivityOnly(
        string connectorId,
        string accountId,
        DateTimeOffset retainedAt,
        string? fundAccountId,
        IReadOnlyList<BrokerageActivityEventDto> events)
        => new(
            ConnectorId: connectorId,
            ProfileId: "test",
            RetainedAtUtc: retainedAt,
            Fingerprint: new StatementFormatFingerprint("hash", [], "json"),
            Records: [Row(accountId)],
            AccountSnapshots: [],
            ActivityEvents: events,
            ActivityCursors: [],
            TaxLots: [],
            BorrowPositions: [],
            FundAccountId: fundAccountId);

    private static StatementCanonicalRecord Row(string accountId)
        => new(StatementRecordKind.Transaction, accountId, string.Empty, 0m, 0m, -610.00m, "interest", new DateOnly(2026, 7, 31));

    private static BrokerageAccountSnapshotDto Snapshot(string providerId, string accountId, DateTimeOffset asOf, decimal? marginLoan)
        => new(
            providerId, accountId, asOf, "USD", "Active", BrokerageMarginRegime.RegulationT,
            Cash: 35_000m, Equity: 500_000m, BuyingPower: 700_000m, MarginLoan: marginLoan);

    /// <summary>An IB Flex charge row: names its account and the detail section it came from.</summary>
    private static BrokerageActivityEventDto Charged(
        string eventId, BrokerageActivitySubtype subtype, DateOnly date, string currency, decimal amount, string accountId, string? symbol = null)
        => Event(eventId, subtype, date, currency, amount, symbol, new Dictionary<string, string>
        {
            ["accountId"] = accountId,
            ["sourceSection"] = subtype is BrokerageActivitySubtype.BorrowFee or BrokerageActivitySubtype.BorrowRebate ? "BorrowFeeDetail" : "InterestDetail"
        });

    private static BrokerageActivityEventDto Sectioned(string eventId, string section, DateOnly date, decimal amount, string accountId)
        => Event(eventId, BrokerageActivitySubtype.MarginInterest, date, "USD", amount, null, new Dictionary<string, string>
        {
            ["accountId"] = accountId,
            ["sourceSection"] = section
        });

    /// <summary>An Alpaca cash-activity row: no account of its own, carries the provider activity code.</summary>
    private static BrokerageActivityEventDto Feed(string eventId, BrokerageActivitySubtype subtype, DateOnly date, string currency, decimal amount)
        => Event(eventId, subtype, date, currency, amount, null, new Dictionary<string, string>
        {
            ["sourceAuthority"] = "ProviderReported",
            ["providerActivityCode"] = "INT"
        });

    /// <summary>Evidence retained before the source section was recorded.</summary>
    private static BrokerageActivityEventDto Legacy(
        string eventId, BrokerageActivitySubtype subtype, DateOnly date, string currency, decimal amount, string accountId)
        => Event(eventId, subtype, date, currency, amount, null, new Dictionary<string, string> { ["accountId"] = accountId });

    private static BrokerageActivityEventDto Event(
        string eventId, BrokerageActivitySubtype subtype, DateOnly date, string currency, decimal amount, string? symbol,
        Dictionary<string, string> metadata)
        => new(
            eventId,
            "TEST",
            subtype is BrokerageActivitySubtype.BorrowFee or BrokerageActivitySubtype.BorrowRebate
                ? BrokerageActivityCategory.Borrow
                : BrokerageActivityCategory.Interest,
            subtype,
            new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero),
            currency,
            amount,
            symbol,
            Metadata: metadata);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
