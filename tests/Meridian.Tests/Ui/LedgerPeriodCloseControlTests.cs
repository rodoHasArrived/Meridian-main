using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Shared.Services;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed class LedgerPeriodCloseControlTests
{
    private static readonly Guid Book = Guid.NewGuid();
    private static readonly Guid Period = Guid.NewGuid();
    private static readonly CloseReadinessScopeDto Scope = new("fund", Book, Guid.NewGuid(), "entity", Period.ToString("D"));
    private static readonly DateOnly Date = new(2026, 6, 30);
    private static readonly LedgerPeriodDto June = new(Period, Book, 2026, 6, "June", Date.AddDays(-29), Date,
        LedgerPeriodStatusDto.SoftClosed, DateTimeOffset.UnixEpoch, null, 1);

    private static LedgerPeriodSummaryDto Summary(decimal amount = 120m) => new(Period, Book, 2026, 6, "June",
        [new("Cash", "Asset", null, null, amount, 0, amount, 1), new("Capital", "Equity", null, null, 0, amount, amount, 1)],
        amount, amount, 0, null, 0, LedgerPeriodSignoffStatusDto.Pending, DateTimeOffset.UtcNow);

    private static LedgerPeriodCloseControl Control(LedgerPeriodSummaryDto? summary,
        ManualJournalEntryDraftDto? draft = null, params LedgerPeriodDto[] periods)
    {
        var books = Substitute.For<ILedgerBookService>();
        books.ListPeriodsAsync(Arg.Any<LedgerPeriodQuery>(), Arg.Any<CancellationToken>())
            .Returns(periods.Length == 0 ? [June] : periods);
        books.GetPeriodSummaryAsync(Period, Arg.Any<CancellationToken>()).Returns(summary);
        var drafts = Substitute.For<IManualJournalEntryDraftStore>();
        drafts.ListAsync("fund", Book, Arg.Any<CancellationToken>(), "tenant", "company")
            .Returns(Task.FromResult<IReadOnlyList<ManualJournalEntryDraftDto>>(draft is null ? [] : [draft]));
        return new(books, drafts);
    }

    private static async Task<FinancialCloseCheckDto> CheckAsync(LedgerPeriodCloseControl control)
        => (await control.EvaluateAsync(Scope, "tenant", "company", CancellationToken.None))!;

    [Fact]
    public async Task TrialBalance_RequiresBothGrossTotalsAndExactScope()
    {
        var summary = Summary();
        (await CheckAsync(Control(summary with { TotalCredits = 119m }))).Status.Should().Be("Blocked");
        (await CheckAsync(Control(summary with { TotalCredits = 119m, TotalDebits = 119m }))).Status.Should().Be("Blocked");
        (await CheckAsync(Control(summary with { PeriodId = Guid.NewGuid() }))).Status.Should().Be("Unavailable");
        (await CheckAsync(Control(null))).Status.Should().Be("Incomplete");
        (await CheckAsync(Control(summary, null, June, June))).Status.Should().Be("Incomplete");
        var ready = await CheckAsync(Control(summary));
        ready.Status.Should().Be("Ready");
        (await CheckAsync(Control(Summary()))).RecordIds.Should().Equal(ready.RecordIds);
        (await CheckAsync(Control(Summary(121m)))).RecordIds.Should().NotEqual(ready.RecordIds);
    }

    [Theory]
    [InlineData(ManualJournalEntryStatusDto.Submitted, "Blocked")]
    [InlineData(ManualJournalEntryStatusDto.Approved, "Blocked")]
    [InlineData(ManualJournalEntryStatusDto.Posted, "Ready")]
    [InlineData(ManualJournalEntryStatusDto.Rejected, "Ready")]
    public async Task PeriodDrafts_RequirePostingOrReviewedDisposition(ManualJournalEntryStatusDto status, string expected)
    {
        var draft = new ManualJournalEntryDraftDto(Guid.NewGuid(), status, "fund", Book, AccountingBasisKindDto.Primary,
            Date, null, "entity", null, "USD", "June interest", "operator", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1,
            [], [], []);
        var result = await CheckAsync(Control(Summary(), draft));
        result.Status.Should().Be(expected);
        if (expected == "Blocked")
            result.RecordIds.Should().Equal(draft.JournalEntryId.ToString("D"));
        (await CheckAsync(Control(Summary(), draft with { AccountingDate = Date.AddDays(1) }))).Status.Should().Be("Ready");
    }
}
