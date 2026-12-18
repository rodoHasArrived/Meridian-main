using FluentAssertions;
using Meridian.Contracts.DirectLending;
using Meridian.Ui.Services.DirectLending;

namespace Meridian.Ui.Tests.Services;

/// <summary>
/// The desktop debt-service agenda only filters and labels the server's per-loan obligation
/// figures. These synthetic fixtures check that it relays partial, duplicate, excess and
/// multi-currency outcomes unchanged, keeps unreadable loans visible instead of zero, and never
/// presents a failed or refused read as "nothing due".
/// </summary>
public sealed class LoanObligationAgendaPresentationTests
{
    private static readonly DateOnly AsOf = new(2026, 12, 16);
    private static readonly Guid UsdLoan = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid EurLoan = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid FailedLoan = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid Run = Guid.Parse("44444444-4444-4444-4444-444444444444");

    [Fact]
    public void BuildRoute_PinsAsOfAndWindows()
    {
        LoanObligationAgendaPresentation.BuildRoute(AsOf)
            .Should().Be("/api/loans/obligations/agenda?asOf=2026-12-16&horizonDays=90&dueSoonDays=7");
    }

    [Fact]
    public void PartialReceiptWithRepeatedIntake_ShowsServerOutstandingAndDuplicateNotice()
    {
        // Server outcome for a $100 obligation that received $60, with the same $60 imported twice:
        // $60 covered, $40 outstanding, one receipt held back as possible duplicate.
        var agenda = Agenda(
            [Item(UsdLoan, "Atlas term loan", new(2026, 12, 10), "USD", 100m, 60m, 40m, "Partial", "PastDue", daysPastDue: 6, receipts: 1)],
            [Total("Interest", "USD", 100m, 60m, 40m, pastDue: 40m, excess: 0m)],
            [Loan(UsdLoan, "Atlas term loan", "Current", unattributed: 1, duplicates: 1)]);

        var model = LoanObligationAgendaPresentation.Build(agenda, LoanObligationAgendaFilter.NeedsAttention);

        model.State.Should().Be(LoanObligationAgendaReadState.Loaded);
        var row = model.Rows.Should().ContainSingle().Subject;
        row.Expected.Should().Be("100.00 USD");
        row.Covered.Should().Be("60.00 USD");
        row.Outstanding.Should().Be("40.00 USD");
        row.Attention.Should().Be("Past due");
        row.Detail.Should().Be("6 days past due");
        model.StatusText.Should().StartWith("1 past-due obligation(s)");
        model.LoanNotices.Should().ContainSingle().Which.Should().Contain("1 receipt(s) look like repeated intake and cover nothing until reviewed");
        model.TotalLines.Should().ContainSingle().Which.Should().Contain("outstanding 40.00 USD");
    }

    [Fact]
    public void Overpayment_KeepsExcessExplicit()
    {
        var agenda = Agenda(
            [Item(UsdLoan, "Atlas term loan", new(2026, 12, 1), "USD", 100m, 100m, 0m, "Fulfilled", "Covered", receipts: 1)],
            [Total("Interest", "USD", 100m, 100m, 0m, pastDue: 0m, excess: 10m)],
            [Loan(UsdLoan, "Atlas term loan", "Current")]);

        var model = LoanObligationAgendaPresentation.Build(agenda, LoanObligationAgendaFilter.All);

        model.Rows.Should().ContainSingle().Which.Covered.Should().Be("100.00 USD");
        model.TotalLines.Should().ContainSingle().Which.Should().Contain("received beyond expected 10.00 USD");
        model.Rows.Single().Detail.Should().Be("Covered on time");
    }

    [Fact]
    public void Currencies_AreNeverCombined()
    {
        var agenda = Agenda(
            [
                Item(UsdLoan, "Atlas term loan", new(2026, 12, 20), "USD", 100m, 0m, 100m, "Outstanding", "DueSoon"),
                Item(EurLoan, "Rhine facility", new(2026, 12, 21), "eur", 60m, 0m, 60m, "Outstanding", "DueSoon"),
            ],
            [Total("Interest", "EUR", 60m, 0m, 60m, 0m, 0m), Total("Interest", "USD", 100m, 0m, 100m, 0m, 0m)],
            [Loan(UsdLoan, "Atlas term loan", "Current"), Loan(EurLoan, "Rhine facility", "Current")]);

        var model = LoanObligationAgendaPresentation.Build(agenda, LoanObligationAgendaFilter.Outstanding);

        model.Rows.Select(row => row.Outstanding).Should().Equal("100.00 USD", "60.00 EUR");
        model.TotalLines.Should().HaveCount(2);
        model.TotalLines.Should().NotContain(line => line.Contains("160", StringComparison.Ordinal));
        model.StatusText.Should().StartWith("Nothing past due; 2 due within 7 day(s)");
    }

    [Fact]
    public void FailedLoan_IsListedAsNoticeNotZero()
    {
        var failed = new LoanObligationAgendaLoanDto(FailedLoan, "Delta bridge", "Active", "ReadFailed",
            "The loan's obligation view could not be read. Its obligations are not on this agenda and are not counted as zero.",
            null, 0, 0, 0, 0, 0, null, []);
        var agenda = Agenda([], [], [Loan(UsdLoan, "Atlas term loan", "Current"), failed], status: "Partial",
            warnings: ["1 loan(s) have no established obligations on this agenda: Delta bridge. Their absence is not zero."]);

        var model = LoanObligationAgendaPresentation.Build(agenda, LoanObligationAgendaFilter.NeedsAttention);

        model.LoanNotices.Should().ContainSingle().Which.Should().StartWith("Delta bridge:").And.Contain("not counted as zero");
        model.Warnings.Should().ContainSingle().Which.Should().Contain("Their absence is not zero");
        model.StatusText.Should().Contain("Some loans are missing or carry warnings");
    }

    [Fact]
    public void AmendedTerms_ShowPriorExpectationBesideRevised()
    {
        var item = Item(UsdLoan, "Atlas term loan", new(2026, 12, 30), "USD", 105m, 0m, 105m, "Outstanding", "Scheduled") with
        {
            PriorExpectedAmount = 100m,
            LoanTermsVersion = 3,
        };
        var model = LoanObligationAgendaPresentation.Build(
            Agenda([item], [], [Loan(UsdLoan, "Atlas term loan", "Current", retired: 1)]), LoanObligationAgendaFilter.All);

        var row = model.Rows.Should().ContainSingle().Subject;
        row.Expected.Should().Be("105.00 USD");
        row.Amendment.Should().Be("Was 100.00 USD under prior terms");
        row.Basis.Should().Contain("Terms v3").And.Contain(Run.ToString("D"));
        model.LoanNotices.Should().ContainSingle().Which.Should().Contain("1 obligation(s) from prior terms are no longer expected");
    }

    [Fact]
    public void Filters_CountAndSelectServerAttention()
    {
        var agenda = Agenda(
            [
                Item(UsdLoan, "Atlas", new(2026, 12, 1), "USD", 10m, 10m, 0m, "Fulfilled", "Covered", receipts: 1, daysLate: 2),
                Item(UsdLoan, "Atlas", new(2026, 12, 16), "USD", 10m, 0m, 10m, "Outstanding", "DueToday"),
                Item(UsdLoan, "Atlas", new(2027, 2, 1), "USD", 10m, 0m, 10m, "Outstanding", "Scheduled"),
            ],
            [], [Loan(UsdLoan, "Atlas", "Current")]);

        var attention = LoanObligationAgendaPresentation.Build(agenda, LoanObligationAgendaFilter.NeedsAttention);
        attention.NeedsAttentionCount.Should().Be(1);
        attention.OutstandingCount.Should().Be(2);
        attention.AllCount.Should().Be(3);
        attention.Rows.Should().ContainSingle().Which.Attention.Should().Be("Due today");

        var all = LoanObligationAgendaPresentation.Build(agenda, LoanObligationAgendaFilter.All);
        all.Rows.Select(row => row.Detail).Should().Equal("Covered 2 days late", "No receipt yet", "No receipt yet");
        LoanObligationAgendaPresentation.ParseFilter("All in window").Should().Be(LoanObligationAgendaFilter.All);
        LoanObligationAgendaPresentation.ParseFilter("unknown").Should().Be(LoanObligationAgendaFilter.NeedsAttention);
    }

    [Fact]
    public void EmptyNeedsAttention_SaysWhereTheRestIs()
    {
        var model = LoanObligationAgendaPresentation.Build(Agenda([], [], [Loan(UsdLoan, "Atlas", "Current")]), LoanObligationAgendaFilter.NeedsAttention);

        model.Rows.Should().BeEmpty();
        model.EmptyText.Should().Contain("Choose another filter");
        model.StatusText.Should().StartWith("Nothing past due or due soon.");
    }

    [Theory]
    [InlineData(403, false, LoanObligationAgendaReadState.PermissionDenied, "View Direct Lending permission")]
    [InlineData(503, false, LoanObligationAgendaReadState.ServiceUnavailable, "not configured direct lending")]
    [InlineData(500, false, LoanObligationAgendaReadState.Failed, "HTTP 500")]
    [InlineData(0, true, LoanObligationAgendaReadState.Failed, "unreachable")]
    public void FailedRead_IsNeverNothingDue(int status, bool connection, LoanObligationAgendaReadState expected, string text)
    {
        var model = LoanObligationAgendaPresentation.Failure(status, connection);

        model.State.Should().Be(expected);
        model.StatusText.Should().Contain(text);
        model.StatusText.Should().NotContain("Nothing past due");
        model.Rows.Should().BeEmpty();
        model.TotalLines.Should().BeEmpty();
    }

    private static LoanObligationAgendaDto Agenda(
        IReadOnlyList<LoanObligationAgendaItemDto> items,
        IReadOnlyList<LoanObligationAgendaTotalDto> totals,
        IReadOnlyList<LoanObligationAgendaLoanDto> loans,
        string status = "Current",
        IReadOnlyList<string>? warnings = null) =>
        new(AsOf, 90, 7, status, "Synthetic agenda.", "OldestDueFirstWithinComponentAndCurrency",
            items, totals, loans, warnings ?? [], new DateTimeOffset(2026, 12, 16, 8, 0, 0, TimeSpan.Zero));

    private static LoanObligationAgendaItemDto Item(Guid loan, string facility, DateOnly due, string currency,
        decimal expected, decimal covered, decimal outstanding, string fulfillment, string attention,
        int daysPastDue = 0, int receipts = 0, int? daysLate = null) =>
        new(loan, facility, Run, 1, Guid.NewGuid(), 1, "Interest", "Interest", due, currency, expected, covered, outstanding,
            fulfillment, attention == "PastDue" ? "PastDue" : "OnTime", daysPastDue, daysLate, null, receipts, attention);

    private static LoanObligationAgendaTotalDto Total(string component, string currency, decimal expected, decimal covered,
        decimal outstanding, decimal pastDue, decimal excess) =>
        new(component, currency, 1, 1, expected, covered, outstanding, pastDue, excess);

    private static LoanObligationAgendaLoanDto Loan(Guid loan, string facility, string viewStatus,
        int unattributed = 0, int duplicates = 0, int retired = 0) =>
        new(loan, facility, "Active", viewStatus, "Synthetic loan view.", null, 1, 0, unattributed, duplicates, retired, null, []);
}
