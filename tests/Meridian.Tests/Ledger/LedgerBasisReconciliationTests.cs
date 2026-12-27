using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.Tests.Ledger;

/// <summary>
/// Cross-book reconciliation fixtures. Every amount is synthetic: the "policies" below are
/// hypothetical test treatments chosen to separate two books, not statements of what GAAP, a
/// statutory framework or a tax code requires.
/// </summary>
public sealed class LedgerBasisReconciliationTests
{
    private static readonly DateTimeOffset Trade = new(2026, 6, 10, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Mark = new(2026, 6, 30, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset AsOf = new(2026, 6, 30, 23, 59, 59, TimeSpan.Zero);
    private static readonly Guid Entity = Guid.Parse("7d4f3c8e-0000-4000-8000-000000000001");

    private static readonly LedgerAccount Investments = new("Assets:Investments", LedgerAccountType.Asset);
    private static readonly LedgerAccount Cash = new("Assets:Cash", LedgerAccountType.Asset);
    private static readonly LedgerAccount InterestReceivable = new("Assets:InterestReceivable", LedgerAccountType.Asset);
    private static readonly LedgerAccount UnrealizedGain = new("Revenue:UnrealizedGain", LedgerAccountType.Revenue);
    private static readonly LedgerAccount InterestIncome = new("Revenue:InterestIncome", LedgerAccountType.Revenue);
    private static readonly LedgerAccount RetainedEarnings = new("Equity:RetainedEarnings", LedgerAccountType.Equity);
    private static readonly LedgerAccount Fees = new("Expenses:Fees", LedgerAccountType.Expense);
    private static readonly LedgerAccount OtherIncome = new("Revenue:Other", LedgerAccountType.Revenue);

    // Fixture A — one retained purchase event consumed by two independently configured books.
    [Fact]
    public void SharedEconomicEvent_IsConsumedOncePerBookWithoutADuplicateOriginalEvent()
    {
        var primary = Book(AccountingBasisKindDto.Primary);
        var gaap = Book(AccountingBasisKindDto.Gaap);
        var purchase = Guid.NewGuid();
        var primaryPosting = Posting(primary, Trade, purchase, (Investments, 100m), (Cash, -100m));
        var gaapPosting = Posting(gaap, Trade, purchase, (Investments, 100m), (Cash, -100m));

        var result = LedgerBasisReconciliation.Reconcile(primary, [primaryPosting], gaap, [gaapPosting], AsOf);

        var lineage = result.EconomicEvents.Should().ContainSingle().Subject;
        lineage.EventKeyKind.Should().Be(LedgerEconomicEventKeyKindDto.SourceEvent);
        lineage.EventKey.Should().Be(purchase.ToString("D"));
        lineage.PostedInPrimary.Should().BeTrue();
        lineage.PostedInComparison.Should().BeTrue();
        lineage.Postings.Select(p => p.LedgerBookId).Should().BeEquivalentTo([primary.LedgerBookId, gaap.LedgerBookId]);
        lineage.Postings.Select(p => p.JournalEntryId).Should().OnlyHaveUniqueItems("each book keeps its own posting identity");
        result.Status.Should().Be(LedgerBasisReconciliationStatusDto.Explained);
        result.AccountsWithDifference.Should().Be(0);
    }

    // Fixture B — Book A keeps the investment at 100; Book B measures it at 110.
    [Fact]
    public void DistinctMeasurementBases_StayScopedToTheirBooksAndDifferByTen()
    {
        var bookA = Book(AccountingBasisKindDto.Primary);
        var bookB = Book(AccountingBasisKindDto.Gaap);
        var purchase = Guid.NewGuid();
        var remeasurement = Guid.NewGuid();
        var aRecords = new[] { Posting(bookA, Trade, purchase, (Investments, 100m), (Cash, -100m)) };
        var bRecords = new[]
        {
            Posting(bookB, Trade, purchase, (Investments, 100m), (Cash, -100m)),
            Posting(bookB, Mark, remeasurement, (Investments, 10m), (UnrealizedGain, -10m))
        };

        var result = LedgerBasisReconciliation.Reconcile(bookA, aRecords, bookB, bRecords, AsOf);

        var investments = Line(result, Investments);
        investments.PrimaryBalance.Should().Be(100m);
        investments.ComparisonBalance.Should().Be(110m);
        investments.Difference.Should().Be(10m);
        investments.UnexplainedResidual.Should().Be(0m);
        var attribution = investments.Attributions.Should().ContainSingle().Subject;
        attribution.Kind.Should().Be(LedgerBasisDifferenceKindDto.RecognitionOrTiming);
        attribution.EventKey.Should().Be(remeasurement.ToString("D"));
        attribution.ComparisonJournalEntryIds.Should().Equal(bRecords[1].Entry.JournalEntryId);
        attribution.PrimaryJournalEntryIds.Should().BeEmpty();
        Line(result, UnrealizedGain).PostedInPrimary.Should().BeFalse("Book A never recognized the remeasurement");
        result.Primary.JournalCount.Should().Be(1);
        result.Comparison.JournalCount.Should().Be(2);
    }

    // Fixture E — postings made under policy v1 stay attributed to v1 after the book moves to v2.
    [Fact]
    public void PolicyRevision_KeepsEarlierPostingsAttributedToTheVersionThatProducedThem()
    {
        var primary = Book(AccountingBasisKindDto.Primary);
        var gaapV1 = Book(AccountingBasisKindDto.Gaap, policyVersion: "synthetic-fv-v1");
        var purchase = Guid.NewGuid();
        var primaryRecords = new[] { Posting(primary, Trade, purchase, (Investments, 100m), (Cash, -100m)) };
        var gaapRecords = new[] { Posting(gaapV1, Trade, purchase, (Investments, 100m), (Cash, -100m)) };
        var beforeRevision = LedgerBasisReconciliation.Reconcile(primary, primaryRecords, gaapV1, gaapRecords, AsOf);

        var gaapV2 = gaapV1 with { AccountingPolicyVersion = "synthetic-fv-v2", UpdatedAt = gaapV1.UpdatedAt.AddDays(1) };
        var afterRevision = LedgerBasisReconciliation.Reconcile(primary, primaryRecords, gaapV2, gaapRecords, AsOf);

        afterRevision.Comparison.AccountingPolicyVersion.Should().Be("synthetic-fv-v2");
        afterRevision.Comparison.PostedPolicies.Should().ContainSingle()
            .Which.Should().Be(new LedgerBasisPolicyAttributionDto("synthetic-policy", "synthetic-fv-v1", 1));
        afterRevision.EconomicEvents.Single().Postings
            .Single(p => p.LedgerBookId == gaapV1.LedgerBookId).AccountingPolicyVersion.Should().Be("synthetic-fv-v1");
        afterRevision.Lines.Should().BeEquivalentTo(beforeRevision.Lines, "a policy revision does not restate retained postings");
        afterRevision.ContentHash.Should().NotBe(beforeRevision.ContentHash, "the retained result records which book policy was current");
        LedgerBasisReconciliation.Reconcile(primary, primaryRecords, gaapV1, gaapRecords, AsOf).ContentHash
            .Should().Be(beforeRevision.ContentHash, "a retained result is reproducible from the same source population");
    }

    // Fixture F — a known difference is explained by category and the unattributed residual is preserved.
    [Fact]
    public void CrossBasisBridge_ExplainsKnownDifferencesAndPreservesTheUnexplainedResidual()
    {
        var bookA = Book(AccountingBasisKindDto.Primary);
        var bookB = Book(AccountingBasisKindDto.Gaap);
        var purchase = Guid.NewGuid();
        var valuation = Guid.NewGuid();
        var accrual = Guid.NewGuid();
        var aRecords = new[]
        {
            Posting(bookA, Trade, purchase, (Investments, 100m), (Cash, -100m)),
            // Hypothetical policy A: accrete 2 into the carrying value through interest income.
            Posting(bookA, Mark, valuation, (Investments, 2m), (InterestIncome, -2m)),
            // Only book A accrues this coupon by the cutoff.
            Posting(bookA, Mark, accrual, (InterestReceivable, 3m), (InterestIncome, -3m))
        };
        var bRecords = new[]
        {
            Posting(bookB, Trade, purchase, (Investments, 100m), (Cash, -100m)),
            // Hypothetical policy B: remeasure the same holding by 10 through unrealized gain.
            Posting(bookB, Mark, valuation, (Investments, 10m), (UnrealizedGain, -10m)),
            // A manual adjustment that retained no economic-event identity.
            Posting(bookB, Mark, null, (Investments, 1m), (OtherIncome, -1m))
        };

        var result = LedgerBasisReconciliation.Reconcile(bookA, aRecords, bookB, bRecords, AsOf);

        result.Status.Should().Be(LedgerBasisReconciliationStatusDto.UnexplainedResidual);
        var investments = Line(result, Investments);
        investments.PrimaryBalance.Should().Be(102m);
        investments.ComparisonBalance.Should().Be(111m);
        investments.Difference.Should().Be(9m);
        investments.Explained.Should().Be(8m);
        investments.UnexplainedResidual.Should().Be(1m, "the residual is preserved, never forced to zero");
        investments.Attributions.Should().BeEquivalentTo(
            [
                new { Kind = LedgerBasisDifferenceKindDto.Measurement, EventKey = valuation.ToString("D"), PrimaryAmount = 2m, ComparisonAmount = 10m, Difference = 8m },
                new { Kind = LedgerBasisDifferenceKindDto.Unattributed, EventKey = (string?)null, PrimaryAmount = 0m, ComparisonAmount = 1m, Difference = 1m }
            ],
            options => options.ExcludingMissingMembers());

        var interest = Line(result, InterestIncome);
        interest.Difference.Should().Be(-5m);
        interest.Attributions.Should().BeEquivalentTo(
            [
                new { Kind = LedgerBasisDifferenceKindDto.Classification, EventKey = valuation.ToString("D"), Difference = -2m },
                new { Kind = LedgerBasisDifferenceKindDto.RecognitionOrTiming, EventKey = accrual.ToString("D"), Difference = -3m }
            ],
            options => options.ExcludingMissingMembers());
        interest.UnexplainedResidual.Should().Be(0m);

        Line(result, UnrealizedGain).Attributions.Single().Kind.Should().Be(LedgerBasisDifferenceKindDto.Classification);
        Line(result, InterestReceivable).Attributions.Single().Kind.Should().Be(LedgerBasisDifferenceKindDto.RecognitionOrTiming);
        Line(result, Cash).Difference.Should().Be(0m);
        result.Lines.Should().OnlyContain(line => line.Difference == line.Explained + line.UnexplainedResidual);
        result.AccountsWithUnexplainedResidual.Should().Be(2, "the unattributed adjustment touches two accounts");
    }

    [Fact]
    public void FillPostings_ShareTheFillAsEconomicIdentityEvenWhenEachBookStampsItsOwnSourceEvent()
    {
        var primary = Book(AccountingBasisKindDto.Primary);
        var gaap = Book(AccountingBasisKindDto.Gaap);
        var fill = Guid.NewGuid();
        var primaryPosting = Posting(primary, Trade, Guid.NewGuid(), fill, (Investments, 100m), (Cash, -100m));
        var gaapPosting = Posting(gaap, Trade, Guid.NewGuid(), fill, (Investments, 100m), (Cash, -100m));

        var result = LedgerBasisReconciliation.Reconcile(primary, [primaryPosting], gaap, [gaapPosting], AsOf);

        var lineage = result.EconomicEvents.Should().ContainSingle().Subject;
        lineage.EventKeyKind.Should().Be(LedgerEconomicEventKeyKindDto.Fill);
        lineage.EventKey.Should().Be(fill.ToString("D"));
        lineage.Postings.Select(p => p.SourceEventId).Should().OnlyHaveUniqueItems("book-scoped source events stay distinct");
    }

    [Fact]
    public void PostingsAfterTheCutoff_AreExcludedFromBothBooks()
    {
        var primary = Book(AccountingBasisKindDto.Primary);
        var cash = Book(AccountingBasisKindDto.Cash);
        var later = Posting(cash, AsOf.AddDays(1), Guid.NewGuid(), (Investments, 5m), (Cash, -5m));

        var result = LedgerBasisReconciliation.Reconcile(primary, [], cash, [later], AsOf);

        result.Lines.Should().BeEmpty();
        result.Comparison.JournalCount.Should().Be(0);
    }

    [Fact]
    public void BooksOfDifferentEntities_AreIncompatibleBecauseThatIsConsolidation()
    {
        var primary = Book(AccountingBasisKindDto.Primary);
        var other = Book(AccountingBasisKindDto.Gaap) with { FundStructureNodeId = Guid.NewGuid() };
        var posting = Posting(primary, Trade, Guid.NewGuid(), (Investments, 100m), (Cash, -100m));

        var result = LedgerBasisReconciliation.Reconcile(primary, [posting], other, [], AsOf);

        result.Status.Should().Be(LedgerBasisReconciliationStatusDto.Incompatible);
        result.Reason.Should().Contain("consolidation");
        result.Lines.Should().BeEmpty();
        result.ContentHash.Should().BeNull();
    }

    [Fact]
    public void BooksInDifferentFunctionalCurrencies_AreIncompatibleRatherThanTranslated()
    {
        var usd = Book(AccountingBasisKindDto.Primary);
        var eur = Book(AccountingBasisKindDto.Statutory) with { BaseCurrency = "EUR" };

        var result = LedgerBasisReconciliation.Reconcile(usd, [], eur, [], AsOf);

        result.Status.Should().Be(LedgerBasisReconciliationStatusDto.Incompatible);
        result.Reason.Should().Contain("No currency translation");
        result.FunctionalCurrency.Should().BeNull();
    }

    [Fact]
    public void PostingWhoseBasisDiffersFromItsBook_FailsClosed()
    {
        var primary = Book(AccountingBasisKindDto.Primary);
        var tax = Book(AccountingBasisKindDto.Tax);
        var misfiled = Posting(primary, Trade, Guid.NewGuid(), (Investments, 100m), (Cash, -100m));

        var act = () => LedgerBasisReconciliation.Reconcile(primary, [], tax, [misfiled], AsOf);

        act.Should().Throw<InvalidDataException>().WithMessage("*basis 'Primary'*basis 'Tax'*");
    }

    [Fact]
    public void LineStatedInAnotherFunctionalCurrency_FailsClosed()
    {
        var primary = Book(AccountingBasisKindDto.Primary);
        var gaap = Book(AccountingBasisKindDto.Gaap);
        var id = Guid.NewGuid();
        var eur = new LedgerEntryCurrency("EUR", "EUR", 100m, 0m, 1m);
        var journal = new JournalEntry(id, Trade, "Synthetic EUR line",
            [new(Guid.NewGuid(), id, Trade, Investments, 100m, 0m, "Synthetic EUR line", currency: eur),
             new(Guid.NewGuid(), id, Trade, Cash, 0m, 100m, "Synthetic EUR line", currency: new LedgerEntryCurrency("EUR", "EUR", 0m, 100m, 1m))]);
        var record = new LedgerJournalEntryRecord(journal, gaap.LedgerBookId, Guid.NewGuid(), null, null, 1, Trade,
            AccountingBasisKindDto.Gaap, "synthetic-policy", "v1", SourceEventId: Guid.NewGuid());

        var act = () => LedgerBasisReconciliation.Reconcile(primary, [], gaap, [record], AsOf);

        act.Should().Throw<InvalidDataException>().WithMessage("*'EUR'*'USD'*");
    }

    [Fact]
    public void SameBook_IsRejected()
    {
        var primary = Book(AccountingBasisKindDto.Primary);

        var act = () => LedgerBasisReconciliation.Reconcile(primary, [], primary, [], AsOf);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void JournalReadTwiceForOneBook_FailsClosedInsteadOfDoubleCounting()
    {
        var primary = Book(AccountingBasisKindDto.Primary);
        var gaap = Book(AccountingBasisKindDto.Gaap);
        var posting = Posting(gaap, Trade, Guid.NewGuid(), (Investments, 100m), (Cash, -100m));

        var act = () => LedgerBasisReconciliation.Reconcile(primary, [], gaap, [posting, posting], AsOf);

        act.Should().Throw<InvalidDataException>().WithMessage("*read twice*");
    }

    // Fixture F, statement level — the same known differences bridge each section exactly.
    [Fact]
    public void StatementBridge_SumsAttributionsBySectionAndReconcilesExactly()
    {
        var bookA = Book(AccountingBasisKindDto.Primary);
        var bookB = Book(AccountingBasisKindDto.Gaap);
        var purchase = Guid.NewGuid();
        var valuation = Guid.NewGuid();
        var accrual = Guid.NewGuid();
        var aRecords = new[]
        {
            Posting(bookA, Trade, purchase, (Investments, 100m), (Cash, -100m)),
            Posting(bookA, Mark, valuation, (Investments, 2m), (InterestIncome, -2m)),
            Posting(bookA, Mark, accrual, (InterestReceivable, 3m), (InterestIncome, -3m))
        };
        var bRecords = new[]
        {
            Posting(bookB, Trade, purchase, (Investments, 100m), (Cash, -100m)),
            Posting(bookB, Mark, valuation, (Investments, 10m), (UnrealizedGain, -10m)),
            Posting(bookB, Mark, null, (Investments, 1m), (OtherIncome, -1m))
        };

        var result = LedgerBasisReconciliation.Reconcile(bookA, aRecords, bookB, bRecords, AsOf);

        // Pencil-and-paper: assets A = 102 - 100 + 3 = 5; B = 111 - 100 = 11.
        // Bridge: +8 measurement (valuation on Investments), -3 recognition/timing (accrual only in A),
        // +1 unattributed manual adjustment.
        result.Bridge.Select(section => section.Section).Should().Equal(
            LedgerBasisBridgeSectionKindDto.Assets, LedgerBasisBridgeSectionKindDto.Revenue, LedgerBasisBridgeSectionKindDto.NetAssets);
        result.Bridge.Single(s => s.Section == LedgerBasisBridgeSectionKindDto.Assets).Should().Be(
            new LedgerBasisBridgeSectionDto(LedgerBasisBridgeSectionKindDto.Assets, 3, 5m, 8m, 0m, -3m, 1m, 11m));
        // Revenue A = 2 + 3 = 5; B = 10 + 1 = 11. The valuation moved from interest (-2) to unrealized (+10):
        // a classification step of +8 at section level.
        result.Bridge.Single(s => s.Section == LedgerBasisBridgeSectionKindDto.Revenue).Should().Be(
            new LedgerBasisBridgeSectionDto(LedgerBasisBridgeSectionKindDto.Revenue, 3, 5m, 0m, 8m, -3m, 1m, 11m));
        result.Bridge.Single(s => s.Section == LedgerBasisBridgeSectionKindDto.NetAssets).Difference.Should().Be(6m);
        result.Bridge.Should().OnlyContain(section => section.PrimaryTotal + section.Measurement + section.Classification
            + section.RecognitionOrTiming + section.UnexplainedResidual == section.ComparisonTotal);
    }

    [Fact]
    public void StatementBridge_NetAssetsSubtractsLiabilitiesRecognizedInOnlyOneBook()
    {
        var bookA = Book(AccountingBasisKindDto.Primary);
        var bookB = Book(AccountingBasisKindDto.Statutory);
        var purchase = Guid.NewGuid();
        var feeAccrual = Guid.NewGuid();
        var fees = new LedgerAccount("Expenses:AdministrationFees", LedgerAccountType.Expense);
        var feesPayable = new LedgerAccount("Liabilities:FeesPayable", LedgerAccountType.Liability);
        var aRecords = new[] { Posting(bookA, Trade, purchase, (Investments, 100m), (Cash, -100m)) };
        var bRecords = new[]
        {
            Posting(bookB, Trade, purchase, (Investments, 100m), (Cash, -100m)),
            // Hypothetical book B treatment: accrue a 4 administration fee by the cutoff.
            Posting(bookB, Mark, feeAccrual, (fees, 4m), (feesPayable, -4m))
        };

        var result = LedgerBasisReconciliation.Reconcile(bookA, aRecords, bookB, bRecords, AsOf);

        result.Bridge.Single(s => s.Section == LedgerBasisBridgeSectionKindDto.Liabilities).Should().Be(
            new LedgerBasisBridgeSectionDto(LedgerBasisBridgeSectionKindDto.Liabilities, 1, 0m, 0m, 0m, 4m, 0m, 4m));
        result.Bridge.Single(s => s.Section == LedgerBasisBridgeSectionKindDto.Expenses).RecognitionOrTiming.Should().Be(4m);
        result.Bridge.Single(s => s.Section == LedgerBasisBridgeSectionKindDto.NetAssets).Should().Be(
            new LedgerBasisBridgeSectionDto(LedgerBasisBridgeSectionKindDto.NetAssets, 3, 0m, 0m, 0m, -4m, 0m, -4m),
            "net assets are assets (0) less liabilities (4 recognized only in book B)");
        result.Status.Should().Be(LedgerBasisReconciliationStatusDto.Explained);
    }

    [Fact]
    public void IncompatibleBooks_CarryNoBridge()
    {
        var primary = Book(AccountingBasisKindDto.Primary);
        var euro = Book(AccountingBasisKindDto.Gaap) with { BaseCurrency = "EUR" };

        var result = LedgerBasisReconciliation.Reconcile(primary, [], euro, [], AsOf);

        result.Status.Should().Be(LedgerBasisReconciliationStatusDto.Incompatible);
        result.Bridge.Should().BeEmpty("no amounts are compared across currencies without a translation policy");
    }

    // Book A closed its period, Book B has not: 10 of income sits in A's equity and in B's revenue.
    [Fact]
    public void ClosingOneBook_IsAPeriodCloseDifference_NotAResidualOrAnEconomicOne()
    {
        var bookA = Book(AccountingBasisKindDto.Primary);
        var bookB = Book(AccountingBasisKindDto.Gaap);
        var income = Guid.NewGuid();
        var closing = Posting(bookA, Mark, Guid.NewGuid(), (InterestIncome, 10m), (RetainedEarnings, -10m)) with
        { PostingKind = LedgerPostingKindDto.ClosingEntry };

        var result = LedgerBasisReconciliation.Reconcile(
            bookA, [Posting(bookA, Trade, income, (Cash, 10m), (InterestIncome, -10m)), closing],
            bookB, [Posting(bookB, Trade, income, (Cash, 10m), (InterestIncome, -10m))], AsOf);

        result.Status.Should().Be(LedgerBasisReconciliationStatusDto.Explained);
        Line(result, InterestIncome).Attributions.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Kind = LedgerBasisDifferenceKindDto.PeriodClose, PrimaryAmount = -10m, ComparisonAmount = 0m, Difference = 10m });
        Line(result, RetainedEarnings).Attributions.Single().Difference.Should().Be(-10m);
        Section(result, LedgerBasisBridgeSectionKindDto.Revenue).PeriodClose.Should().Be(10m);
        Section(result, LedgerBasisBridgeSectionKindDto.Equity).PeriodClose.Should().Be(-10m);
        Section(result, LedgerBasisBridgeSectionKindDto.NetAssets).PeriodClose.Should().Be(0m);
        Section(result, LedgerBasisBridgeSectionKindDto.NetAssets).Difference.Should().Be(0m, "closing a book does not change what it owns");
        result.EconomicEvents.Should().ContainSingle("a closing entry is not an economic event");
    }

    [Fact]
    public void ReopenedBook_LeavesNoPeriodCloseDifference()
    {
        var bookA = Book(AccountingBasisKindDto.Primary);
        var bookB = Book(AccountingBasisKindDto.Gaap);
        var closing = Posting(bookA, Mark, Guid.NewGuid(), (InterestIncome, 10m), (RetainedEarnings, -10m)) with
        { PostingKind = LedgerPostingKindDto.ClosingEntry };
        var reopen = Correcting(closing, Posting(bookA, Mark, Guid.NewGuid(), (RetainedEarnings, 10m), (InterestIncome, -10m)));

        var result = LedgerBasisReconciliation.Reconcile(bookA, [closing, reopen], bookB, [], AsOf);

        result.AccountsWithDifference.Should().Be(0);
        result.EconomicEvents.Should().BeEmpty();
    }

    // A "closing entry" that moves an asset did more than close, so it is never waved through as a close.
    [Fact]
    public void ClosingEntryThatTouchesAnAsset_IsNotExplainedAsPeriodClose()
    {
        var bookA = Book(AccountingBasisKindDto.Primary);
        var bookB = Book(AccountingBasisKindDto.Gaap);
        var odd = Posting(bookA, Mark, null, (Cash, 7m), (RetainedEarnings, -7m)) with { PostingKind = LedgerPostingKindDto.ClosingEntry };

        var result = LedgerBasisReconciliation.Reconcile(bookA, [odd], bookB, [], AsOf);

        result.Status.Should().Be(LedgerBasisReconciliationStatusDto.UnexplainedResidual);
        Line(result, Cash).UnexplainedResidual.Should().Be(-7m);
    }

    // Book A posted then reversed the purchase; Book B still carries it at 110.
    [Fact]
    public void ReversedPosting_LeavesTheEventInOneBook_AndNamesNoSecondEvent()
    {
        var bookA = Book(AccountingBasisKindDto.Primary);
        var bookB = Book(AccountingBasisKindDto.Gaap);
        var purchase = Guid.NewGuid();
        var original = Posting(bookA, Trade, purchase, (Investments, 100m), (Cash, -100m));
        var reversal = Correcting(original, Posting(bookA, Mark, Guid.NewGuid(), (Cash, 100m), (Investments, -100m)));

        var result = LedgerBasisReconciliation.Reconcile(bookA, [original, reversal],
            bookB, [Posting(bookB, Trade, purchase, (Investments, 110m), (Cash, -110m))], AsOf);

        var attribution = Line(result, Investments).Attributions.Should().ContainSingle().Subject;
        attribution.Kind.Should().Be(LedgerBasisDifferenceKindDto.RecognitionOrTiming, "a reversed posting is not a measurement of zero");
        attribution.EventKey.Should().Be(purchase.ToString("D"));
        attribution.Difference.Should().Be(110m);
        var lineage = result.EconomicEvents.Should().ContainSingle().Subject;
        lineage.PostedInPrimary.Should().BeFalse();
        lineage.PostedInComparison.Should().BeTrue();
        lineage.Postings.Single(p => p.JournalEntryId == original.Entry.JournalEntryId)
            .ReversedByJournalEntryId.Should().Be(reversal.Entry.JournalEntryId);
    }

    // Book A first posts 100, then rebooks to 110; Book B posted 110 at once. The books agree.
    [Fact]
    public void RebookToTheSameAmount_LeavesNoDifferenceToExplain()
    {
        var bookA = Book(AccountingBasisKindDto.Primary);
        var bookB = Book(AccountingBasisKindDto.Gaap);
        var purchase = Guid.NewGuid();
        var original = Posting(bookA, Trade, purchase, (Investments, 100m), (Cash, -100m));
        var rebook = Correcting(original, Posting(bookA, Mark, Guid.NewGuid(),
            (Cash, 100m), (Investments, -100m), (Investments, 110m), (Cash, -110m)));

        var result = LedgerBasisReconciliation.Reconcile(bookA, [original, rebook],
            bookB, [Posting(bookB, Trade, purchase, (Investments, 110m), (Cash, -110m))], AsOf);

        result.Lines.Should().OnlyContain(line => line.Attributions.Count == 0, "offsetting pseudo-differences would mislead a reviewer");
        result.EconomicEvents.Should().ContainSingle();
    }

    [Fact]
    public void ReversedAndReclassifiedPosting_IsAClassificationDifference()
    {
        var bookA = Book(AccountingBasisKindDto.Primary);
        var bookB = Book(AccountingBasisKindDto.Gaap);
        var receipt = Guid.NewGuid();
        var original = Posting(bookA, Trade, receipt, (Cash, 5m), (InterestIncome, -5m));
        var reversal = Correcting(original, Posting(bookA, Mark, Guid.NewGuid(), (InterestIncome, 5m), (Cash, -5m)));
        var reclassified = Posting(bookA, Mark, receipt, (Cash, 5m), (OtherIncome, -5m)) with { PostingKind = LedgerPostingKindDto.Adjustment };

        var result = LedgerBasisReconciliation.Reconcile(bookA, [original, reversal, reclassified],
            bookB, [Posting(bookB, Trade, receipt, (Cash, 5m), (InterestIncome, -5m))], AsOf);

        Line(result, InterestIncome).Attributions.Single().Kind.Should().Be(LedgerBasisDifferenceKindDto.Classification);
        Line(result, OtherIncome).Attributions.Single().Kind.Should().Be(LedgerBasisDifferenceKindDto.Classification);
    }

    // The governed rebook is one journal: the full inverse plus the replacement on another account.
    [Fact]
    public void RebookToAnotherAccount_IsAClassificationDifference_NotAMeasurementOfZero()
    {
        var bookA = Book(AccountingBasisKindDto.Primary);
        var bookB = Book(AccountingBasisKindDto.Gaap);
        var purchase = Guid.NewGuid();
        var original = Posting(bookA, Trade, purchase, (Investments, 100m), (Cash, -100m));
        var rebook = Correcting(original, Posting(bookA, Mark, Guid.NewGuid(),
            (Cash, 100m), (Investments, -100m), (InterestReceivable, 100m), (Cash, -100m)));

        var result = LedgerBasisReconciliation.Reconcile(bookA, [original, rebook],
            bookB, [Posting(bookB, Trade, purchase, (Investments, 100m), (Cash, -100m))], AsOf);

        Line(result, Investments).Attributions.Single().Kind.Should().Be(LedgerBasisDifferenceKindDto.Classification);
        Line(result, InterestReceivable).Attributions.Single().Kind.Should().Be(LedgerBasisDifferenceKindDto.Classification);
        var assets = Section(result, LedgerBasisBridgeSectionKindDto.Assets);
        (assets.Measurement, assets.Classification).Should().Be((0m, 0m), "a move between asset accounts changes no section total");
    }

    [Fact]
    public void SecondReversalOfOnePosting_LeavesItsSurplusVisibleAndUnsettled()
    {
        var bookA = Book(AccountingBasisKindDto.Primary);
        var bookB = Book(AccountingBasisKindDto.Gaap);
        var purchase = Guid.NewGuid();
        var original = Posting(bookA, Trade, purchase, (Investments, 100m), (Cash, -100m));
        LedgerJournalEntryRecord Reverse() => Correcting(original, Posting(bookA, Mark, Guid.NewGuid(), (Cash, 100m), (Investments, -100m)));

        var result = LedgerBasisReconciliation.Reconcile(bookA, [original, Reverse(), Reverse()],
            bookB, [Posting(bookB, Trade, purchase, (Investments, 100m), (Cash, -100m))], AsOf);

        var attribution = Line(result, Investments).Attributions.Single();
        (attribution.PrimaryAmount, attribution.Difference).Should().Be((-100m, 200m));
        attribution.Kind.Should().Be(LedgerBasisDifferenceKindDto.RecognitionOrTiming);
        attribution.UnsettledReason.Should().Contain("left a balance");
    }

    [Fact]
    public void ClosingEntryThatOnlyReclassifiesIncome_IsNotExplainedAsPeriodClose()
    {
        var bookA = Book(AccountingBasisKindDto.Primary);
        var odd = Posting(bookA, Mark, null, (InterestIncome, 7m), (OtherIncome, -7m)) with { PostingKind = LedgerPostingKindDto.ClosingEntry };

        LedgerBasisReconciliation.Reconcile(bookA, [odd], Book(AccountingBasisKindDto.Gaap), [], AsOf)
            .Status.Should().Be(LedgerBasisReconciliationStatusDto.UnexplainedResidual);
    }

    // Book B declares what it recognizes. The mark is outside Book A's declared policy; the fee is inside it.
    [Fact]
    public void Declarations_SeparateDeclaredNonRecognitionFromAMissingPosting()
    {
        var bookA = Book(AccountingBasisKindDto.Primary);
        var bookB = Book(AccountingBasisKindDto.Gaap);
        var bRecords = new[]
        {
            Typed(Posting(bookB, Mark, Guid.NewGuid(), (Investments, 10m), (UnrealizedGain, -10m)), "synthetic.fair-value-mark"),
            Typed(Posting(bookB, Mark, Guid.NewGuid(), (Fees, 4m), (Cash, -4m)), "synthetic.fee"),
            Posting(bookB, Mark, Guid.NewGuid(), (Cash, 3m), (OtherIncome, -3m))
        };
        var declarations = Declared((bookA, ["synthetic.fee"]), (bookB, ["synthetic.fee", "synthetic.fair-value-mark"]));

        var result = LedgerBasisReconciliation.Reconcile(bookA, [], bookB, bRecords, AsOf, declarations);

        var mark = Line(result, Investments).Attributions.Single();
        mark.Kind.Should().Be(LedgerBasisDifferenceKindDto.NotRecognized);
        mark.EventType.Should().Be("synthetic.fair-value-mark");
        mark.AccountingDate.Should().Be(new DateOnly(2026, 6, 30));
        Line(result, Fees).Attributions.Single().Kind.Should().Be(LedgerBasisDifferenceKindDto.AwaitingPosting);
        var untyped = Line(result, OtherIncome).Attributions.Single();
        untyped.Kind.Should().Be(LedgerBasisDifferenceKindDto.RecognitionOrTiming);
        untyped.UnsettledReason.Should().Contain("No source event type");
        result.EventsAwaitingPosting.Should().Be(1, "the fee touches two accounts but is one event");
        result.Reason.Should().Contain("1 economic event(s)");
        result.Status.Should().Be(LedgerBasisReconciliationStatusDto.Explained);

        // Assets: +10 mark not recognized, -4 fee awaiting, +3 unsettled = 9.
        var assets = Section(result, LedgerBasisBridgeSectionKindDto.Assets);
        (assets.NotRecognized, assets.AwaitingPosting, assets.RecognitionOrTiming, assets.ComparisonTotal).Should().Be((10m, -4m, 3m, 9m));
        LedgerBasisReconciliation.Reconcile(bookA, [], bookB, bRecords, AsOf).ContentHash
            .Should().NotBe(result.ContentHash, "how a difference was settled is part of the result");
    }

    [Fact]
    public void UndeclaredBook_LeavesTheDifferenceUnsettledAndSaysWhy()
    {
        var bookA = Book(AccountingBasisKindDto.Primary);
        var bookB = Book(AccountingBasisKindDto.Gaap);
        var mark = Typed(Posting(bookB, Mark, Guid.NewGuid(), (Investments, 10m), (UnrealizedGain, -10m)), "synthetic.fair-value-mark");

        var result = LedgerBasisReconciliation.Reconcile(bookA, [], bookB, [mark], AsOf, Declared((bookB, ["synthetic.fair-value-mark"])));

        var attribution = Line(result, Investments).Attributions.Single();
        attribution.Kind.Should().Be(LedgerBasisDifferenceKindDto.RecognitionOrTiming);
        attribution.UnsettledReason.Should().Contain("Synthetic Primary book").And.Contain("2026-06-30");
    }

    [Fact]
    public void ConsolidationBook_IsNotAnAccountingBasisOfTheEntity()
    {
        var primary = Book(AccountingBasisKindDto.Gaap);
        var consolidation = Book(AccountingBasisKindDto.Primary) with { AccountingPolicyId = "consolidation-v2", AccountingPolicyVersion = "w10-v2" };

        var result = LedgerBasisReconciliation.Reconcile(primary, [], consolidation, [], AsOf);

        result.Status.Should().Be(LedgerBasisReconciliationStatusDto.Incompatible);
        result.Reason.Should().Contain("consolidation book");
    }

    private static LedgerBasisBridgeSectionDto Section(LedgerBasisReconciliationDto result, LedgerBasisBridgeSectionKindDto section)
        => result.Bridge.Single(entry => entry.Section == section);

    /// <summary>A posting retained as a governed correction of another: a predecessor link, no reversal tag.</summary>
    private static LedgerJournalEntryRecord Correcting(LedgerJournalEntryRecord original, LedgerJournalEntryRecord correction)
        => correction with { PostingKind = LedgerPostingKindDto.Adjustment, SourceJournalEntryId = original.Entry.JournalEntryId };

    private static LedgerJournalEntryRecord Typed(LedgerJournalEntryRecord record, string type)
        => record with
        {
            Entry = new JournalEntry(record.Entry.JournalEntryId, record.Entry.Timestamp, record.Entry.Description, record.Entry.Lines,
                new JournalEntryMetadata(Tags: new Dictionary<string, string> { [LedgerEconomicEventCoverage.SourceEventTypeTag] = type }))
        };

    private static LedgerEventRecognitionRequirements Declared(params (LedgerBookRecord Book, string[] Types)[] books)
        => new(books.Select(pair => (pair.Book.LedgerBookId, (IReadOnlyList<LedgerBookIdentityRevisionRecord>)[],
            (IReadOnlyList<LedgerBookEventRecognitionDeclarationRecord>)[new LedgerBookEventRecognitionDeclarationRecord(pair.Book.LedgerBookId,
                pair.Book.AccountingPolicyId, pair.Book.AccountingPolicyVersion, pair.Types, "synthetic-controller", "Synthetic declaration", Trade)])));

    private static LedgerBasisReconciliationLineDto Line(LedgerBasisReconciliationDto result, LedgerAccount account)
        => result.Lines.Single(line => line.AccountName == account.Name);

    internal static LedgerBookRecord Book(AccountingBasisKindDto basis, string policyVersion = "v1")
        => new(Guid.NewGuid(), "synthetic-multibook-fund", Entity, FundStructureNodeKindDto.Entity,
            $"Synthetic {basis} book", "USD", Trade.AddMonths(-1), Trade.AddMonths(-1),
            AccountingBasis: basis, AccountingPolicyId: "synthetic-policy", AccountingPolicyVersion: policyVersion);

    private static LedgerJournalEntryRecord Posting(LedgerBookRecord book, DateTimeOffset at, Guid? sourceEvent,
        params (LedgerAccount Account, decimal Amount)[] lines)
        => Posting(book, at, sourceEvent, null, lines);

    /// <summary>Positive amounts debit the account; negative amounts credit it.</summary>
    private static LedgerJournalEntryRecord Posting(LedgerBookRecord book, DateTimeOffset at, Guid? sourceEvent, Guid? fill,
        params (LedgerAccount Account, decimal Amount)[] lines)
    {
        var id = Guid.NewGuid();
        const string description = "Synthetic multi-book posting";
        var journal = new JournalEntry(id, at, description,
            lines.Select(line => new LedgerEntry(Guid.NewGuid(), id, at, line.Account,
                line.Amount > 0m ? line.Amount : 0m, line.Amount < 0m ? -line.Amount : 0m, description)).ToArray(),
            new JournalEntryMetadata(FillId: fill));
        return new LedgerJournalEntryRecord(journal, book.LedgerBookId, Guid.NewGuid(), Guid.NewGuid(), null, 1, at,
            book.AccountingBasis, book.AccountingPolicyId, book.AccountingPolicyVersion, SourceEventId: sourceEvent);
    }
}
