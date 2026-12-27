using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Operations;
using Agenda = Meridian.Ui.Shared.Services.FinancialObligationAgendaComposer;

namespace Meridian.Tests.Ui;

/// <summary>
/// Investor capital-call funding on the obligation agenda, over synthetic call plans and posting
/// receipts. Expected figures are set by hand from the fixture amounts.
/// </summary>
public sealed class FinancialObligationAgendaCapitalCallTests
{
    private static readonly DateOnly AsOf = new(2026, 10, 15);
    private static readonly Guid Book = Guid.Parse("c0000000-0000-0000-0000-000000000001");
    private static readonly PrivateCapitalScopeDto Scope = new("tenant-a", "company-a", "entity-a", "fund-a", Book, "USD");

    [Fact]
    public void Partial_funding_keeps_the_remainder_outstanding_and_a_reimported_posting_counts_once()
    {
        var call = Call("call-1", dueDate: new DateOnly(2026, 10, 10), ("inv-a", 100m));
        var issuance = Posting("issue-1", call, "inv-a", "Issuance", 100m, call.NoticeDate);
        var first = Posting("fund-1", call, "inv-a", "Funding", 60m, new DateOnly(2026, 10, 8));

        var item = Single(Workbench([call], issuance, first, first));

        (item.ExpectedAmount, item.SettledAmount, item.OutstandingAmount).Should().Be((100m, 60m, 40m),
            "the same retained posting read twice discharges the receivable once");
        item.SourceStatus.Should().Be("PartiallyFunded");
        item.Attention.Should().Be("PastDue");
        item.Detail.Should().Contain("5 day(s) past due with 40.00 unfunded");
        item.Category.Should().Be("CapitalCall");
        item.Currency.Should().Be("USD");

        var second = Posting("fund-2", call, "inv-a", "Funding", 40m, new DateOnly(2026, 10, 12));
        var funded = Single(Workbench([call], issuance, first, first, second));

        (funded.SettledAmount, funded.OutstandingAmount, funded.SourceStatus, funded.Attention)
            .Should().Be((100m, 0m, "Funded", "Covered"));
    }

    [Fact]
    public void Funding_above_the_issued_receivable_keeps_the_excess_explicit_and_needs_review()
    {
        var call = Call("call-1", dueDate: new DateOnly(2026, 10, 20), ("inv-a", 100m));
        var item = Single(Workbench([call],
            Posting("issue-1", call, "inv-a", "Issuance", 100m, call.NoticeDate),
            Posting("fund-1", call, "inv-a", "Funding", 110m, new DateOnly(2026, 10, 12))));

        (item.ExpectedAmount, item.SettledAmount, item.OutstandingAmount).Should().Be((100m, 100m, 0m));
        item.SourceStatus.Should().Be("Overfunded");
        item.Attention.Should().Be("NeedsReview", "an excess is neither discarded nor treated as covered");
        item.Detail.Should().Contain("exceeds the issued receivable by 10.00");
    }

    [Fact]
    public void An_unissued_line_carries_no_amount_and_a_passed_due_date_needs_review_not_past_due()
    {
        var upcoming = Call("call-1", dueDate: new DateOnly(2026, 10, 20), ("inv-a", 250m));
        var missed = Call("call-2", dueDate: new DateOnly(2026, 10, 1), ("inv-b", 75m));

        var (_, items) = Agenda.FromCapitalCalls(Workbench([upcoming, missed]), AsOf, 90, 7);

        items.Should().AllSatisfy(item =>
        {
            item.ExpectedAmount.Should().BeNull("no receivable exists until the issuance journal posts");
            item.SettledAmount.Should().BeNull();
            item.OutstandingAmount.Should().BeNull();
            item.SourceStatus.Should().Be("NotIssued");
        });
        items.Single(item => item.ItemId.Contains("call-1", StringComparison.Ordinal)).Attention.Should().Be("DueSoon");
        var overdue = items.Single(item => item.ItemId.Contains("call-2", StringComparison.Ordinal));
        overdue.Attention.Should().Be("NeedsReview");
        overdue.Detail.Should().Contain("Planned allocation 75.00 USD").And.Contain("without an issued notice");
    }

    [Fact]
    public void Postings_after_the_as_of_date_are_not_counted_so_an_earlier_view_is_reproducible()
    {
        var call = Call("call-1", dueDate: new DateOnly(2026, 10, 10), ("inv-a", 100m));
        var workbench = Workbench([call],
            Posting("issue-1", call, "inv-a", "Issuance", 100m, call.NoticeDate),
            Posting("fund-1", call, "inv-a", "Funding", 60m, new DateOnly(2026, 10, 8)),
            Posting("fund-2", call, "inv-a", "Funding", 40m, new DateOnly(2026, 10, 20)));

        var (source, items) = Agenda.FromCapitalCalls(workbench, AsOf, 90, 7);

        items.Should().ContainSingle().Which.OutstandingAmount.Should().Be(40m);
        source.Detail.Should().Contain("1 posting(s) effective after the as-of date are not counted");

        var later = Agenda.FromCapitalCalls(workbench, new DateOnly(2026, 10, 21), 90, 7).Items;
        later.Should().ContainSingle().Which.Attention.Should().Be("Covered");
    }

    [Fact]
    public void Old_funded_calls_leave_the_agenda_but_old_unfunded_calls_stay()
    {
        var oldFunded = Call("call-old-funded", dueDate: new DateOnly(2026, 6, 1), ("inv-a", 100m));
        var oldOpen = Call("call-old-open", dueDate: new DateOnly(2026, 6, 1), ("inv-b", 50m));
        var beyond = Call("call-far", dueDate: AsOf.AddDays(200), ("inv-c", 10m));
        var workbench = Workbench([oldFunded, oldOpen, beyond],
            Posting("issue-1", oldFunded, "inv-a", "Issuance", 100m, oldFunded.NoticeDate),
            Posting("fund-1", oldFunded, "inv-a", "Funding", 100m, new DateOnly(2026, 6, 1)),
            Posting("issue-2", oldOpen, "inv-b", "Issuance", 50m, oldOpen.NoticeDate));

        var items = Agenda.FromCapitalCalls(workbench, AsOf, 90, 7).Items;

        items.Should().ContainSingle().Which.ItemId.Should().Contain("call-old-open");
        items[0].Attention.Should().Be("PastDue");
    }

    [Fact]
    public void Capital_call_totals_stay_in_their_own_category_and_currency()
    {
        var call = Call("call-1", dueDate: new DateOnly(2026, 10, 10), ("inv-a", 100m), ("inv-b", 200m));
        var part = Agenda.FromCapitalCalls(Workbench([call],
            Posting("issue-a", call, "inv-a", "Issuance", 100m, call.NoticeDate),
            Posting("issue-b", call, "inv-b", "Issuance", 200m, call.NoticeDate),
            Posting("fund-a", call, "inv-a", "Funding", 100m, new DateOnly(2026, 10, 9))), AsOf, 90, 7);

        var agenda = Agenda.Compose(AsOf, 90, 7, Book, DateTimeOffset.UnixEpoch, [part]);

        var total = agenda.Totals.Should().ContainSingle().Subject;
        total.Should().Be(new FinancialObligationAgendaTotalDto("CapitalCall", "USD", 2, 300m, 100m, 200m, 200m));
        agenda.Sources.Should().ContainSingle().Which.Label.Should().Be("Investor capital-call funding");
    }

    private static FinancialObligationAgendaItemDto Single(PrivateCapitalWorkbenchDto workbench)
        => Agenda.FromCapitalCalls(workbench, AsOf, 90, 7).Items.Should().ContainSingle().Subject;

    private static PrivateCapitalWorkbenchDto Workbench(IReadOnlyList<PrivateCapitalCallDto> calls, params PrivateCapitalPostingReceiptDto[] receipts)
        => new(Scope, [], calls, receipts, DateTimeOffset.UnixEpoch);

    private static PrivateCapitalCallDto Call(string callId, DateOnly dueDate, params (string Investor, decimal Amount)[] lines)
        => new(callId, Scope, Guid.Empty.ToString("D"), dueDate.AddDays(-10), dueDate, lines.Sum(line => line.Amount), "Synthetic",
            "plan-hash", lines.Select(line => new PrivateCapitalCallLineDto($"{callId}:{line.Investor}", $"commit-{line.Investor}", 1,
                line.Investor, $"account-{line.Investor}", line.Amount, 1000m, 1000m - line.Amount)).ToArray(),
            "preparer", DateTimeOffset.UnixEpoch);

    private static PrivateCapitalPostingReceiptDto Posting(string postingId, PrivateCapitalCallDto call, string investor, string kind,
        decimal amount, DateOnly effective)
        => new(postingId, Scope, $"commit-{investor}", call.CallId, $"{call.CallId}:{investor}", kind, amount, Guid.NewGuid(), effective,
            kind == "Funding" ? $"receipt-{postingId}" : null, kind == "Funding" ? $"bank-{postingId}" : null);
}
