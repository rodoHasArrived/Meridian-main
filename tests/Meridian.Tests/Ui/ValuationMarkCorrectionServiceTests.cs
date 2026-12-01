using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Accounting;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Ui.Shared.Services;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// Tests detection of source price corrections after a valuation mark has posted.
/// </summary>
public sealed class ValuationMarkCorrectionServiceTests
{
    private const string Fund = "fund-alpha";
    private static readonly Guid BookId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private static readonly DateOnly ValuationDate = new(2026, 7, 15);
    private static readonly DateTimeOffset Now = new(2026, 8, 1, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task UnchangedSource_ProducesNoFindings()
    {
        var service = Create(
            [Posted("AAPL", 100m, "ref-aapl-1")],
            ("AAPL", new MarkPriceQuote(100m, "alpaca", "ref-aapl-1", FairValueLevel.Level1, ValuationDate)));

        var report = await service.CheckAsync(Request());

        report.PostedMarkCount.Should().Be(1);
        report.UnchangedCount.Should().Be(1);
        report.Findings.Should().BeEmpty();
        report.Unreadable.Should().BeEmpty();
        report.CheckedAt.Should().Be(Now);
    }

    [Fact]
    public async Task CorrectedPrice_IsReportedWithTheDifference()
    {
        var posted = Posted("AAPL", 100m, "ref-aapl-1");
        var service = Create(
            [posted],
            ("AAPL", new MarkPriceQuote(101.25m, "alpaca", "ref-aapl-2", FairValueLevel.Level1, ValuationDate)));

        var report = await service.CheckAsync(Request());

        var finding = report.Findings.Should().ContainSingle().Which;
        finding.Kind.Should().Be(ValuationMarkCorrectionKind.PriceChanged);
        finding.JournalEntryId.Should().Be(posted.JournalEntryId);
        finding.PostedPrice.Should().Be(100m);
        finding.CurrentPrice.Should().Be(101.25m);
        finding.PriceDifference.Should().Be(1.25m);
        finding.CurrentEvidenceReference.Should().Be("ref-aapl-2");
        finding.Detail.Should().Contain("Rerun the valuation");
        report.UnchangedCount.Should().Be(0);
    }

    [Fact]
    public async Task MovedObservationDate_SourceRecordChange_AndMissingPrice_AreDistinguished()
    {
        var service = Create(
            [
                Posted("AAPL", 100m, "ref-aapl-1"),
                Posted("MSFT", 50m, "ref-msft-1"),
                Posted("NVDA", 70m, "ref-nvda-1")
            ],
            ("AAPL", new MarkPriceQuote(100m, "alpaca", "ref-aapl-1", FairValueLevel.Level1, ValuationDate.AddDays(-1))),
            ("MSFT", new MarkPriceQuote(50m, "alpaca", "ref-msft-revised", FairValueLevel.Level1, ValuationDate)));

        var report = await service.CheckAsync(Request());

        report.Findings.Should().HaveCount(3);
        report.Findings.Single(f => f.Symbol == "AAPL").Kind.Should().Be(ValuationMarkCorrectionKind.PriceChanged);
        report.Findings.Single(f => f.Symbol == "AAPL").Detail.Should().Contain("observation date moved");
        report.Findings.Single(f => f.Symbol == "MSFT").Kind.Should().Be(ValuationMarkCorrectionKind.SourceChanged);
        var missing = report.Findings.Single(f => f.Symbol == "NVDA");
        missing.Kind.Should().Be(ValuationMarkCorrectionKind.MarkUnavailable);
        missing.CurrentPrice.Should().BeNull();
        missing.PriceDifference.Should().BeNull();
    }

    [Fact]
    public async Task LaterPostedRemark_SupersedesTheEarlierMark()
    {
        var original = Posted("AAPL", 100m, "ref-aapl-1") with { PostedAtUtc = Now.AddDays(-10) };
        var remark = Posted("AAPL", 101.25m, "ref-aapl-2") with { PostedAtUtc = Now.AddDays(-2) };
        var service = Create(
            [original, remark],
            ("AAPL", new MarkPriceQuote(101.25m, "alpaca", "ref-aapl-2", FairValueLevel.Level1, ValuationDate)));

        var report = await service.CheckAsync(Request());

        report.PostedMarkCount.Should().Be(1, "only the latest posted mark for a position and date is compared");
        report.Findings.Should().BeEmpty();
    }

    [Fact]
    public async Task UnpostedOutOfWindowAndUnreadableMarks_AreNotCompared()
    {
        var prices = Substitute.For<IMarkPriceSource>();
        var service = Create(
            prices,
            [
                Posted("AAPL", 100m, "ref-1") with { Status = ManualJournalEntryStatusDto.Approved },
                Posted("MSFT", 50m, "ref-2", ValuationDate.AddMonths(-3)),
                Posted("NVDA", 70m, "ref-3") with { ValuationMarkEvidenceJson = "{not-json" }
            ]);

        var report = await service.CheckAsync(Request());

        report.PostedMarkCount.Should().Be(0);
        report.Findings.Should().BeEmpty();
        report.Unreadable.Should().ContainSingle().Which.Should().Contain("cannot be read");
        await prices.DidNotReceiveWithAnyArgs().GetMarkPriceAsync(default!, default, default);
    }

    [Fact]
    public async Task InvalidWindow_IsRejected()
    {
        var service = Create([]);

        var reversed = () => service.CheckAsync(Request() with { From = ValuationDate, To = ValuationDate.AddDays(-1) });
        var tooWide = () => service.CheckAsync(Request() with { From = ValuationDate.AddDays(-400), To = ValuationDate });

        await reversed.Should().ThrowAsync<ArgumentException>();
        await tooWide.Should().ThrowAsync<ArgumentException>();
    }

    private static ValuationMarkCorrectionRequest Request()
        => new(Fund, new DateOnly(2026, 7, 1), new DateOnly(2026, 7, 31), BookId, "tenant-1", "company-1");

    private static ValuationMarkCorrectionService Create(
        IReadOnlyList<ManualJournalEntryDraftDto> drafts,
        params (string Symbol, MarkPriceQuote Quote)[] quotes)
    {
        var prices = Substitute.For<IMarkPriceSource>();
        prices.GetMarkPriceAsync(Arg.Any<string>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(call => quotes.FirstOrDefault(q => q.Symbol == call.ArgAt<string>(0)).Quote);
        return Create(prices, drafts);
    }

    private static ValuationMarkCorrectionService Create(IMarkPriceSource prices, IReadOnlyList<ManualJournalEntryDraftDto> drafts)
    {
        var store = Substitute.For<IManualJournalEntryDraftStore>();
        store.ListAsync(Fund, BookId, Arg.Any<CancellationToken>(), "tenant-1", "company-1").Returns(drafts);
        var time = Substitute.For<TimeProvider>();
        time.GetUtcNow().Returns(Now);
        return new ValuationMarkCorrectionService(store, prices, time);
    }

    private static ManualJournalEntryDraftDto Posted(string symbol, decimal price, string evidenceReference, DateOnly? valuationDate = null)
    {
        var date = valuationDate ?? ValuationDate;
        var evidence = new[]
        {
            new ValuationMarkEvidence(Fund, symbol, null, "acct-1", date, date, price,
                DailyPortfolioPriceConfidence.High, 3, DailyPortfolioPriceConfidence.Medium, "mark-freshness-v1", evidenceReference)
        };
        return new ManualJournalEntryDraftDto(
            JournalEntryId: Guid.NewGuid(),
            Status: ManualJournalEntryStatusDto.Posted,
            FundProfileId: Fund,
            LedgerBookId: BookId,
            AccountingBasis: AccountingBasisKindDto.Primary,
            AccountingDate: date,
            PeriodId: "2026-07",
            EntityId: null,
            FundNodeId: null,
            Currency: "USD",
            Memo: $"Fair value mark for {symbol}",
            PreparedBy: "automated-journal",
            CreatedAtUtc: Now.AddDays(-5),
            UpdatedAtUtc: Now.AddDays(-5),
            Version: 3,
            Lines: [],
            EvidenceLinks: [],
            ValidationIssues: [],
            PostedAtUtc: Now.AddDays(-5),
            ValuationMarkEvidenceJson: JsonSerializer.Serialize(evidence));
    }
}
