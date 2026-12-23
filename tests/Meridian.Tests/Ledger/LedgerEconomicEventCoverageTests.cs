using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.Tests.Ledger;

/// <summary>
/// Economic-event coverage across the books of one synthetic reporting entity. Every amount and
/// "policy" is a hypothetical test treatment chosen to separate books; none states what GAAP, a
/// statutory framework or a tax code requires.
/// </summary>
public sealed class LedgerEconomicEventCoverageTests
{
    private const string Fund = "synthetic-coverage-fund";
    private static readonly Guid Entity = Guid.Parse("7d4f3c8e-0000-4000-8000-0000000000c1");
    private static readonly DateTimeOffset Trade = new(2026, 6, 10, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset AsOf = new(2026, 6, 30, 23, 59, 59, TimeSpan.Zero);
    private static readonly LedgerAccount Investments = new("Assets:Investments", LedgerAccountType.Asset);
    private static readonly LedgerAccount Cash = new("Assets:Cash", LedgerAccountType.Asset);
    private static readonly LedgerAccount UnrealizedGain = new("Revenue:UnrealizedGain", LedgerAccountType.Revenue);

    // Fixture A — one purchase event, consumed by two books, recorded once with two book postings.
    [Fact]
    public void SharedEvent_IsOneEventWithOnePostingPerBook()
    {
        var primary = Book(AccountingBasisKindDto.Primary);
        var gaap = Book(AccountingBasisKindDto.Gaap);
        var purchase = Guid.NewGuid();

        var result = Evaluate([(primary, [Posting(primary, purchase, 100m)]), (gaap, [Posting(gaap, purchase, 100m)])],
            [primary.LedgerBookId, gaap.LedgerBookId]);

        result.Status.Should().Be(LedgerEconomicEventCoverageStatusDto.Complete);
        var item = result.Events.Should().ContainSingle().Subject;
        item.EventKeyKind.Should().Be(LedgerEconomicEventKeyKindDto.SourceEvent);
        item.EventKey.Should().Be(purchase.ToString("D"));
        item.PostedBookIds.Should().BeEquivalentTo([primary.LedgerBookId, gaap.LedgerBookId]);
        item.Postings.Select(p => p.JournalEntryId).Should().OnlyHaveUniqueItems("each book keeps its own posting identity");
        item.Postings.Select(p => p.AccountingBasis).Should().BeEquivalentTo([AccountingBasisKindDto.Primary, AccountingBasisKindDto.Gaap]);
        result.CompleteEventCount.Should().Be(1);
    }

    // Partial posting failure — the GAAP posting of a two-book set never committed.
    [Fact]
    public void PartiallyCommittedSet_IsIncomplete_AndNamesTheMissingBook()
    {
        var primary = Book(AccountingBasisKindDto.Primary);
        var gaap = Book(AccountingBasisKindDto.Gaap);
        var both = Guid.NewGuid();
        var primaryOnly = Guid.NewGuid();

        var result = Evaluate(
            [(primary, [Posting(primary, both, 100m), Posting(primary, primaryOnly, 40m)]), (gaap, [Posting(gaap, both, 100m)])],
            [primary.LedgerBookId, gaap.LedgerBookId]);

        result.Status.Should().Be(LedgerEconomicEventCoverageStatusDto.Incomplete);
        result.IncompleteEventCount.Should().Be(1);
        var partial = result.Events.Single(e => e.EventKey == primaryOnly.ToString("D"));
        partial.Status.Should().Be(LedgerEconomicEventCoverageStatusDto.Incomplete);
        partial.MissingRequiredBookIds.Should().Equal(gaap.LedgerBookId);
        partial.PostedBookIds.Should().Equal(primary.LedgerBookId);
        result.Events.Single(e => e.EventKey == both.ToString("D")).Status.Should().Be(LedgerEconomicEventCoverageStatusDto.Complete);
    }

    // A basis that never recognizes an event is not "missing" unless the caller says it is required.
    [Fact]
    public void WithoutDeclaredRequirement_NothingIsTreatedAsMissing()
    {
        var primary = Book(AccountingBasisKindDto.Primary);
        var cash = Book(AccountingBasisKindDto.Cash);
        var accrual = Guid.NewGuid();

        var undeclared = Evaluate([(primary, [Posting(primary, accrual, 5m)]), (cash, [])], []);
        var primaryOnlyRequired = Evaluate([(primary, [Posting(primary, accrual, 5m)]), (cash, [])], [primary.LedgerBookId]);

        undeclared.Status.Should().Be(LedgerEconomicEventCoverageStatusDto.NotEvaluated);
        undeclared.RequirementDeclared.Should().BeFalse();
        undeclared.Events.Should().ContainSingle().Which.MissingRequiredBookIds.Should().BeEmpty();
        undeclared.Reason.Should().Contain("not treated as missing");
        primaryOnlyRequired.Status.Should().Be(LedgerEconomicEventCoverageStatusDto.Complete,
            "the Cash book was not declared as required, so its absence is not a coverage failure");
        primaryOnlyRequired.Books.Single(b => b.LedgerBookId == cash.LedgerBookId).Required.Should().BeFalse();
    }

    // Fixture B — measurement differs ($100 vs $110), but coverage compares books, not amounts.
    [Fact]
    public void DifferentMeasurement_DoesNotAffectCoverage()
    {
        var bookA = Book(AccountingBasisKindDto.Primary);
        var bookB = Book(AccountingBasisKindDto.Gaap);
        var purchase = Guid.NewGuid();

        var result = Evaluate([(bookA, [Posting(bookA, purchase, 100m)]), (bookB, [Posting(bookB, purchase, 110m)])],
            [bookA.LedgerBookId, bookB.LedgerBookId]);

        result.Status.Should().Be(LedgerEconomicEventCoverageStatusDto.Complete);
    }

    // Fixture E — postings keep the policy version they were made under after the book is revised.
    [Fact]
    public void PolicyRevision_PostingsStayAttributedToTheVersionTheyWereMadeUnder()
    {
        var gaapV1 = Book(AccountingBasisKindDto.Gaap, "synthetic-v1");
        var earlier = Guid.NewGuid();
        var posting = Posting(gaapV1, earlier, 100m);
        var gaapV2 = gaapV1 with { AccountingPolicyVersion = "synthetic-v2" };
        var later = Guid.NewGuid();
        var laterPosting = Posting(gaapV2, later, 20m);

        var result = Evaluate([(gaapV2, [posting, laterPosting])], [gaapV2.LedgerBookId]);

        result.Books.Single().AccountingPolicyVersion.Should().Be("synthetic-v2");
        result.Events.Single(e => e.EventKey == earlier.ToString("D")).Postings.Single().AccountingPolicyVersion.Should().Be("synthetic-v1");
        result.Events.Single(e => e.EventKey == later.ToString("D")).Postings.Single().AccountingPolicyVersion.Should().Be("synthetic-v2");
    }

    // Multiple currencies — books in different functional currencies are covered, since no amount is compared.
    [Fact]
    public void BooksInDifferentCurrencies_AreCoveredWithoutTranslation()
    {
        var usd = Book(AccountingBasisKindDto.Primary);
        var eur = Book(AccountingBasisKindDto.Statutory) with { BaseCurrency = "eur" };
        var purchase = Guid.NewGuid();

        var result = Evaluate([(usd, [Posting(usd, purchase, 100m)]), (eur, [Posting(eur, purchase, 92m)])],
            [usd.LedgerBookId, eur.LedgerBookId]);

        result.Status.Should().Be(LedgerEconomicEventCoverageStatusDto.Complete);
        result.Books.Select(b => b.BaseCurrency).Should().BeEquivalentTo(["USD", "EUR"]);
    }

    // Execution fills are the identity both books share even though each book stamps its own source event.
    [Fact]
    public void FillPostings_ShareTheFillIdentityAcrossBookScopedSourceEvents()
    {
        var primary = Book(AccountingBasisKindDto.Primary);
        var gaap = Book(AccountingBasisKindDto.Gaap);
        var fill = Guid.NewGuid();

        var result = Evaluate(
            [(primary, [Posting(primary, Guid.NewGuid(), 100m, fill)]), (gaap, [Posting(gaap, Guid.NewGuid(), 100m, fill)])],
            [primary.LedgerBookId, gaap.LedgerBookId]);

        var item = result.Events.Should().ContainSingle().Subject;
        item.EventKeyKind.Should().Be(LedgerEconomicEventKeyKindDto.Fill);
        item.EventKey.Should().Be(fill.ToString("D"));
        item.Postings.Select(p => p.SourceEventId).Should().OnlyHaveUniqueItems();
        result.Status.Should().Be(LedgerEconomicEventCoverageStatusDto.Complete);
    }

    [Fact]
    public void PostingsWithoutEventIdentity_AreCountedAsUnattributed_AndNeverAssignedToAnEvent()
    {
        var primary = Book(AccountingBasisKindDto.Primary);

        var result = Evaluate([(primary, [Posting(primary, null, 7m), Posting(primary, Guid.NewGuid(), 1m)])], []);

        var book = result.Books.Single();
        book.JournalCount.Should().Be(2);
        book.UnattributedJournalCount.Should().Be(1);
        result.Events.Should().ContainSingle();
    }

    [Fact]
    public void PostingsAfterTheCutoff_AreNotCoverage()
    {
        var primary = Book(AccountingBasisKindDto.Primary);
        var gaap = Book(AccountingBasisKindDto.Gaap);
        var purchase = Guid.NewGuid();

        var result = Evaluate(
            [(primary, [Posting(primary, purchase, 100m)]), (gaap, [Posting(gaap, purchase, 100m, at: AsOf.AddDays(1))])],
            [primary.LedgerBookId, gaap.LedgerBookId]);

        result.Status.Should().Be(LedgerEconomicEventCoverageStatusDto.Incomplete);
        result.Books.Single(b => b.LedgerBookId == gaap.LedgerBookId).JournalCount.Should().Be(0);
    }

    // Incorrect book identifiers and books of another entity are refused, not mixed in.
    [Fact]
    public void UnknownRequiredBook_IsRefused()
    {
        var primary = Book(AccountingBasisKindDto.Primary);

        var act = () => Evaluate([(primary, [])], [Guid.NewGuid()]);

        act.Should().Throw<ArgumentException>().WithMessage("*not books of this reporting entity*");
    }

    [Fact]
    public void BookOfAnotherEntity_IsRefused()
    {
        var primary = Book(AccountingBasisKindDto.Primary);
        var other = Book(AccountingBasisKindDto.Gaap) with { FundStructureNodeId = Guid.NewGuid() };

        var act = () => Evaluate([(primary, []), (other, [])], []);

        act.Should().Throw<ArgumentException>().WithMessage("*different reporting entity*consolidation*");
    }

    // Missing basis — a journal read for a book on another basis is a source failure, not coverage.
    [Fact]
    public void JournalOnAnotherBasis_IsASourceFailure()
    {
        var primary = Book(AccountingBasisKindDto.Primary);
        var gaap = Book(AccountingBasisKindDto.Gaap);
        var misfiled = Posting(gaap, Guid.NewGuid(), 10m);

        var act = () => Evaluate([(primary, [misfiled])], []);

        act.Should().Throw<InvalidDataException>().WithMessage("*basis*");
    }

    // A closing entry finalizes one book's own period; it must not look like an event the other book missed.
    [Fact]
    public void ClosingEntries_AreCountedPerBook_AndNeverReportedAsMissingEvents()
    {
        var primary = Book(AccountingBasisKindDto.Primary);
        var gaap = Book(AccountingBasisKindDto.Gaap);
        var purchase = Guid.NewGuid();
        var close = Posting(primary, Guid.NewGuid(), 3m) with { PostingKind = LedgerPostingKindDto.ClosingEntry };

        var result = Evaluate([(primary, [Posting(primary, purchase, 100m), close]), (gaap, [Posting(gaap, purchase, 100m)])],
            [primary.LedgerBookId, gaap.LedgerBookId]);

        result.Status.Should().Be(LedgerEconomicEventCoverageStatusDto.Complete);
        result.Events.Should().ContainSingle();
        var primaryBook = result.Books.Single(b => b.LedgerBookId == primary.LedgerBookId);
        primaryBook.JournalCount.Should().Be(2);
        primaryBook.ClosingEntryJournalCount.Should().Be(1);
    }

    [Fact]
    public void RequiredBookWithNoPostings_IsMissingFromEveryEvent()
    {
        var primary = Book(AccountingBasisKindDto.Primary);
        var tax = Book(AccountingBasisKindDto.Tax);

        var result = Evaluate([(primary, [Posting(primary, Guid.NewGuid(), 10m), Posting(primary, Guid.NewGuid(), 20m)]), (tax, [])],
            [primary.LedgerBookId, tax.LedgerBookId]);

        result.Status.Should().Be(LedgerEconomicEventCoverageStatusDto.Incomplete);
        result.Events.Should().HaveCount(2).And.OnlyContain(e => e.MissingRequiredBookIds.SequenceEqual(new[] { tax.LedgerBookId }));
        result.Books.Single(b => b.LedgerBookId == tax.LedgerBookId).JournalCount.Should().Be(0);
    }

    // Consolidation books hold eliminations; mixing them in would treat consolidation as a basis.
    [Fact]
    public void ConsolidationBook_IsRefused()
    {
        var primary = Book(AccountingBasisKindDto.Primary);
        var consolidation = Book(AccountingBasisKindDto.Primary) with
        {
            AccountingPolicyId = "consolidation-v1",
            AccountingPolicyVersion = "w10-v1"
        };

        LedgerEconomicEventCoverage.IsConsolidationBook(consolidation).Should().BeTrue();
        LedgerEconomicEventCoverage.IsConsolidationBook(primary).Should().BeFalse();
        var act = () => Evaluate([(primary, []), (consolidation, [])], []);
        act.Should().Throw<ArgumentException>().WithMessage("*consolidation book*");
    }

    // A fully reversed posting leaves no effect in its book, so the event is missing there when required.
    [Fact]
    public void ReversedPosting_IsNotCoverage_AndTheReversalIsGroupedWithItsOriginal()
    {
        var primary = Book(AccountingBasisKindDto.Primary);
        var gaap = Book(AccountingBasisKindDto.Gaap);
        var purchase = Guid.NewGuid();
        var gaapOriginal = Posting(gaap, purchase, 100m);
        // The reversal is stamped with its own source event, as a separate posting command would be.
        var gaapReversal = Reversal(gaap, gaapOriginal, Guid.NewGuid());

        var result = Evaluate([(primary, [Posting(primary, purchase, 100m)]), (gaap, [gaapOriginal, gaapReversal])],
            [primary.LedgerBookId, gaap.LedgerBookId]);

        result.Status.Should().Be(LedgerEconomicEventCoverageStatusDto.Incomplete);
        var item = result.Events.Should().ContainSingle("the reversal belongs to the purchase, not to a new event").Subject;
        item.PostedBookIds.Should().Equal(primary.LedgerBookId);
        item.ReversedBookIds.Should().Equal(gaap.LedgerBookId);
        item.MissingRequiredBookIds.Should().Equal(gaap.LedgerBookId);
        item.Postings.Single(p => p.JournalEntryId == gaapOriginal.Entry.JournalEntryId)
            .ReversedByJournalEntryId.Should().Be(gaapReversal.Entry.JournalEntryId);
        item.Postings.Single(p => p.JournalEntryId == gaapReversal.Entry.JournalEntryId)
            .ReversalOfJournalEntryId.Should().Be(gaapOriginal.Entry.JournalEntryId);
        result.Reason.Should().Contain("reversed");
    }

    // Reverse and rebook: the corrected posting restores coverage while the chain stays visible.
    [Fact]
    public void Rebook_AfterReversal_RestoresCoverage()
    {
        var primary = Book(AccountingBasisKindDto.Primary);
        var gaap = Book(AccountingBasisKindDto.Gaap);
        var purchase = Guid.NewGuid();
        var original = Posting(gaap, purchase, 100m);
        var reversal = Reversal(gaap, original, Guid.NewGuid());
        var rebook = Posting(gaap, purchase, 105m, at: Trade.AddDays(2)) with { PostingKind = LedgerPostingKindDto.Adjustment };

        var result = Evaluate([(primary, [Posting(primary, purchase, 100m)]), (gaap, [original, reversal, rebook])],
            [primary.LedgerBookId, gaap.LedgerBookId]);

        result.Status.Should().Be(LedgerEconomicEventCoverageStatusDto.Complete);
        var item = result.Events.Should().ContainSingle().Subject;
        item.PostedBookIds.Should().BeEquivalentTo([primary.LedgerBookId, gaap.LedgerBookId]);
        item.ReversedBookIds.Should().BeEmpty();
        item.Postings.Should().HaveCount(4);
    }

    // A reversal after the cutoff has not happened yet as of the cutoff.
    [Fact]
    public void ReversalAfterTheCutoff_LeavesTheOriginalAsCoverage()
    {
        var gaap = Book(AccountingBasisKindDto.Gaap);
        var original = Posting(gaap, Guid.NewGuid(), 100m);
        var lateReversal = Reversal(gaap, original, Guid.NewGuid(), AsOf.AddDays(1));

        var result = Evaluate([(gaap, [original, lateReversal])], [gaap.LedgerBookId]);

        result.Status.Should().Be(LedgerEconomicEventCoverageStatusDto.Complete);
        result.Events.Single().Postings.Single().ReversedByJournalEntryId.Should().BeNull();
    }

    // A governed correction carries no reversal tag: it retains only its predecessor and the exact
    // inverse lines. It must be read as a reversal, or the required book looks covered when it is not.
    [Fact]
    public void GovernedReversal_WithoutAReversalTag_IsRecognizedFromItsPredecessorAndInverseLines()
    {
        var primary = Book(AccountingBasisKindDto.Primary);
        var gaap = Book(AccountingBasisKindDto.Gaap);
        var purchase = Guid.NewGuid();
        var original = Posting(gaap, purchase, 100m, type: "synthetic.purchase");
        var reversal = Correction(gaap, original, (Cash, 100m), (Investments, -100m));
        reversal.Entry.Metadata.Tags.Should().BeNull();

        var result = Evaluate([(primary, [Posting(primary, purchase, 100m, type: "synthetic.purchase")]), (gaap, [original, reversal])],
            [primary.LedgerBookId, gaap.LedgerBookId]);

        result.Status.Should().Be(LedgerEconomicEventCoverageStatusDto.Incomplete);
        var item = result.Events.Should().ContainSingle("the reversal is not an event of its own").Subject;
        item.MissingRequiredBookIds.Should().Equal(gaap.LedgerBookId);
        item.ReversedBookIds.Should().Equal(gaap.LedgerBookId);
        item.EventType.Should().Be("synthetic.purchase");
    }

    // A rebook also names its predecessor, but it changes the amount instead of cancelling it.
    [Fact]
    public void Rebook_NamingItsPredecessor_StaysCoverageAndIsNotASecondEvent()
    {
        var primary = Book(AccountingBasisKindDto.Primary);
        var gaap = Book(AccountingBasisKindDto.Gaap);
        var purchase = Guid.NewGuid();
        var original = Posting(gaap, purchase, 100m);
        // 100 taken back and 105 posted, in one journal.
        var rebook = Correction(gaap, original, (Cash, 100m), (Investments, -100m), (Investments, 105m), (Cash, -105m));

        var result = Evaluate([(primary, [Posting(primary, purchase, 100m)]), (gaap, [original, rebook])],
            [primary.LedgerBookId, gaap.LedgerBookId]);

        result.Status.Should().Be(LedgerEconomicEventCoverageStatusDto.Complete);
        result.Events.Should().ContainSingle("the primary book is not missing the GAAP book's correction")
            .Which.ReversedBookIds.Should().BeEmpty();
    }

    [Fact]
    public void ReversingAReversal_ReinstatesTheOriginal()
    {
        var gaap = Book(AccountingBasisKindDto.Gaap);
        var original = Posting(gaap, Guid.NewGuid(), 100m);
        var reversal = Correction(gaap, original, (Cash, 100m), (Investments, -100m));
        var reinstated = Correction(gaap, reversal, (Investments, 100m), (Cash, -100m));

        var result = Evaluate([(gaap, [original, reversal, reinstated])], [gaap.LedgerBookId]);

        result.Status.Should().Be(LedgerEconomicEventCoverageStatusDto.Complete);
        var postings = result.Events.Should().ContainSingle().Subject.Postings;
        postings.Single(p => p.JournalEntryId == original.Entry.JournalEntryId).ReversedByJournalEntryId.Should().BeNull();
        postings.Single(p => p.JournalEntryId == reversal.Entry.JournalEntryId).ReversedByJournalEntryId
            .Should().Be(reinstated.Entry.JournalEntryId);
    }

    // An adjustment that states an event type its predecessor did not is an event of its own.
    [Fact]
    public void LinkedAdjustmentWithItsOwnEventType_IsItsOwnEvent()
    {
        var gaap = Book(AccountingBasisKindDto.Gaap);
        var original = Posting(gaap, Guid.NewGuid(), 100m, type: "synthetic.purchase");
        var impairment = Posting(gaap, Guid.NewGuid(), 20m, type: "synthetic.impairment") with
        {
            PostingKind = LedgerPostingKindDto.Adjustment,
            SourceJournalEntryId = original.Entry.JournalEntryId
        };

        Evaluate([(gaap, [original, impairment])], []).Events.Select(e => e.EventType)
            .Should().BeEquivalentTo(["synthetic.purchase", "synthetic.impairment"]);
    }

    // Reopening a book reverses its closing entry as an adjustment; that is still period close.
    [Fact]
    public void ReversedClosingEntry_IsCountedAsPeriodClose_NotAsAnEvent()
    {
        var gaap = Book(AccountingBasisKindDto.Gaap);
        var closing = Posting(gaap, Guid.NewGuid(), 100m) with { PostingKind = LedgerPostingKindDto.ClosingEntry };
        var reopen = Correction(gaap, closing, (Cash, 100m), (Investments, -100m));

        var result = Evaluate([(gaap, [closing, reopen])], []);

        result.Events.Should().BeEmpty();
        result.Books.Single().ClosingEntryJournalCount.Should().Be(2);
        result.Books.Single().UnattributedJournalCount.Should().Be(0);
    }

    [Fact]
    public void CorrectionsThatNameEachOther_AreASourceDefect()
    {
        var gaap = Book(AccountingBasisKindDto.Gaap);
        var original = Posting(gaap, Guid.NewGuid(), 100m);
        var reversal = Correction(gaap, original, (Cash, 100m), (Investments, -100m));
        var looped = original with { PostingKind = LedgerPostingKindDto.Adjustment, SourceJournalEntryId = reversal.Entry.JournalEntryId };

        var act = () => Evaluate([(gaap, [looped, reversal])], []);

        act.Should().Throw<InvalidDataException>().WithMessage("*cycle*");
    }

    // A capital call's investors share one fund event. Matching on it would show a book that posted only
    // one investor as covered, so manual journals are not merged by it.
    [Fact]
    public void ManualJournalsSharingAFundEvent_AreNotMergedIntoOneCoveredEvent()
    {
        var primary = Book(AccountingBasisKindDto.Primary);
        var gaap = Book(AccountingBasisKindDto.Gaap);
        LedgerJournalEntryRecord Manual(LedgerBookRecord book, string investor)
        {
            var posting = Posting(book, null, 100m);
            var entry = new JournalEntry(posting.Entry.JournalEntryId, posting.Entry.Timestamp, posting.Entry.Description,
                posting.Entry.Lines, new JournalEntryMetadata(FundEventId: "capital-call-7", InvestorId: investor));
            return posting with { Entry = entry, SourceEventId = entry.JournalEntryId };
        }

        var result = Evaluate([(primary, [Manual(primary, "investor-a"), Manual(primary, "investor-b")]), (gaap, [Manual(gaap, "investor-a")])],
            [primary.LedgerBookId, gaap.LedgerBookId]);

        result.Status.Should().Be(LedgerEconomicEventCoverageStatusDto.Incomplete, "investor B is missing from the GAAP book");
    }

    // Two reviewed corrections can each cancel one journal. That is this book's problem to show, not a
    // reason to make every book of the entity unreadable at close.
    [Fact]
    public void SecondUntaggedReversal_LeavesTheEventMissing_WithoutFailingTheOtherBooks()
    {
        var primary = Book(AccountingBasisKindDto.Primary);
        var gaap = Book(AccountingBasisKindDto.Gaap);
        var purchase = Guid.NewGuid();
        var original = Posting(gaap, purchase, 100m);

        var result = Evaluate([(primary, [Posting(primary, purchase, 100m)]),
            (gaap, [original, Correction(gaap, original, (Cash, 100m), (Investments, -100m)), Correction(gaap, original, (Cash, 100m), (Investments, -100m))])],
            [primary.LedgerBookId, gaap.LedgerBookId]);

        var item = result.Events.Should().ContainSingle().Subject;
        item.MissingRequiredBookIds.Should().Equal(gaap.LedgerBookId);
        item.PostedBookIds.Should().Equal(primary.LedgerBookId);
    }

    [Fact]
    public void ReversalOfAJournalOutsideThePopulation_IsUnattributed()
    {
        var gaap = Book(AccountingBasisKindDto.Gaap);
        var elsewhere = Posting(Book(AccountingBasisKindDto.Gaap), Guid.NewGuid(), 10m);

        var result = Evaluate([(gaap, [Reversal(gaap, elsewhere, Guid.NewGuid())])], []);

        result.Events.Should().BeEmpty();
        result.Books.Single().UnattributedJournalCount.Should().Be(1);
    }

    [Fact]
    public void TwoReversalsOfOneJournal_AreASourceDefect()
    {
        var gaap = Book(AccountingBasisKindDto.Gaap);
        var original = Posting(gaap, Guid.NewGuid(), 10m);

        var act = () => Evaluate([(gaap, [original, Reversal(gaap, original, Guid.NewGuid()), Reversal(gaap, original, Guid.NewGuid())])], []);

        act.Should().Throw<InvalidDataException>().WithMessage("*reversed by both*");
    }

    // Declared requirements: the books' own declarations decide who must post each event type.
    [Fact]
    public void PolicyRequirement_DeclaredBooksMustPost_AndOthersAreNotMissing()
    {
        var primary = Book(AccountingBasisKindDto.Primary);
        var gaap = Book(AccountingBasisKindDto.Gaap);
        var cash = Book(AccountingBasisKindDto.Cash);
        var tax = Book(AccountingBasisKindDto.Tax);
        var accrual = Guid.NewGuid();
        var requirements = Requirements(
            (primary, ["synthetic.accrual", "synthetic.trade"]),
            (gaap, ["synthetic.accrual"]),
            (cash, ["synthetic.trade"]));

        var result = LedgerEconomicEventCoverage.Evaluate(Fund, Entity,
            [(primary, [Posting(primary, accrual, 5m, type: "synthetic.accrual")]), (gaap, []), (cash, []), (tax, [])],
            [], AsOf, policyRequirements: requirements);

        result.RequirementSource.Should().Be(LedgerEconomicEventRequirementSourceDto.Policy);
        result.Status.Should().Be(LedgerEconomicEventCoverageStatusDto.Incomplete);
        var item = result.Events.Single();
        item.EventType.Should().Be("synthetic.accrual");
        item.AccountingDate.Should().Be(DateOnly.FromDateTime(Trade.UtcDateTime));
        item.MissingRequiredBookIds.Should().Equal(gaap.LedgerBookId);
        item.UndeclaredBookIds.Should().Equal(tax.LedgerBookId);
        item.MissingRequiredBookIds.Should().NotContain(cash.LedgerBookId, "the Cash book does not declare accruals");
    }

    [Fact]
    public void PolicyRequirement_EventWithoutARetainedType_IsNotEvaluated()
    {
        var primary = Book(AccountingBasisKindDto.Primary);
        var requirements = Requirements((primary, ["synthetic.trade"]));

        var result = LedgerEconomicEventCoverage.Evaluate(Fund, Entity, [(primary, [Posting(primary, Guid.NewGuid(), 5m)])],
            [], AsOf, policyRequirements: requirements);

        result.Status.Should().Be(LedgerEconomicEventCoverageStatusDto.NotEvaluated);
        result.Events.Single().NotEvaluatedReason.Should().Contain("No source event type");
    }

    [Fact]
    public void PolicyRequirement_ConflictingRetainedTypes_AreNotEvaluated()
    {
        var primary = Book(AccountingBasisKindDto.Primary);
        var gaap = Book(AccountingBasisKindDto.Gaap);
        var shared = Guid.NewGuid();
        var requirements = Requirements((primary, ["a.type", "b.type"]), (gaap, ["a.type", "b.type"]));

        var result = LedgerEconomicEventCoverage.Evaluate(Fund, Entity,
            [(primary, [Posting(primary, shared, 5m, type: "a.type")]), (gaap, [Posting(gaap, shared, 5m, type: "b.type")])],
            [], AsOf, policyRequirements: requirements);

        result.Events.Single().NotEvaluatedReason.Should().Contain("conflicting");
        result.Status.Should().Be(LedgerEconomicEventCoverageStatusDto.NotEvaluated);
    }

    // A revised policy with a different declaration changes the requirement only from its effective date.
    [Fact]
    public void PolicyRequirement_FollowsThePolicyInForceOnTheEventDate()
    {
        var primary = Book(AccountingBasisKindDto.Primary);
        var gaapV2 = Book(AccountingBasisKindDto.Gaap) with { AccountingPolicyVersion = "v2" };
        var july = new DateTimeOffset(2026, 7, 10, 0, 0, 0, TimeSpan.Zero);
        var juneEvent = Guid.NewGuid();
        var julyEvent = Guid.NewGuid();
        var requirements = new LedgerEventRecognitionRequirements(
        [
            (primary.LedgerBookId, [], [Declaration(primary, "v1", "synthetic.fee")]),
            (gaapV2.LedgerBookId,
                [Revision(gaapV2, 2, "v2", "v1", new DateOnly(2026, 7, 1))],
                [Declaration(gaapV2, "v1", "synthetic.fee"), Declaration(gaapV2, "v2")])
        ]);

        var result = LedgerEconomicEventCoverage.Evaluate(Fund, Entity,
            [(primary, [Posting(primary, juneEvent, 3m, type: "synthetic.fee"), Posting(primary, julyEvent, 4m, at: july, type: "synthetic.fee")]),
             (gaapV2, [])],
            [], july.AddDays(1), policyRequirements: requirements);

        result.Events.Single(e => e.EventKey == juneEvent.ToString("D")).MissingRequiredBookIds.Should().Equal(gaapV2.LedgerBookId);
        result.Events.Single(e => e.EventKey == julyEvent.ToString("D")).Status.Should().Be(LedgerEconomicEventCoverageStatusDto.Complete,
            "under v2 the GAAP book no longer recognizes the fee, so only the Primary book is required");
    }

    // Policy-derived requirements are not hashed as book flags, so the missing book must be.
    [Fact]
    public void PolicyRequirement_ResultsDifferingOnlyInTheMissingBook_HaveDifferentHashes()
    {
        var a = Book(AccountingBasisKindDto.Primary);
        var b = Book(AccountingBasisKindDto.Gaap);
        var c = Book(AccountingBasisKindDto.Tax);
        var purchase = Guid.NewGuid();
        (LedgerBookRecord, IReadOnlyList<LedgerJournalEntryRecord>)[] population =
            [(a, [Posting(a, purchase, 10m, type: "synthetic.trade")]), (b, []), (c, [])];

        var missingB = LedgerEconomicEventCoverage.Evaluate(Fund, Entity, population, [], AsOf,
            policyRequirements: Requirements((a, ["synthetic.trade"]), (b, ["synthetic.trade"]), (c, [])));
        var missingC = LedgerEconomicEventCoverage.Evaluate(Fund, Entity, population, [], AsOf,
            policyRequirements: Requirements((a, ["synthetic.trade"]), (b, []), (c, ["synthetic.trade"])));

        missingB.Events.Single().MissingRequiredBookIds.Should().Equal(b.LedgerBookId);
        missingC.Events.Single().MissingRequiredBookIds.Should().Equal(c.LedgerBookId);
        missingB.ContentHash.Should().NotBe(missingC.ContentHash);
    }

    [Fact]
    public void CallerAndPolicyRequirements_CannotBeCombined()
    {
        var primary = Book(AccountingBasisKindDto.Primary);

        var act = () => LedgerEconomicEventCoverage.Evaluate(Fund, Entity, [(primary, [])], [primary.LedgerBookId], AsOf,
            policyRequirements: Requirements((primary, [])));

        act.Should().Throw<ArgumentException>().WithMessage("*either from the caller or from the books' declarations*");
    }

    private static LedgerEventRecognitionRequirements Requirements(params (LedgerBookRecord Book, string[] Types)[] books)
        => new(books.Select(pair => (pair.Book.LedgerBookId, (IReadOnlyList<LedgerBookIdentityRevisionRecord>)[],
            (IReadOnlyList<LedgerBookEventRecognitionDeclarationRecord>)[Declaration(pair.Book, pair.Book.AccountingPolicyVersion, pair.Types)])));

    private static LedgerBookEventRecognitionDeclarationRecord Declaration(LedgerBookRecord book, string version, params string[] types)
        => new(book.LedgerBookId, book.AccountingPolicyId, version, types, "synthetic-controller", "Synthetic declaration", Trade);

    private static LedgerBookIdentityRevisionRecord Revision(LedgerBookRecord book, int no, string version, string prior, DateOnly effective)
        => new(book.LedgerBookId, no, LedgerBookIdentityChangeKind.PolicyRevised, Fund, Entity, FundStructureNodeKindDto.Entity, "USD",
            book.AccountingBasis, book.AccountingPolicyId, version, book.AccountingPolicyId, prior, 1, Trade)
        {
            EffectiveFrom = effective,
            RevisedBy = "synthetic-controller",
            Reason = "Synthetic methodology change"
        };

    [Fact]
    public void SameRetainedPopulation_ReproducesTheSameContentHash()
    {
        var primary = Book(AccountingBasisKindDto.Primary);
        var gaap = Book(AccountingBasisKindDto.Gaap);
        var purchase = Guid.NewGuid();
        (LedgerBookRecord, IReadOnlyList<LedgerJournalEntryRecord>)[] population =
            [(primary, [Posting(primary, purchase, 100m)]), (gaap, [Posting(gaap, purchase, 100m)])];

        var first = Evaluate(population, [primary.LedgerBookId, gaap.LedgerBookId]);
        var reordered = Evaluate([population[1], population[0]], [gaap.LedgerBookId, primary.LedgerBookId]);
        var undeclared = Evaluate(population, []);

        reordered.ContentHash.Should().Be(first.ContentHash);
        undeclared.ContentHash.Should().NotBe(first.ContentHash, "the declared requirement is part of the result");
        first.Methodology.Should().Be(LedgerEconomicEventCoverageDto.MethodologyVersion);
    }

    private static LedgerEconomicEventCoverageDto Evaluate(
        (LedgerBookRecord Book, IReadOnlyList<LedgerJournalEntryRecord> Records)[] books, Guid[] required)
        => LedgerEconomicEventCoverage.Evaluate(Fund, Entity, books, required, AsOf);

    private static LedgerBookRecord Book(AccountingBasisKindDto basis, string policyVersion = "v1")
        => new(Guid.NewGuid(), Fund, Entity, FundStructureNodeKindDto.Entity, $"Synthetic {basis} book", "USD",
            Trade.AddMonths(-1), Trade.AddMonths(-1), AccountingBasis: basis, AccountingPolicyId: "synthetic-policy",
            AccountingPolicyVersion: policyVersion);

    /// <summary>A reversal built by the ledger's own reversal factory, stamped with its own source event.</summary>
    private static LedgerJournalEntryRecord Reversal(LedgerBookRecord book, LedgerJournalEntryRecord original, Guid sourceEvent,
        DateTimeOffset? at = null)
    {
        var entry = LedgerJournalReversal.Reverse(original.Entry, Guid.NewGuid(), at ?? Trade.AddDays(1), "synthetic correction");
        return new LedgerJournalEntryRecord(entry, book.LedgerBookId, Guid.NewGuid(), Guid.NewGuid(), null, 2, entry.Timestamp,
            book.AccountingBasis, book.AccountingPolicyId, book.AccountingPolicyVersion, SourceEventId: sourceEvent,
            SourceJournalEntryId: original.Entry.JournalEntryId, PostingKind: LedgerPostingKindDto.Adjustment);
    }

    /// <summary>
    /// A correction as the governed workbench retains it: no reversal tag, its own id as source event,
    /// and only the predecessor link and the lines to say what it did. Positive amounts are debits.
    /// </summary>
    private static LedgerJournalEntryRecord Correction(LedgerBookRecord book, LedgerJournalEntryRecord corrects,
        params (LedgerAccount Account, decimal Amount)[] lines)
    {
        var id = Guid.NewGuid();
        var when = corrects.Entry.Timestamp.AddDays(1);
        const string description = "Synthetic governed correction";
        var journal = new JournalEntry(id, when, description,
            lines.Select(line => new LedgerEntry(Guid.NewGuid(), id, when, line.Account, Math.Max(line.Amount, 0m),
                Math.Max(-line.Amount, 0m), description)).ToArray(), new JournalEntryMetadata());
        return new LedgerJournalEntryRecord(journal, book.LedgerBookId, Guid.NewGuid(), Guid.NewGuid(), null, 2, when,
            book.AccountingBasis, book.AccountingPolicyId, book.AccountingPolicyVersion, SourceEventId: id,
            SourceJournalEntryId: corrects.Entry.JournalEntryId, PostingKind: LedgerPostingKindDto.Adjustment);
    }

    private static LedgerJournalEntryRecord Posting(LedgerBookRecord book, Guid? sourceEvent, decimal amount,
        Guid? fill = null, DateTimeOffset? at = null, string? type = null)
    {
        var id = Guid.NewGuid();
        var when = at ?? Trade;
        const string description = "Synthetic coverage posting";
        var journal = new JournalEntry(id, when, description,
            [new LedgerEntry(Guid.NewGuid(), id, when, Investments, amount, 0m, description),
             new LedgerEntry(Guid.NewGuid(), id, when, amount > 100m ? UnrealizedGain : Cash, 0m, amount, description)],
            new JournalEntryMetadata(FillId: fill, Tags: type is null
                ? null
                : new Dictionary<string, string> { [LedgerEconomicEventCoverage.SourceEventTypeTag] = type }));
        return new LedgerJournalEntryRecord(journal, book.LedgerBookId, Guid.NewGuid(), Guid.NewGuid(), null, 1, when,
            book.AccountingBasis, book.AccountingPolicyId, book.AccountingPolicyVersion, SourceEventId: sourceEvent);
    }
}
