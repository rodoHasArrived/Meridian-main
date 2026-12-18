using Meridian.Contracts.Operations;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.Tests.ViewModels;

/// <summary>
/// The desktop obligation agenda presents the shared contract without recalculating it: missing
/// amounts stay "Not established", currencies stay apart, and unreadable sources stay visible.
/// </summary>
public sealed class ObligationAgendaViewModelTests
{
    private static readonly DateOnly AsOf = new(2026, 10, 15);

    [Fact]
    public void Filter_ShouldKeepMissingAmountsExplicitAndHideElapsedDatesFromOpenItems()
    {
        var agenda = Agenda();

        var attention = ObligationAgendaViewModel.Filter(agenda, "Needs attention");
        attention.Should().ContainSingle().Which.Should().Match<ObligationAgendaRow>(row =>
            row.Expected == "USD 100.00" && row.Settled == "USD 60.00" && row.Outstanding == "USD 40.00" && row.Attention == "Past due");

        ObligationAgendaViewModel.Filter(agenda, "Open").Select(row => row.ItemId)
            .Should().Equal(["receipt:book:coupon-1", "loan:a:1"], "a passed dividend date is not an open obligation");
        var dividend = ObligationAgendaViewModel.Filter(agenda, "All in window").Single(row => row.ItemId == "dividend:pay");
        dividend.Expected.Should().Be("Not established");
        dividend.Outstanding.Should().Be("Not established");
        dividend.Attention.Should().Be("Date passed, outcome not tracked");
        dividend.Source.Should().Be("Cash dividends");
    }

    [Fact]
    public void BuildSources_ShouldNameSourcesThatAreNotOnTheAgenda()
    {
        var text = ObligationAgendaViewModel.BuildSources(Agenda());

        text.Should().Contain("Unsettled trades: no source record in Meridian.");
        text.Should().Contain("Bond coupon and principal income: included (1 item(s)).");
    }

    [Fact]
    public void BuildStatusAndTotals_ShouldReportPastDueAndNeverCombineCurrencies()
    {
        var agenda = Agenda();

        ObligationAgendaViewModel.BuildStatus(agenda).Should().StartWith("1 past due and 0 needing review.");
        ObligationAgendaViewModel.BuildStatus(agenda with { Status = "Unavailable" }).Should().StartWith("No source could be read.");
        var totals = ObligationAgendaViewModel.BuildTotals(agenda);
        totals.Should().Contain("Income USD: expected 100.00, received 60.00, outstanding 40.00, past due 40.00.");
        totals.Should().Contain("DebtService EUR: expected 60.00");
        totals.Should().Contain("Missing sources are not zero.");
    }

    [Fact]
    public void BuildEndpoint_ShouldIncludeTheLedgerBookOnlyWhenGiven()
    {
        ObligationAgendaViewModel.BuildEndpoint(AsOf, 90, null)
            .Should().Be("/api/workstation/obligation-agenda?asOf=2026-10-15&horizonDays=90");
        ObligationAgendaViewModel.BuildEndpoint(AsOf, 30, " 941d8a91-c293-4408-910d-d030447edbbb ")
            .Should().Be("/api/workstation/obligation-agenda?asOf=2026-10-15&horizonDays=30&ledgerBookId=941d8a91-c293-4408-910d-d030447edbbb");
    }

    private static FinancialObligationAgendaDto Agenda() => new(AsOf, 90, 7, null, "Partial", "3 item(s) from 2 of 3 source(s); 1 past due.",
        [
            Source("BondIncome", "Bond coupon and principal income", "Included", 1),
            Source("Dividends", "Cash dividends", "Included", 1),
            Source("Settlements", "Unsettled trades", "NoAuthority", 0)
        ],
        [
            new("receipt:book:coupon-1", "BondIncome", "Income", "Coupon", "Synthetic 5% 2030", "sec-1", new DateOnly(2026, 9, 30), "DueDate",
                "Receivable", "USD", 100m, 60m, 40m, "Holding-sized expectation.", "PartiallyReceived", "PastDue", "Partly received.", null),
            new("dividend:pay", "Dividends", "Income", "Dividend PaymentDate", "SYN", "sec-2", new DateOnly(2026, 10, 1), "PaymentDate",
                "Receivable", null, null, null, null, "Not established.", "Accepted", "Elapsed", "Proposal Accepted.", "/data"),
            new("loan:a:1", "Loans", "DebtService", "Interest", "Alpha", "a", new DateOnly(2026, 11, 30), "DueDate",
                "Receivable", "EUR", 60m, 0m, 60m, "Projected.", "Unfulfilled", "Scheduled", "Unfulfilled.", null)
        ],
        [
            new("DebtService", "EUR", 1, 60m, 0m, 60m, 0m),
            new("Income", "USD", 1, 100m, 60m, 40m, 40m)
        ],
        ["Not on this agenda: Unsettled trades (NoAuthority). Missing sources are not zero."],
        new DateTimeOffset(2026, 10, 15, 12, 0, 0, TimeSpan.Zero));

    private static FinancialObligationAgendaSourceDto Source(string id, string label, string status, int count)
        => new(id, label, status, $"{label} detail.", count, null, "synthetic");
}
