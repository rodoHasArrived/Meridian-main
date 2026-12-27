using FluentAssertions;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.DirectLending;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Operations;
using Meridian.Contracts.SecurityMaster;
using Meridian.Ui.Shared.Services;
using Agenda = Meridian.Ui.Shared.Services.FinancialObligationAgendaComposer;

namespace Meridian.Tests.Ui;

/// <summary>
/// The cross-domain obligation agenda over synthetic source read models. Expected values are set
/// by hand from the fixture amounts, not computed by the code under test.
/// </summary>
public sealed class FinancialObligationAgendaComposerTests
{
    private static readonly DateOnly AsOf = new(2026, 10, 15);
    private static readonly DateTimeOffset Now = new(2026, 10, 15, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Book = Guid.Parse("b0000000-0000-0000-0000-000000000001");

    [Fact]
    public void BondIncome_PartialReceipt_KeepsRemainderOutstanding_AndPastDue()
    {
        var run = Run(AsOf, Income("coupon-1", "Coupon", new DateOnly(2026, 9, 30), "USD", 100m, 60m, 0m, "PartiallyReceived"));

        var (source, items) = Agenda.FromBookReceipts(run, Book, AsOf, 90, 7);

        source.Status.Should().Be("Included");
        var item = items.Should().ContainSingle().Subject;
        item.Category.Should().Be("Income");
        item.ExpectedAmount.Should().Be(100m);
        item.SettledAmount.Should().Be(60m);
        item.OutstandingAmount.Should().Be(40m);
        item.Attention.Should().Be("PastDue");
        item.SourceStatus.Should().Be("PartiallyReceived", "the receipt queue's own status is passed through unchanged");
    }

    [Fact]
    public void BondIncome_ReceivedButUnposted_NeedsReview_AndAnOverpaymentIsNotCovered()
    {
        var run = Run(AsOf,
            Income("coupon-1", "Coupon", new DateOnly(2026, 9, 30), "USD", 100m, 100m, 0m, "ReceivedButUnposted"),
            Income("coupon-2", "Coupon", new DateOnly(2026, 9, 30), "USD", 100m, 110m, 110m, "Disputed"),
            Income("coupon-3", "Coupon", new DateOnly(2026, 9, 30), "USD", 100m, 100m, 100m, "Reconciled"));

        var items = Agenda.FromBookReceipts(run, Book, AsOf, 90, 7).Items;

        items.Single(item => item.ItemId.EndsWith("coupon-1", StringComparison.Ordinal)).Attention.Should().Be("NeedsReview",
            "cash received but not posted is not finished");
        items.Single(item => item.ItemId.EndsWith("coupon-2", StringComparison.Ordinal)).Attention.Should().Be("NeedsReview",
            "an overpayment the queue reports as disputed stays explicit");
        items.Single(item => item.ItemId.EndsWith("coupon-3", StringComparison.Ordinal)).Attention.Should().Be("Covered");
    }

    [Fact]
    public void BondIncome_StaleRun_IsPartial_AndNoRunIsNotZero()
    {
        var stale = Run(new DateOnly(2026, 10, 1), Income("coupon-1", "Coupon", new DateOnly(2026, 11, 30), "USD", 100m, 0m, 0m, "Scheduled"));

        var (source, items) = Agenda.FromBookReceipts(stale, Book, AsOf, 90, 7);
        source.Status.Should().Be("Partial");
        source.ObservedAsOf.Should().Be(new DateOnly(2026, 10, 1));
        items.Should().ContainSingle();

        var (none, noItems) = Agenda.FromBookReceipts(null, Book, AsOf, 90, 7);
        none.Status.Should().Be("NoRetainedObservation");
        noItems.Should().BeEmpty();
    }

    [Fact]
    public void LatestRun_IgnoresRunsAfterTheAsOfDate()
    {
        var earlier = Run(new DateOnly(2026, 10, 1)) with { Sequence = 1 };
        var later = Run(new DateOnly(2026, 10, 20)) with { Sequence = 2 };

        Agenda.LatestRun([earlier, later], AsOf).Should().Be(earlier);
    }

    [Fact]
    public void Dividends_HaveDatesButNoInventedAmounts_AndAPassedPayDateIsElapsedNotCovered()
    {
        var rows = new[]
        {
            Dividend("pay-past", "PaymentDate", new DateOnly(2026, 10, 1)),
            Dividend("ex-soon", "ExDate", new DateOnly(2026, 10, 18)),
            Dividend("split", "ExDate", new DateOnly(2026, 10, 18)) with { ActionType = "StockSplit" }
        };

        var (source, items) = Agenda.FromDividendCalendar(rows, complete: true, truncated: false, AsOf, 7);

        source.Status.Should().Be("Included");
        items.Should().HaveCount(2, "only dividend actions are placed on the agenda");
        items.Should().OnlyContain(item => item.ExpectedAmount == null && item.SettledAmount == null && item.Currency == null);
        items.Single(item => item.ItemId == "dividend:pay-past").Attention.Should().Be("Elapsed",
            "the calendar does not track receipt, so a passed pay date is neither covered nor past due");
        items.Single(item => item.ItemId == "dividend:pay-past").Direction.Should().Be("Receivable");
        items.Single(item => item.ItemId == "dividend:ex-soon").Attention.Should().Be("DueSoon");
    }

    [Fact]
    public void DividendRange_IsCappedToTheCalendarLimit()
    {
        Agenda.DividendRange(AsOf, 90).Should().Be((AsOf.AddDays(-30), AsOf.AddDays(90), false));
        var (from, to, truncated) = Agenda.DividendRange(AsOf, 1000);
        truncated.Should().BeTrue();
        (to.DayNumber - from.DayNumber).Should().Be(366);
    }

    [Fact]
    public void Intercompany_DatedFindingsBecomeDeadlines_UndatedFindingsStayInTheMonitor()
    {
        var agreement = Guid.Parse("a0000000-0000-0000-0000-000000000001");
        var monitor = new IntercompanyObligationMonitorDto(AsOf, 30, Now, "Warning", true, "fp", [],
        [
            new IntercompanyObligationFindingDto("intercompany.agreement.expiring", "Warning", "Agreement expires.", AgreementId: agreement, AgreementVersion: 3)
            { DueDate = new DateOnly(2026, 10, 10) },
            new IntercompanyObligationFindingDto("intercompany.lifecycle.unknown", "Warning", "Lifecycle unknown.")
        ], null, []);

        var (source, items) = Agenda.FromIntercompany(monitor, AsOf, 90, 7);

        source.Status.Should().Be("Included");
        var item = items.Should().ContainSingle().Subject;
        item.EventKind.Should().Be("AgreementExpiring");
        item.Attention.Should().Be("PastDue", "the monitor still reports the expired agreement as unresolved");
        item.ExpectedAmount.Should().BeNull();
        item.Subject.Should().Be($"Agreement {agreement:D} v3");
    }

    [Fact]
    public void Compose_NeverCombinesCurrencies_AndMissingSourcesAreNotZero()
    {
        var usd = Agenda.FromBookReceipts(Run(AsOf, Income("c-usd", "Coupon", new DateOnly(2026, 9, 30), "USD", 100m, 60m, 0m, "PartiallyReceived")), Book, AsOf, 90, 7);
        var eur = Agenda.FromBookReceipts(Run(AsOf, Income("c-eur", "Coupon", new DateOnly(2026, 10, 20), "EUR", 60m, 0m, 0m, "Scheduled")), Book, AsOf, 90, 7);
        var parts = new List<(FinancialObligationAgendaSourceDto, IReadOnlyList<FinancialObligationAgendaItemDto>)>
        {
            (Agenda.SourceStatus(Agenda.Loans, "NotAuthorized", "No permission."), []),
            (usd.Source, usd.Items.Concat(eur.Items).ToArray()),
            (Agenda.SettlementsWithoutAuthority(), [])
        };

        var agenda = Agenda.Compose(AsOf, 90, 7, Book, Now, parts);

        agenda.Status.Should().Be("Partial");
        agenda.Totals.Should().HaveCount(2);
        agenda.Totals.Single(total => total.Currency == "EUR").OutstandingAmount.Should().Be(60m);
        var usdTotal = agenda.Totals.Single(total => total.Currency == "USD");
        usdTotal.OutstandingAmount.Should().Be(40m);
        usdTotal.PastDueOutstandingAmount.Should().Be(40m);
        agenda.Sources.Select(source => source.Source).Should().Equal(Agenda.Loans, Agenda.BondIncome, Agenda.Settlements);
        agenda.Sources.Single(source => source.Source == Agenda.Settlements).Status.Should().Be("NoAuthority");
        agenda.Warnings.Should().Contain(warning => warning.Contains("Missing sources are not zero", StringComparison.Ordinal));
        agenda.Items.Select(item => item.Attention).Should().Equal("PastDue", "DueSoon");
    }

    [Fact]
    public void Compose_WithNoReadableSource_IsUnavailable()
    {
        var agenda = Agenda.Compose(AsOf, 90, 7, null, Now,
            [(Agenda.SourceStatus(Agenda.Loans, "NotAuthorized", "No."), []), (Agenda.SettlementsWithoutAuthority(), [])]);

        agenda.Status.Should().Be("Unavailable");
        agenda.Items.Should().BeEmpty();
        agenda.Totals.Should().BeEmpty();
    }

    [Fact]
    public void Loans_AreRelabelledFromTheLoanAgenda_WithoutRecalculation()
    {
        var loanId = Guid.Parse("f3000000-0000-0000-0000-000000000001");
        var loans = new LoanObligationAgendaDto(AsOf, 90, 7, "Current", "1 obligation.", "method",
            [new LoanObligationAgendaItemDto(loanId, "Alpha", Guid.NewGuid(), 2, Guid.NewGuid(), 1, "Interest", "Interest",
                new DateOnly(2026, 9, 30), "USD", 100m, 60m, 40m, "Partial", "PastDue", 15, null, 90m, 1, "PastDue")],
            [], [], [], Now);

        var (source, items) = Agenda.FromLoans(loans);

        source.Status.Should().Be("Included");
        var item = items.Should().ContainSingle().Subject;
        (item.ExpectedAmount, item.SettledAmount, item.OutstandingAmount).Should().Be((100m, 60m, 40m));
        item.Detail.Should().Contain("15 day(s) past due").And.Contain("was 90.00 USD under prior terms");
        item.DrillThrough.Should().Be($"/portfolio/loan-book?loanFacility={loanId:D}");
    }

    private static BookReceiptRunDto Run(DateOnly asOf, params BookReceiptQueueItemDto[] items) =>
        new($"run-{asOf:yyyyMMdd}", "book-receipts-v1", new BookReceiptScopeDto("tenant", "company", Book), asOf, "hash", items,
            [new BookReceiptCoverageDto("Holdings", true)], new BookReceiptSourceSnapshotDto([], [], [], []), 1);

    private static BookReceiptQueueItemDto Income(string key, string flowType, DateOnly due, string currency, decimal expected,
        decimal received, decimal posted, string status) =>
        new(key, Guid.NewGuid(), Guid.NewGuid(), "Synthetic 5% 2030", flowType, due, currency, status, expected, received, posted,
            Math.Max(0m, expected - received), Math.Max(0, AsOf.DayNumber - due.DayNumber), null, null, true, [], [], [], [], []);

    private static CorporateActionCalendarEventDto Dividend(string id, string dateKind, DateOnly date) =>
        new(id, Guid.NewGuid(), "SYN", "Dividend", Guid.NewGuid(), dateKind, date, null, [],
            new CorporateActionProviderEventIdentityDto("synthetic", id, "1", Now), "Accepted");
}
