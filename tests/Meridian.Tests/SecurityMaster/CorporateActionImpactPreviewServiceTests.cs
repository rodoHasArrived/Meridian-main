using FluentAssertions;
using Meridian.Application.SecurityMaster.CorporateActions;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Tenancy;
using Meridian.Ledger;
using Meridian.Storage.AssetOperations;
using Meridian.Storage.Ledger;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// A 0.24 USD dividend, ex 12 November 2026, was accepted and posted. A correction to 0.26 is waiting.
/// The preview lists what the correction could affect and says plainly what it cannot know.
/// </summary>
public sealed class CorporateActionImpactPreviewServiceTests
{
    private static readonly Guid Acme = Guid.Parse("1c7a1c55-6b9e-4f0e-a7c1-2d7a6c9f0a01");
    private static readonly Guid Other = Guid.Parse("1c7a1c55-6b9e-4f0e-a7c1-2d7a6c9f0a02");
    private static readonly Guid AcceptedId = Guid.Parse("1c7a1c55-6b9e-4f0e-a7c1-2d7a6c9f0a03");
    private static readonly DateOnly ExDate = new(2026, 11, 12);

    [Fact]
    public async Task CorrectedDividend_ListsTheLotHeldBeforeTheExDate_AndItsAutomatedJournalsAsRecordedLinks()
    {
        var fixture = new Fixture();
        var lot = fixture.AddLot(fixture.Book, "LOT-1", acquired: new(2026, 1, 5));
        var journals = new[] { DividendJournalKeys.Accrual, DividendJournalKeys.WithholdingAccrual, DividendJournalKeys.Paid, DividendJournalKeys.WithholdingSettled }
            .Select(prefix => fixture.AddJournal(fixture.Book, key: $"{prefix}{AcceptedId:N}|broker-1")).ToArray();

        var preview = await fixture.PreviewAsync();

        preview.IsCorrection.Should().BeTrue();
        preview.SupersededAction!.DividendPerShare.Should().Be(0.24m);
        preview.HoldingDates.Should().Equal(ExDate.AddDays(-1));
        preview.Lots.Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            BookName = "Fund book",
            TaxLotRecordId = lot,
            HoldingDate = ExDate.AddDays(-1),
            Side = "Long",
            OpenQuantity = 100m,
            QuantityBasis = "Units",
            CostBasis = (decimal?)1_000m,
            Currency = "USD",
        });
        preview.Journals.Select(static journal => journal.JournalEntryId).Should().BeEquivalentTo(journals);
        preview.Journals.Should().OnlyContain(static journal => journal.Link == CorporateActionImpactLinks.RecordedLink
            && journal.LinkReason == CorporateActionImpactLinkReasons.DividendPosting
            && journal.TotalDebits == 24m && journal.PeriodStatus == "Open");
        preview.IsReadComplete.Should().BeTrue();
        preview.Issues.Should().BeEmpty();
        await fixture.AssertNothingWrittenAsync();
    }

    [Fact]
    public async Task CaseJournal_AndItsReversal_AreLinked_EvenWhenNoLineNamesTheSecurity()
    {
        var fixture = new Fixture();
        var posted = fixture.AddJournal(fixture.Book, identified: false);
        fixture.AddCase(AcceptedId, posted);
        // The adjustment of the reversal is stored first, so one pass over the rows would miss it.
        var reversalId = Guid.NewGuid();
        var adjustment = fixture.AddJournal(fixture.Book, identified: false, parent: reversalId);
        fixture.AddJournal(fixture.Book, identified: false, parent: posted, id: reversalId);

        var preview = await fixture.PreviewAsync();

        preview.Journals.ToDictionary(static journal => journal.JournalEntryId, static journal => journal.LinkReason)
            .Should().BeEquivalentTo(new Dictionary<Guid, string>
            {
                [posted] = CorporateActionImpactLinkReasons.ProcessingCase,
                [reversalId] = CorporateActionImpactLinkReasons.FollowsLinkedJournal,
                [adjustment] = CorporateActionImpactLinkReasons.FollowsLinkedJournal,
            });
    }

    [Fact]
    public async Task EarlierJournal_IsListedOnlyWhenACaseRecordedIt()
    {
        var fixture = new Fixture();
        var caseJournal = fixture.AddJournal(fixture.Book, date: ExDate.AddDays(-20));
        fixture.AddCase(AcceptedId, caseJournal);
        fixture.AddJournal(fixture.Book, date: ExDate.AddDays(-20));

        var preview = await fixture.PreviewAsync();

        preview.JournalsFrom.Should().Be(ExDate);
        preview.Journals.Should().ContainSingle().Which.JournalEntryId.Should().Be(caseJournal);
        preview.IsReadComplete.Should().BeTrue();
    }

    [Fact]
    public async Task CaseJournalOutsideTheReadableBooks_IsReportedButNotShown()
    {
        var fixture = new Fixture();
        var foreign = fixture.AddBook("Foreign book", "fund-foreign", new("fund-foreign", "tenant-b", "company-b"));
        fixture.AddCase(AcceptedId, fixture.AddJournal(foreign));

        var preview = await fixture.PreviewAsync();

        preview.Journals.Should().BeEmpty();
        preview.Issues.Should().ContainSingle().Which.Code.Should().Be(CorporateActionImpactIssueCodes.LinkedJournalNotFound);
        preview.Issues[0].Message.Should().NotContain("Foreign");
        preview.IsReadComplete.Should().BeFalse();
    }

    [Fact]
    public async Task ManualJournal_IsAnUnlinkedCandidate_AndAnotherSecuritysJournalIsNot()
    {
        var fixture = new Fixture();
        var manual = fixture.AddJournal(fixture.Book, key: "manual-je:1");
        var otherAction = fixture.AddJournal(fixture.Book, key: $"{DividendJournalKeys.Accrual}{Guid.NewGuid():N}|-");
        fixture.AddJournal(fixture.Book, security: Other);
        var linked = fixture.AddJournal(fixture.Book, key: $"{DividendJournalKeys.Accrual}{AcceptedId:N}|-");

        var preview = await fixture.PreviewAsync();

        preview.Journals.Select(static journal => journal.JournalEntryId).Should().BeEquivalentTo([manual, otherAction, linked]);
        preview.Journals[0].JournalEntryId.Should().Be(linked, "recorded links come first");
        preview.Journals.Skip(1).Should().OnlyContain(static journal => journal.Link == CorporateActionImpactLinks.NoRecordedLink
            && journal.LinkReason == CorporateActionImpactLinkReasons.SecurityOnLine);
    }

    [Fact]
    public async Task TickerMatch_CountsOnlyWhenNothingIdentifiesTheSecurity()
    {
        var fixture = new Fixture();
        var current = fixture.AddJournal(fixture.Book, identified: false, symbol: "acme");
        var renamedSinceExDate = fixture.AddJournal(fixture.Book, identified: false, symbol: "ACMEOLD");
        fixture.AddJournal(fixture.Book, identified: false, symbol: "LONGGONE");
        fixture.AddJournal(fixture.Book, security: Other, symbol: "ACME");

        var preview = await fixture.PreviewAsync();

        preview.Journals.Select(static journal => journal.JournalEntryId).Should().BeEquivalentTo([current, renamedSinceExDate]);
        preview.Journals.Should().OnlyContain(static journal => journal.LinkReason == CorporateActionImpactLinkReasons.SymbolOnly);
    }

    [Fact]
    public async Task ChangedExDate_ReadsBothHoldingDates_AndShowsALaterLotOnlyOnTheLaterDate()
    {
        var fixture = new Fixture(proposedExDate: ExDate.AddDays(5));
        fixture.AddLot(fixture.Book, "OLD", acquired: new(2026, 1, 5));
        fixture.AddLot(fixture.Book, "BETWEEN", acquired: ExDate.AddDays(2));

        var preview = await fixture.PreviewAsync();

        preview.HoldingDates.Should().Equal(ExDate.AddDays(-1), ExDate.AddDays(4));
        preview.JournalsFrom.Should().Be(ExDate);
        preview.Lots.Select(static lot => (lot.LotId, lot.HoldingDate)).Should().Equal(
            ("OLD", ExDate.AddDays(-1)), ("OLD", ExDate.AddDays(4)), ("BETWEEN", ExDate.AddDays(4)));
        preview.LotCount.Should().Be(2, "one lot was held on both dates");
        preview.LotRowCount.Should().Be(3);
    }

    [Fact]
    public async Task ShortLots_AreListedWithTheirSide()
    {
        var fixture = new Fixture();
        fixture.AddLot(fixture.Book, "SHORT-1", acquired: new(2026, 1, 5), side: BookPositionSides.Short);

        (await fixture.PreviewAsync()).Lots.Should().ContainSingle().Which.Side.Should().Be("Short");
    }

    [Fact]
    public async Task LotWithoutCostEvidence_ShowsAnUnknownCost_NotZero()
    {
        var fixture = new Fixture();
        fixture.AddLot(fixture.Book, "LEGACY", acquired: new(2026, 1, 5), withCost: false);

        var preview = await fixture.PreviewAsync();

        preview.Lots.Should().ContainSingle().Which.CostBasis.Should().BeNull();
        preview.Issues.Should().ContainSingle().Which.Code.Should().Be(CorporateActionImpactIssueCodes.LotCostUnavailable);
    }

    [Theory]
    [InlineData(100, 100, 1_000)]
    // A sale after the date, then a cost change: the current record cannot describe the 100 units held.
    [InlineData(40, 100, 1_000)]
    [InlineData(100, null, null)]
    // A state for a different quantity proves nothing about this lot on this date.
    [InlineData(100, 60, null)]
    public async Task CostChangedAfterTheHoldingDate_ShowsTheCostOnThatDate_OrUnknown(int adjustedQuantity, int? retainedQuantity, int? expected)
    {
        var fixture = new Fixture();
        var id = fixture.AddLot(fixture.Book, "RETURNED", acquired: new(2026, 1, 5));
        fixture.AdjustCostAfterwards(id, adjustedQuantity, 900m, retainedQuantity);

        var preview = await fixture.PreviewAsync();

        var lot = preview.Lots.Should().ContainSingle().Subject;
        lot.OpenQuantity.Should().Be(100m);
        lot.QuantityBasis.Should().Be("Units");
        lot.CostBasis.Should().Be(expected);
        preview.Issues.Select(static issue => issue.Code).Should().Equal(
            expected is null ? [CorporateActionImpactIssueCodes.LotCostUnavailable] : Array.Empty<string>());
    }

    [Theory]
    [InlineData("acme", true)]
    [InlineData("LONGGONE", true)]
    [InlineData(null, true)]
    [InlineData("OTHER", false)]
    public async Task LotWithNoSecurityIdentity_MarksTheAnswerIncomplete_WhenItMayBeThisSecurity(string? symbol, bool reported)
    {
        foreach (var correction in new[] { true, false })
        {
            var fixture = new Fixture(correction: correction);
            fixture.Unidentified.Add(new(fixture.Book.LedgerBookId, symbol, null));
            fixture.Unidentified.Add(new(fixture.Book.LedgerBookId, "ACME", Other));

            var preview = await fixture.PreviewAsync();

            preview.Lots.Should().BeEmpty();
            preview.IsReadComplete.Should().Be(!reported);
            preview.Issues.Select(static issue => issue.Code).Should().Equal(
                reported ? [CorporateActionImpactIssueCodes.UnidentifiedLots] : Array.Empty<string>());
        }
    }

    [Theory]
    [InlineData("tenant-b", "company-a")]
    [InlineData("tenant-a", "company-b")]
    [InlineData("tenant-a", null)]
    [InlineData(null, null)]
    public async Task BookOfAnotherOwner_IsAbsentWithoutATrace(string? tenant, string? company)
    {
        var fixture = new Fixture();
        var foreign = fixture.AddBook("Foreign book", "fund-foreign", tenant is null ? null : new("fund-foreign", tenant, company));
        fixture.AddLot(foreign, "SECRET", acquired: new(2026, 1, 5));
        fixture.AddJournal(foreign);

        var preview = await fixture.PreviewAsync();

        preview.Lots.Should().BeEmpty();
        preview.Journals.Should().BeEmpty();
        preview.SearchedBookCount.Should().Be(1);
        preview.Issues.Should().BeEmpty();
        await fixture.Ledger.DidNotReceive().QueryAsync(
            Arg.Is<LedgerJournalEntryQuery>(query => query.LedgerBookId == foreign.LedgerBookId), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OwnBookTheCallerMayNotRead_IsWithheld_AndTheAnswerIsIncomplete()
    {
        var fixture = new Fixture();
        var withheld = fixture.AddBook("Restricted book", "fund-1");
        fixture.AddLot(withheld, "HIDDEN", acquired: new(2026, 1, 5));
        fixture.Denied.Add(withheld.LedgerBookId);

        var preview = await fixture.PreviewAsync();

        preview.Lots.Should().BeEmpty();
        preview.IsReadComplete.Should().BeFalse();
        preview.Issues.Should().ContainSingle().Which.Should().Match<CorporateActionImpactIssueDto>(issue =>
            issue.Code == CorporateActionImpactIssueCodes.BooksWithheld && issue.LedgerBookId == null && !issue.Message.Contains("Restricted"));
    }

    [Fact]
    public async Task JournalInABookThatNeverHeldALot_IsStillFound()
    {
        var fixture = new Fixture();
        var journalOnly = fixture.AddBook("Journal-only book", "fund-1");
        var journal = fixture.AddJournal(journalOnly);

        (await fixture.PreviewAsync()).Journals.Should().ContainSingle().Which.JournalEntryId.Should().Be(journal);
    }

    [Fact]
    public async Task UnreadableBook_IsNamed_AndTheOtherBooksRowsRemain()
    {
        var fixture = new Fixture();
        fixture.AddLot(fixture.Book, "LOT-1", acquired: new(2026, 1, 5));
        var journal = fixture.AddJournal(fixture.Book);
        var broken = fixture.AddBook("Broken book", "fund-1");
        fixture.AddLot(broken, "LOT-2", acquired: new(2026, 1, 5));
        fixture.UnreadableLots.Add(broken.LedgerBookId);
        fixture.UnreadableJournals.Add(broken.LedgerBookId);

        var preview = await fixture.PreviewAsync();

        preview.Lots.Should().ContainSingle().Which.LotId.Should().Be("LOT-1");
        preview.Journals.Should().ContainSingle().Which.JournalEntryId.Should().Be(journal);
        preview.IsReadComplete.Should().BeFalse();
        preview.Issues.Select(static issue => issue.Code).Should().BeEquivalentTo(
            [CorporateActionImpactIssueCodes.BookLotsUnreadable, CorporateActionImpactIssueCodes.BookJournalsUnreadable]);
        preview.Issues.Should().OnlyContain(issue => issue.Message.StartsWith("Broken book") && !issue.Message.Contains("synthetic")
            && issue.LedgerBookId == broken.LedgerBookId);
    }

    [Fact]
    public async Task HeldSecurityWithoutAPosition_IsAnIssue_ButAPositionOpenedLaterIsNot()
    {
        var missing = new Fixture();
        missing.Holding.Add(missing.Book.LedgerBookId);
        var later = new Fixture();
        later.AddLot(later.Book, "LATER", acquired: ExDate.AddDays(3));

        var missingPreview = await missing.PreviewAsync();
        var laterPreview = await later.PreviewAsync();

        missingPreview.Issues.Should().ContainSingle().Which.Code.Should().Be(CorporateActionImpactIssueCodes.NoBookPosition);
        missingPreview.IsReadComplete.Should().BeFalse();
        laterPreview.Lots.Should().BeEmpty();
        laterPreview.Issues.Should().BeEmpty();
    }

    [Fact]
    public async Task FullCasePage_IsReportedAsTruncated()
    {
        var fixture = new Fixture();
        for (var index = 0; index < 500; index++)
            fixture.AddCase(Guid.NewGuid(), null);

        var preview = await fixture.PreviewAsync();

        preview.IsReadComplete.Should().BeFalse();
        preview.Issues.Should().ContainSingle().Which.Code.Should().Be(CorporateActionImpactIssueCodes.CaseListTruncated);
    }

    [Fact]
    public async Task LongJournalList_ReturnsTheFirstRows_AndTheFullCount()
    {
        var fixture = new Fixture();
        for (var index = 0; index < CorporateActionImpactPreviewService.MaximumRows + 3; index++)
            fixture.AddJournal(fixture.Book);

        var preview = await fixture.PreviewAsync();

        preview.Journals.Should().HaveCount(CorporateActionImpactPreviewService.MaximumRows);
        preview.JournalCount.Should().Be(CorporateActionImpactPreviewService.MaximumRows + 3);
    }

    [Fact]
    public async Task FirstTimeAction_ListsLotsOnly_AndNeverReadsJournals()
    {
        var fixture = new Fixture(correction: false);
        fixture.AddLot(fixture.Book, "LOT-1", acquired: new(2026, 1, 5));
        fixture.AddJournal(fixture.Book);

        var preview = await fixture.PreviewAsync();

        preview.IsCorrection.Should().BeFalse();
        preview.JournalsFrom.Should().BeNull();
        preview.Lots.Should().ContainSingle();
        preview.Journals.Should().BeEmpty();
        await fixture.Ledger.DidNotReceiveWithAnyArgs().QueryAsync(default!, default);
    }

    [Fact]
    public async Task DeclaredPredecessorThatDisagrees_IsAConflict_WithNoLotsOrJournals()
    {
        var fixture = new Fixture();
        fixture.AddLot(fixture.Book, "LOT-1", acquired: new(2026, 1, 5));
        fixture.Proposal = fixture.Proposal with { ProposedAction = fixture.Proposal.ProposedAction with { SupersedesCorpActId = Guid.NewGuid() } };

        var preview = await fixture.PreviewAsync();

        preview.IsCorrection.Should().BeTrue();
        preview.Lots.Should().BeEmpty();
        preview.IsReadComplete.Should().BeFalse();
        preview.Issues.Should().ContainSingle().Which.Code.Should().Be(CorporateActionImpactIssueCodes.PredecessorConflict);
    }

    [Fact]
    public async Task PredecessorAbsentFromTheSecurityMaster_IsReported()
    {
        var fixture = new Fixture();
        fixture.Actions.Clear();

        (await fixture.PreviewAsync()).Issues.Should().ContainSingle()
            .Which.Code.Should().Be(CorporateActionImpactIssueCodes.PredecessorMissing);
    }

    [Fact]
    public async Task Cancellation_IsNeverReportedAsAnUnreadableBook()
    {
        var fixture = new Fixture();
        fixture.Ledger.ListLedgerBooksAsync(ct: Arg.Any<CancellationToken>()).ThrowsAsyncForAnyArgs(new OperationCanceledException());

        await fixture.Invoking(static item => item.PreviewAsync()).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task UnknownProposal_ReturnsNull()
    {
        var fixture = new Fixture();

        (await fixture.Service.GetAsync(Guid.NewGuid(), "tenant-a", "company-a")).Should().BeNull();
    }

    private sealed class Fixture
    {
        private readonly DateTimeOffset _now = new(2026, 11, 25, 12, 0, 0, TimeSpan.Zero);
        private readonly List<LedgerBookRecord> _books = [];
        private readonly Dictionary<string, FundProfileOwnership?> _owners = [];
        private readonly List<(LedgerTaxLotRecord Lot, string Side)> _lots = [];
        private readonly List<(LedgerJournalEntryRecord Record, Guid Book)> _journals = [];
        private readonly List<CorporateActionProcessingCaseDto> _cases = [];
        private readonly Dictionary<Guid, Guid> _periods = [];

        public ICorporateActionOperationsService Operations { get; } = Substitute.For<ICorporateActionOperationsService>();
        public ILedgerJournalStore Ledger { get; } = Substitute.For<ILedgerJournalStore>();
        public CorporateActionImpactPreviewService Service { get; }
        public LedgerBookRecord Book { get; }
        public List<CorporateActionDto> Actions { get; } = [];
        public HashSet<Guid> Holding { get; } = [];
        public List<LedgerUnidentifiedLotGroup> Unidentified { get; } = [];
        public List<LedgerTaxLotRecord> States { get; } = [];
        public HashSet<Guid> Denied { get; } = [];
        public HashSet<Guid> UnreadableLots { get; } = [];
        public HashSet<Guid> UnreadableJournals { get; } = [];
        public CorporateActionSourceProposalDto Proposal { get; set; }

        public Fixture(DateOnly? proposedExDate = null, bool correction = true)
        {
            Book = AddBook("Fund book", "fund-1", new("fund-1", "TENANT-A", "Company-A"));
            var accepted = Dividend(AcceptedId, 0.24m, ExDate);
            Actions.Add(accepted);
            var parent = Source(accepted, null) with { AcceptedCorporateActionId = AcceptedId };
            Proposal = Source(Dividend(Guid.NewGuid(), 0.26m, proposedExDate ?? ExDate), correction ? parent.ProposalId : null);
            Operations.GetSourceProposalAsync(parent.ProposalId, Arg.Any<CancellationToken>()).Returns(parent);
            Operations.GetSourceProposalAsync(Proposal.ProposalId, Arg.Any<CancellationToken>()).Returns(_ => Proposal);
            Operations.ListCasesAsync("tenant-a", "company-a", Acme, null, 500, Arg.Any<CancellationToken>()).Returns(_ => _cases);

            var securities = Substitute.For<ISecurityMasterQueryService>();
            securities.GetCorporateActionsAsync(Acme, Arg.Any<CancellationToken>()).Returns(_ => Actions);
            var start = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
            securities.GetByIdAsync(Acme, Arg.Any<CancellationToken>()).Returns(new SecurityDetailDto(
                Acme, "Equity", SecurityStatusDto.Active, "Acme", "USD", default, default,
                [
                    new(SecurityIdentifierKind.Ticker, "LONGGONE", false, start, start.AddYears(1)),
                    new(SecurityIdentifierKind.Ticker, "ACMEOLD", false, start.AddYears(1), new DateTimeOffset(2026, 11, 18, 0, 0, 0, TimeSpan.Zero)),
                    new(SecurityIdentifierKind.Ticker, "ACME", true, new DateTimeOffset(2026, 11, 18, 0, 0, 0, TimeSpan.Zero)),
                ], [], 1, start, null));

            var positions = Substitute.For<IInstrumentPositionProjectionStore>();
            positions.GetAsOfAsync(Acme, Arg.Any<Guid>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
                .Returns(call => Positions(lot => lot.LedgerBookId == call.ArgAt<Guid>(1) && lot.AcquiredDate <= call.ArgAt<DateOnly>(2)));
            positions.GetSecurityAsync(Acme, Arg.Any<CancellationToken>()).Returns(_ => Positions(static _ => true));

            Ledger.ListLedgerBooksAsync(ct: Arg.Any<CancellationToken>()).ReturnsForAnyArgs(_ => _books);
            Ledger.ListLedgerBookIdsHoldingSecurityAsync(Acme, Arg.Any<CancellationToken>()).Returns(_ => Holding.ToArray());
            Ledger.ListUnidentifiedTaxLotGroupsAsync(Arg.Any<IReadOnlyList<Guid>>(), ExDate.AddDays(-1), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
                .Returns(_ => Unidentified);
            Ledger.ListTaxLotStatesAsOfAsync(Arg.Any<Guid>(), Arg.Any<IReadOnlyList<Guid>>(), ExDate.AddDays(-1), Arg.Any<CancellationToken>())
                .Returns(_ => States);
            Ledger.ListOpenTaxLotsByAssetScopeAsync(Arg.Any<Guid>(), Acme, Arg.Any<Guid>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var book = call.ArgAt<Guid>(0);
                    if (UnreadableLots.Contains(book))
                        throw new LedgerValidationException("synthetic missing lot history");
                    return _lots.Where(item => item.Lot.LedgerBookId == book && item.Lot.BookPositionId == call.ArgAt<Guid>(2)
                        && item.Lot.AcquiredDate <= call.ArgAt<DateOnly>(3)).Select(static item => item.Lot).ToArray();
                });
            Ledger.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>()).Returns(call =>
            {
                var query = call.Arg<LedgerJournalEntryQuery>();
                if (query.LedgerBookId is { } book && UnreadableJournals.Contains(book))
                    throw new InvalidOperationException("synthetic journal outage");
                return _journals.Where(item => (query.LedgerBookId is null || item.Book == query.LedgerBookId)
                        && (query.JournalEntryId is null || item.Record.Entry.JournalEntryId == query.JournalEntryId)
                        && (query.EffectiveFrom is null || item.Record.Entry.Metadata.EffectiveDate >= query.EffectiveFrom))
                    .Select(static item => item.Record).ToArray();
            });
            Ledger.GetPeriodAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call => new LedgerAccountingPeriod(
                call.Arg<Guid>(), _periods[call.Arg<Guid>()], 2026, 11, "Nov 2026", new(2026, 11, 1), new(2026, 11, 30), "Open", _now, null, 1));

            var tenancy = Substitute.For<IFundProfileTenancyRegistry>();
            tenancy.ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call => _owners[call.Arg<string>()]);
            Service = new CorporateActionImpactPreviewService(Operations, securities, positions, Ledger, tenancy,
                (books, _) => Task.FromResult<IReadOnlySet<Guid>>(books.Select(static book => book.LedgerBookId).Where(id => !Denied.Contains(id)).ToHashSet()),
                NullLogger<CorporateActionImpactPreviewService>.Instance, new FixedTimeProvider(_now));
        }

        public async Task<CorporateActionImpactPreviewDto> PreviewAsync()
            => (await Service.GetAsync(Proposal.ProposalId, "tenant-a", "company-a"))!;

        public LedgerBookRecord AddBook(string name, string fund, FundProfileOwnership? owner = null)
        {
            _owners.TryAdd(fund, owner);
            var book = new LedgerBookRecord(Guid.NewGuid(), fund, Guid.NewGuid(), FundStructureNodeKindDto.Fund, name, "USD", _now, _now);
            _books.Add(book);
            _periods[book.LedgerBookId] = book.LedgerBookId;
            return book;
        }

        public Guid AddLot(LedgerBookRecord book, string lotId, DateOnly acquired, string side = BookPositionSides.Long, bool withCost = true)
        {
            Holding.Add(book.LedgerBookId);
            var id = Guid.NewGuid();
            var evidence = new RetainedEvidenceIdentityDto("acquisition-evidence", "evidence://synthetic/acquisition", new string('a', 64),
                "Synthetic", "fill-1", "Accepted", "synthetic-source-validation", _now,
                acquired, 1, _now, "synthetic-source-validation", "OpenLotAcquisition", id.ToString("D"));
            _lots.Add((new LedgerTaxLotRecord(id, book.LedgerBookId, new LedgerAccount("Investments", LedgerAccountType.Asset, Symbol: "ACME"),
                lotId, acquired, 100m, 100m, 10m, "USD", _now, _now, Version: 2, SecurityId: Acme, BookPositionId: Guid.NewGuid(),
                Acquisition: withCost ? new OpenLotAcquisitionDto(LotQuantityBasis.Units, "USD", "USD", 1m, 1_000m, 1_000m, acquired, null, [evidence]) : null), side));
            return id;
        }

        /// <summary>A later posting changed the cost; the read still returns the quantity held on the date.</summary>
        public void AdjustCostAfterwards(Guid lotId, decimal adjustedQuantity, decimal cost, int? retainedQuantity)
        {
            var index = _lots.FindIndex(item => item.Lot.TaxLotRecordId == lotId);
            var original = _lots[index].Lot;
            if (retainedQuantity is { } quantity)
                States.Add(original with { OpenQuantity = quantity });
            var batch = Guid.NewGuid();
            _lots[index] = (original with
            {
                LastMutationBatchId = batch,
                BasisAdjustment = new(batch, OpenLotBasisAdjustmentReasons.CapitalReturn, adjustedQuantity, cost, cost),
            }, _lots[index].Side);
        }

        public Guid AddJournal(LedgerBookRecord book, string? key = null, DateOnly? date = null, Guid? parent = null, Guid? id = null,
            string? symbol = null, bool identified = true, Guid? security = null)
        {
            Guid? securityId = identified ? security ?? Acme : null;
            var journalId = id ?? Guid.NewGuid();
            var effective = date ?? ExDate;
            // Posted long after the accounting date: the accounting date decides whether an entry is in range.
            var entry = new JournalEntry(journalId, _now, "Dividend entry",
                [
                    new(Guid.NewGuid(), journalId, _now, new LedgerAccount("Dividends receivable", LedgerAccountType.Asset, symbol, SecurityId: securityId), 24m, 0m, "Dividend entry"),
                    new(Guid.NewGuid(), journalId, _now, new LedgerAccount("Dividend income", LedgerAccountType.Revenue), 0m, 24m, "Dividend entry"),
                ], new JournalEntryMetadata(EffectiveDate: effective, IdempotencyKey: key));
            _journals.Add((new LedgerJournalEntryRecord(entry, Guid.NewGuid(), book.LedgerBookId, null, null, _journals.Count + 1, _now,
                SourceJournalEntryId: parent), book.LedgerBookId));
            return journalId;
        }

        public void AddCase(Guid actionId, Guid? journalId)
            => _cases.Add(new CorporateActionProcessingCaseDto(Guid.NewGuid(), Guid.NewGuid(), actionId, Acme,
                new CorporateActionCaseScopeDto("tenant-a", "company-a"), CorporateActionCaseStates.Posted, 4, null, null, null, "ingest", _now, "ingest", _now)
            {
                AccountingStatus = new CorporateActionCaseAccountingStatusDto(null, null, true, null, null, null, journalId, _now),
            });

        public async Task AssertNothingWrittenAsync()
        {
            Operations.ReceivedCalls().Select(static call => call.GetMethodInfo().Name).Should().OnlyContain(static name =>
                name.StartsWith("Get") || name.StartsWith("List"));
            Ledger.ReceivedCalls().Select(static call => call.GetMethodInfo().Name).Should().OnlyContain(static name =>
                name.StartsWith("Get") || name.StartsWith("List") || name == nameof(ILedgerJournalStore.QueryAsync));
            await Operations.DidNotReceiveWithAnyArgs().AcceptSourceProposalAsync(default!, default);
        }

        private InstrumentPositionProjectionSnapshot Positions(Func<LedgerTaxLotRecord, bool> include)
            => new(Acme, [], _lots.Where(item => include(item.Lot)).Select(item => new BookPositionDto(item.Lot.BookPositionId, Acme, Guid.NewGuid(),
                new AccountingBookContextDto(item.Lot.LedgerBookId, "fund-1", Guid.NewGuid(), FundStructureNodeKindDto.Fund, "Fund", "USD", default, "policy", "v1"),
                item.Side, "Active", item.Lot.AcquiredDate)).ToArray(), [], []);

        private CorporateActionSourceProposalDto Source(CorporateActionDto action, Guid? parentId)
            => new(Guid.NewGuid(), Acme, new CorporateActionProviderEventIdentityDto("provider-a", "event-1", "v1", _now), action,
                action.PayloadSchemaVersion, "fingerprint", CorporateActionSourceProposalStates.Observed, 7, parentId, null, null, "ingest", _now, _now);

        private static CorporateActionDto Dividend(Guid id, decimal amount, DateOnly exDate)
            => new(id, Acme, CorporateActionEventTypes.Dividend, exDate, exDate.AddDays(14), amount, "USD", null, null, null, null, null, null, null);
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
