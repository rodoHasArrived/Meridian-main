using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.Tests.Ledger;

/// <summary>
/// The service that reads one reporting entity's retained books for economic-event coverage (#4203).
/// <see cref="LedgerEconomicEventCoverageTests"/> covers the pure evaluation. These scenarios cover
/// what the service adds around it: leaving out consolidation books, refusing a population that
/// changed while it was read, refusing journals or books outside the entity, and refusing an
/// operator who does not own the fund profile. The Postgres tests that also reach this service need
/// a database, so these run against a small in-memory store. Every book, policy and amount is
/// synthetic; none states what an accounting framework requires.
/// </summary>
public sealed class LedgerEconomicEventCoverageServiceTests
{
    private const string Fund = "synthetic-coverage-service-fund";
    private const string Tenant = "tenant-a";
    private const string Company = "company-a";
    private static readonly Guid Entity = Guid.Parse("7d4f3c8e-0000-4000-8000-0000000000d1");
    private static readonly DateTimeOffset Trade = new(2026, 6, 10, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset AsOf = new(2026, 6, 30, 23, 59, 59, TimeSpan.Zero);
    private static readonly LedgerAccount Investments = new("Assets:Investments", LedgerAccountType.Asset);
    private static readonly LedgerAccount Cash = new("Assets:Cash", LedgerAccountType.Asset);

    // Ordered identities, so the store's read order (by book id) is fixed: Primary, then GAAP.
    private static readonly Guid PrimaryId = Guid.Parse("00000000-0000-4000-8000-00000000a001");
    private static readonly Guid GaapId = Guid.Parse("00000000-0000-4000-8000-00000000a002");
    private static readonly Guid ConsolidationId = Guid.Parse("00000000-0000-4000-8000-00000000a003");

    // A consolidation book shares the entity node but holds eliminations. An elimination that only it
    // posts must not appear as an event the basis books failed to post.
    [Fact]
    public async Task ConsolidationBookOnTheEntityNode_IsNamedAndLeftOut_SoItsEliminationIsNoGap()
    {
        var store = new RetainedBooksStore();
        var primary = store.AddBook(Book(PrimaryId, AccountingBasisKindDto.Primary));
        var gaap = store.AddBook(Book(GaapId, AccountingBasisKindDto.Gaap));
        var consolidation = store.AddBook(Book(ConsolidationId, AccountingBasisKindDto.Primary,
            policyId: "consolidation-v2", policyVersion: "w10-v2"));
        var purchase = Guid.NewGuid();
        store.Post(primary, purchase, 100m);
        store.Post(gaap, purchase, 100m);
        var elimination = Guid.NewGuid();
        store.Post(consolidation, elimination, 25m);

        var result = await Service(store).GetAsync(Tenant, Company, Fund, Entity, AsOf, [PrimaryId, GaapId]);

        result.Status.Should().Be(LedgerEconomicEventCoverageStatusDto.Complete,
            "both basis books posted the purchase; the consolidation elimination is not a basis event");
        result.ExcludedConsolidationBookIds.Should().Equal(ConsolidationId);
        result.Books.Select(book => book.LedgerBookId).Should().Equal(PrimaryId, GaapId);
        result.Events.Should().ContainSingle().Which.EventKey.Should().Be(purchase.ToString("D"));
        result.Events.Should().NotContain(item => item.EventKey == elimination.ToString("D"));
        store.QueriedBookIds.Should().NotContain(ConsolidationId, "the consolidation book's journals are never read");
        result.ContentHash.Should().NotBeNullOrWhiteSpace();
    }

    // A GAAP posting commits after the first read and before the second. Either read alone gives a
    // definite answer (Incomplete, then Complete); the service must report neither.
    [Fact]
    public async Task PostingCommittedBetweenTheBracketingReads_IsUnavailable_WithNoEventsOrHash()
    {
        var store = new RetainedBooksStore();
        var primary = store.AddBook(Book(PrimaryId, AccountingBasisKindDto.Primary));
        var gaap = store.AddBook(Book(GaapId, AccountingBasisKindDto.Gaap));
        var purchase = Guid.NewGuid();
        store.Post(primary, purchase, 100m);
        // Two books per read: query 2 ends the first read.
        store.AfterQuery = count =>
        {
            if (count == 2)
                store.Post(gaap, purchase, 100m);
        };

        var torn = await Service(store).GetAsync(Tenant, Company, Fund, Entity, AsOf, [PrimaryId, GaapId]);

        torn.Status.Should().Be(LedgerEconomicEventCoverageStatusDto.Unavailable);
        torn.Events.Should().BeEmpty("no event status is reported from a population that changed while it was read");
        torn.ContentHash.Should().BeNull("an unstable read cannot be re-derived");
        torn.Reason.Should().Contain("changed while coverage was read");
        torn.Books.Select(book => book.LedgerBookId).Should().Equal(PrimaryId, GaapId);
        torn.Books.Should().OnlyContain(book => book.JournalCount == 0,
            "the book summaries name the entity read; they do not report either partial population");

        // Once nothing is changing, the same request reports the settled population.
        store.AfterQuery = null;
        var settled = await Service(store).GetAsync(Tenant, Company, Fund, Entity, AsOf, [PrimaryId, GaapId]);
        settled.Status.Should().Be(LedgerEconomicEventCoverageStatusDto.Complete);
        settled.Events.Should().ContainSingle().Which.PostedBookIds.Should().Equal(PrimaryId, GaapId);
        settled.ContentHash.Should().NotBeNullOrWhiteSpace();
    }

    // The book list is re-read after the journals. A policy revision during the read means the
    // journals were read for a book definition that no longer holds.
    [Fact]
    public async Task BookRevisedDuringTheRead_IsUnavailable()
    {
        var store = new RetainedBooksStore();
        var primary = store.AddBook(Book(PrimaryId, AccountingBasisKindDto.Primary));
        var gaap = store.AddBook(Book(GaapId, AccountingBasisKindDto.Gaap));
        var purchase = Guid.NewGuid();
        store.Post(primary, purchase, 100m);
        store.Post(gaap, purchase, 100m);
        store.AfterQuery = count =>
        {
            if (count == 4)
                store.ReplaceBook(gaap with { AccountingPolicyVersion = "synthetic-v2", UpdatedAt = Trade.AddDays(1) });
        };

        var result = await Service(store).GetAsync(Tenant, Company, Fund, Entity, AsOf, [PrimaryId, GaapId]);

        result.Status.Should().Be(LedgerEconomicEventCoverageStatusDto.Unavailable);
        result.Events.Should().BeEmpty();
        result.ContentHash.Should().BeNull();
    }

    // A bad request stays a bad request even when the read also raced: the caller must not be told
    // to refresh a request that can never succeed.
    [Fact]
    public async Task UnknownRequiredBook_IsRefused_EvenWhenTheReadAlsoChanged()
    {
        var store = new RetainedBooksStore();
        var primary = store.AddBook(Book(PrimaryId, AccountingBasisKindDto.Primary));
        var gaap = store.AddBook(Book(GaapId, AccountingBasisKindDto.Gaap));
        store.Post(primary, Guid.NewGuid(), 100m);
        store.AfterQuery = count =>
        {
            if (count == 2)
                store.Post(gaap, Guid.NewGuid(), 100m);
        };
        var otherEntityBook = Guid.Parse("00000000-0000-4000-8000-00000000b001");

        var act = () => Service(store).GetAsync(Tenant, Company, Fund, Entity, AsOf, [PrimaryId, otherEntityBook]);

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*not books of this reporting entity*");
    }

    // A journal returned for the GAAP book but filed in a period the GAAP book does not own would,
    // if trusted, complete an event the GAAP book never posted.
    [Fact]
    public async Task JournalInAPeriodTheBookDoesNotOwn_IsASourceFailure_NotCoverage()
    {
        var store = new RetainedBooksStore();
        var primary = store.AddBook(Book(PrimaryId, AccountingBasisKindDto.Primary));
        var gaap = store.AddBook(Book(GaapId, AccountingBasisKindDto.Gaap));
        var purchase = Guid.NewGuid();
        store.Post(primary, purchase, 100m);
        store.PostInForeignPeriod(gaap, purchase, 100m, foreignPeriodId: Guid.NewGuid());

        var act = () => Service(store).GetAsync(Tenant, Company, Fund, Entity, AsOf, [PrimaryId, GaapId]);

        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*outside the requested ledger book*");
    }

    // The store's entity filter is checked, not trusted: a book of a sibling entity in the listing
    // must not be reported as this entity's representation.
    [Fact]
    public async Task ListingThatIncludesAnotherEntitysBook_IsASourceFailure()
    {
        var store = new RetainedBooksStore { IgnoreEntityFilter = true };
        var primary = store.AddBook(Book(PrimaryId, AccountingBasisKindDto.Primary));
        store.AddBook(Book(GaapId, AccountingBasisKindDto.Gaap) with { FundStructureNodeId = Guid.NewGuid() });
        store.Post(primary, Guid.NewGuid(), 100m);

        var act = () => Service(store).GetAsync(Tenant, Company, Fund, Entity, AsOf, [PrimaryId]);

        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*outside the requested reporting entity*");
        store.QueryCount.Should().Be(0, "no journal is read once the book listing is untrustworthy");
    }

    // Ownership is checked before anything is read. Same tenant with another company, and a fund
    // profile with no retained owner, are both refused.
    [Theory]
    [InlineData(Tenant, "company-b", true)]
    [InlineData("tenant-b", Company, true)]
    [InlineData(Tenant, Company, false)]
    public async Task OperatorWhoDoesNotOwnTheFundProfile_IsRefusedBeforeAnyRead(
        string tenantId, string companyId, bool ownerRetained)
    {
        var store = new RetainedBooksStore();
        var primary = store.AddBook(Book(PrimaryId, AccountingBasisKindDto.Primary));
        store.Post(primary, Guid.NewGuid(), 100m);
        var tenancy = new FixedTenancy(ownerRetained ? new FundProfileOwnership(Fund, Tenant, Company) : null);

        var act = () => new LedgerEconomicEventCoverageService(store, tenancy)
            .GetAsync(tenantId, companyId, Fund, Entity, AsOf, [PrimaryId]);

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
        store.ListBookCount.Should().Be(0);
        store.QueryCount.Should().Be(0);
    }

    private static LedgerEconomicEventCoverageService Service(RetainedBooksStore store)
        => new(store, new FixedTenancy(new FundProfileOwnership(Fund, Tenant, Company)));

    private static LedgerBookRecord Book(Guid id, AccountingBasisKindDto basis,
        string policyId = "synthetic-policy", string policyVersion = "synthetic-v1")
        => new(id, Fund, Entity, FundStructureNodeKindDto.Entity, $"Synthetic {basis} book {id.ToString("D")[^4..]}", "USD",
            Trade.AddMonths(-1), Trade.AddMonths(-1), AccountingBasis: basis, AccountingPolicyId: policyId,
            AccountingPolicyVersion: policyVersion);

    private sealed class FixedTenancy(FundProfileOwnership? owner) : IFundProfileTenancyRegistry
    {
        public Task<FundProfileOwnership> BindAsync(string fundProfileId, string tenantId, string? companyId = null, CancellationToken ct = default)
            => throw new NotSupportedException("Coverage never binds a fund profile.");

        public Task<FundProfileOwnership?> ResolveAsync(string fundProfileId, CancellationToken ct = default)
            => Task.FromResult(owner);

        public Task<bool> IsAccessibleAsync(string fundProfileId, string tenantId, string? companyId = null, CancellationToken ct = default)
            => throw new NotSupportedException("Coverage resolves the owner and compares it.");
    }

    /// <summary>
    /// Retained books, one open period per book, and their journals. Only the reads the coverage
    /// service uses are supported; every write path is refused so the test proves nothing is posted.
    /// </summary>
    private sealed class RetainedBooksStore : ILedgerJournalStore
    {
        private readonly List<LedgerBookRecord> _books = [];
        private readonly Dictionary<Guid, LedgerAccountingPeriod> _periods = [];
        private readonly Dictionary<Guid, List<LedgerJournalEntryRecord>> _journals = [];
        private long _sequence;

        public bool IgnoreEntityFilter { get; init; }

        /// <summary>Runs after the n-th journal query has taken its snapshot (1-based).</summary>
        public Action<int>? AfterQuery { get; set; }

        public int QueryCount { get; private set; }

        public int ListBookCount { get; private set; }

        public List<Guid> QueriedBookIds { get; } = [];

        public LedgerBookRecord AddBook(LedgerBookRecord book)
        {
            _books.Add(book);
            _periods[book.LedgerBookId] = new LedgerAccountingPeriod(Guid.NewGuid(), book.LedgerBookId, 2026, 6, "2026-06",
                new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 30), "Open", Trade.AddMonths(-1), null, 1);
            _journals[book.LedgerBookId] = [];
            return book;
        }

        public void ReplaceBook(LedgerBookRecord book)
            => _books[_books.FindIndex(existing => existing.LedgerBookId == book.LedgerBookId)] = book;

        public void Post(LedgerBookRecord book, Guid sourceEvent, decimal amount)
            => PostInForeignPeriod(book, sourceEvent, amount, _periods[book.LedgerBookId].PeriodId);

        public void PostInForeignPeriod(LedgerBookRecord book, Guid sourceEvent, decimal amount, Guid foreignPeriodId)
        {
            var id = Guid.NewGuid();
            const string description = "Synthetic coverage posting";
            var journal = new JournalEntry(id, Trade, description,
                [new LedgerEntry(Guid.NewGuid(), id, Trade, Investments, amount, 0m, description),
                 new LedgerEntry(Guid.NewGuid(), id, Trade, Cash, 0m, amount, description)],
                new JournalEntryMetadata());
            _journals[book.LedgerBookId].Add(new LedgerJournalEntryRecord(journal, book.LedgerBookId, foreignPeriodId,
                Guid.NewGuid(), null, ++_sequence, Trade, book.AccountingBasis, book.AccountingPolicyId!,
                book.AccountingPolicyVersion!, SourceEventId: sourceEvent));
        }

        public Task<IReadOnlyList<LedgerBookRecord>> ListLedgerBooksAsync(string? fundProfileId = null, Guid? fundStructureNodeId = null,
            FundStructureNodeKindDto? fundStructureNodeKind = null, CancellationToken ct = default)
        {
            ListBookCount++;
            IReadOnlyList<LedgerBookRecord> listed = _books
                .Where(book => IgnoreEntityFilter
                    || (book.FundProfileId == fundProfileId && book.FundStructureNodeId == fundStructureNodeId))
                .ToArray();
            return Task.FromResult(listed);
        }

        public Task<IReadOnlyList<LedgerAccountingPeriod>> ListPeriodsAsync(Guid? ledgerBookId = null, string? status = null,
            string? fundProfileId = null, Guid? fundStructureNodeId = null, CancellationToken ct = default)
        {
            IReadOnlyList<LedgerAccountingPeriod> periods = _periods.Values
                .Where(period => ledgerBookId is null || period.LedgerBookId == ledgerBookId)
                .ToArray();
            return Task.FromResult(periods);
        }

        public Task<IReadOnlyList<LedgerJournalEntryRecord>> QueryAsync(LedgerJournalEntryQuery query, CancellationToken ct = default)
        {
            var bookId = query.LedgerBookId ?? throw new InvalidOperationException("Coverage reads one book at a time.");
            QueriedBookIds.Add(bookId);
            IReadOnlyList<LedgerJournalEntryRecord> snapshot = _journals.TryGetValue(bookId, out var records)
                ? records.Where(record => query.OccurredTo is null || record.Entry.Timestamp <= query.OccurredTo).ToArray()
                : [];
            AfterQuery?.Invoke(++QueryCount);
            return Task.FromResult(snapshot);
        }

        public Task AppendAsync(LedgerJournalEntryWrite entry, CancellationToken ct = default)
            => throw new NotSupportedException("Coverage never posts.");

        public Task<IReadOnlyList<LedgerJournalEntryRecord>> GetByPeriodAsync(Guid periodId, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<LedgerJournalEntryRecord>> GetByAggregateAsync(Guid aggregateId, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<LedgerAccountingPeriod?> GetPeriodAsync(Guid periodId, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<LedgerAccountingPeriod> SavePeriodAsync(LedgerAccountingPeriod period, long expectedVersion,
            PeriodCloseEventRecord? closeEvent = null, CancellationToken ct = default)
            => throw new NotSupportedException("Coverage never changes a period.");

        public Task<LedgerBookRecord?> GetLedgerBookAsync(Guid ledgerBookId, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<LedgerBookRecord> SaveLedgerBookAsync(LedgerBookRecord book, CancellationToken ct = default)
            => throw new NotSupportedException("Coverage never changes a book.");
    }
}
