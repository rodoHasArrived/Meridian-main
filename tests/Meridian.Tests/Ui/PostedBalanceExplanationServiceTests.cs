using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Services;
using NSubstitute;
using static Meridian.Tests.Ui.PostedBalanceExplanationFixture;

namespace Meridian.Tests.Ui;

public sealed class PostedBalanceExplanationServiceTests
{
    [Fact]
    public async Task CloseInvestigation_ProjectedEntitySubstitution_RefusesExplanationWithoutReplacingComparison()
    {
        var record = Record(100m);
        var metadata = record.Entry.Metadata with { Tags = new Dictionary<string, string> { ["entityId"] = "entity-a" } };
        record = record with
        {
            Entry = new JournalEntry(record.Entry.JournalEntryId, record.Entry.Timestamp,
            record.Entry.Description, record.Entry.Lines, metadata)
        };
        var fixture = new Fixture([record]);
        static IReadOnlyList<LedgerJournalEntryDto> WrongEntity(IReadOnlyList<LedgerJournalEntryRecord> sources)
            => Project(sources).Select(journal => journal with
            {
                Lines = journal.Lines.Select(line => line.AccountName == "Selected account"
                    ? line with { Dimensions = line.Dimensions! with { EntityId = "entity-b" } } : line).ToArray()
            }).ToArray();
        var comparison = await fixture.Compare(projection: WrongEntity);
        var result = await fixture.Compare(AccountKey(comparison), comparison.PopulationHash, projection: WrongEntity);

        Assert.Equal("Ready", result.Status);
        Assert.Equal(100m, Assert.Single(result.Lines, line => line.AccountName == "Selected account").CurrentBalance);
        Assert.Equal("Unavailable", result.Explanation!.Status);
        Assert.Contains("dimensional scope", result.Explanation.Reason, StringComparison.Ordinal);
        Assert.Null(result.Explanation.CurrentBalance);
        Assert.Empty(result.Explanation.Entries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CloseInvestigation_LegacyDimensionMetadata_UsesExistingJournalAndLinePrecedence(bool lineOverride)
    {
        var record = Record(100m);
        var tags = new Dictionary<string, string> { ["entityId"] = "journal-entity" };
        if (lineOverride)
            tags[$"lineDimensions.{record.Entry.Lines[0].EntryId:N}.entityId"] = "line-entity";
        record = record with
        {
            Entry = new JournalEntry(record.Entry.JournalEntryId, record.Entry.Timestamp,
            record.Entry.Description, record.Entry.Lines, record.Entry.Metadata with { Tags = tags })
        };
        var fixture = new Fixture([record]);
        var comparison = await fixture.Compare();
        var result = await fixture.Compare(AccountKey(comparison), comparison.PopulationHash);

        Assert.Equal(lineOverride ? "line-entity" : "journal-entity",
            Assert.Single(result.Lines, line => line.AccountName == "Selected account").Dimensions!.EntityId);
        Assert.Equal("Ready", result.Explanation!.Status);
        Assert.Equal(100m, result.Explanation.CurrentBalance);
        Assert.Equal(100m, result.Explanation.ClassifiedChange);
        Assert.Equal(0m, result.Explanation.ReconciliationResidual);
    }

    [Fact]
    public async Task ExplanationUsesTheSameStableReadPopulationAndNeverCallsAWrite()
    {
        var fixture = new Fixture([Record(1000m, "Opening", prior: true), Record(100m), Record(20m, null, evidence: false)]);
        var comparison = await fixture.Compare();
        Assert.Null(comparison.Explanation);
        fixture.Journals.ClearReceivedCalls();
        var result = await fixture.Compare(AccountKey(comparison), comparison.PopulationHash);
        var explanation = Assert.IsType<PostedBalanceExplanationDto>(result.Explanation);
        Assert.Equal(1000m, explanation.PriorBalance);
        Assert.Equal(1120m, explanation.CurrentBalance);
        Assert.Equal(100m, explanation.ClassifiedChange);
        Assert.Equal(20m, explanation.UnclassifiedChange);
        Assert.Equal(comparison.PopulationHash, explanation.PopulationHash);
        // Each observation supplies both windows. The explanation uses the verified pair.
        _ = fixture.Journals.Received(2).QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>());
        _ = fixture.Journals.Received(2).QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: BookId), Arg.Any<CancellationToken>());
        Assert.All(fixture.Journals.ReceivedCalls(), call => Assert.Contains(call.GetMethodInfo().Name,
            new[] { nameof(ILedgerJournalStore.GetPeriodAsync), nameof(ILedgerJournalStore.ListPeriodsAsync), nameof(ILedgerJournalStore.QueryAsync) }));
    }

    [Fact]
    public async Task ProjectionCannotSubstituteRuleEvidenceUnderTheVerifiedFingerprint()
    {
        var fixture = new Fixture([Record(100m), Record(50m, prior: true)]);
        var comparison = await fixture.Compare();

        var result = await fixture.Compare(AccountKey(comparison), comparison.PopulationHash, projection: rows =>
        {
            if (rows is IList<LedgerJournalEntryRecord> list)
                Assert.Throws<NotSupportedException>(() => list[0] = rows[0] with { RuleVersion = "substituted" });
            return Project(rows);
        });

        Assert.Equal("Ready", result.Explanation!.Status);
        Assert.Equal("1", Assert.Single(result.Explanation.Entries).RuleVersion);
    }

    [Theory]
    [InlineData("classification")]
    [InlineData("evidence")]
    [InlineData("source-event")]
    [InlineData("rule")]
    public async Task EqualAmountsWithChangedProvenanceInvalidateTheViewedPopulation(string change)
    {
        var fixture = new Fixture([Record(1000m, "Opening", prior: true), Record(100m)]);
        var original = await fixture.Compare();
        var source = fixture.Sources[1];
        var metadata = source.Entry.Metadata;
        if (change == "classification")
            metadata = metadata with { ActivityType = "DifferentRetainedClassification" };
        if (change == "evidence")
            metadata = metadata with { EvidenceReferences = metadata.EvidenceReferences.Select(item => item with { ContentHash = new string('b', 64) }).ToArray() };
        fixture.Sources[1] = source with
        {
            Entry = new JournalEntry(source.Entry.JournalEntryId, source.Entry.Timestamp, source.Entry.Description, source.Entry.Lines, metadata),
            SourceEventId = change == "source-event" ? Guid.NewGuid() : source.SourceEventId,
            RuleVersion = change == "rule" ? "2" : source.RuleVersion
        };
        var updated = await fixture.Compare(AccountKey(original), original.PopulationHash);
        Assert.Equal(original.Lines.Single(line => line.AccountName == "Selected account").CurrentBalance,
            updated.Lines.Single(line => line.AccountName == "Selected account").CurrentBalance);
        Assert.NotEqual(original.PopulationHash, updated.PopulationHash);
        Assert.Equal("StalePopulation", updated.Explanation!.Status);
        Assert.Null(updated.Explanation.CurrentBalance);
        Assert.Null(updated.Explanation.ExplanationHash);
        Assert.Empty(updated.Explanation.Entries);
    }

    [Fact]
    public async Task ChangedCutoffOrMeasureCannotReuseAnEarlierExplanationFingerprint()
    {
        var fixture = new Fixture([Record(100m, prior: true), Record(20m)]);
        var original = await fixture.Compare();
        var otherMeasure = await fixture.Compare(AccountKey(original), original.PopulationHash, PostedComparisonMeasureDto.Movements);
        Assert.Equal("StalePopulation", otherMeasure.Explanation!.Status);
        var otherCutoff = await fixture.Service.GetAsync("tenant", "company", BookId, CurrentPeriodId, PriorPeriodId,
            Cutoff.AddMinutes(1), null, Project, measure: PostedComparisonMeasureDto.ClosingBalances,
            explainAccountKey: AccountKey(original), expectedPopulationHash: original.PopulationHash);
        Assert.Equal("StalePopulation", otherCutoff.Explanation!.Status);
    }

    [Theory]
    [InlineData(null, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", null)]
    [InlineData("", "")]
    [InlineData("not-an-account-key", "not-a-source-hash")]
    public async Task ExplanationSelectorsAreAnExactPairBeforeAnySourceRead(string? key, string? hash)
    {
        var fixture = new Fixture([]);
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Compare(key, hash));
        Assert.Empty(fixture.Journals.ReceivedCalls());
    }

    [Fact]
    public async Task UnknownAccountCannotReturnAnotherRowsExplanation()
    {
        var fixture = new Fixture([Record(100m, prior: true), Record(20m)]);
        var original = await fixture.Compare();
        var result = await fixture.Compare(new string('a', 64), original.PopulationHash);
        Assert.Equal("Unavailable", result.Explanation!.Status);
        Assert.Null(result.Explanation.CurrentBalance);
    }

    [Fact]
    public async Task CancellationDoesNotReadOrMutateSourceRecords()
    {
        var fixture = new Fixture([]);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => fixture.Service.GetAsync("tenant", "company",
            BookId, CurrentPeriodId, PriorPeriodId, Cutoff, null, Project, cancellation.Token));
        Assert.Empty(fixture.Journals.ReceivedCalls());
    }

    [Fact]
    public void CanonicalSecurityIdentitySurvivesTickerRenameButNeverCombinesDifferentSecurities()
    {
        var identity = Guid.NewGuid();
        var current = Project([Record(120m, securityId: identity, symbol: "NEW")]);
        var prior = Project([Record(100m, prior: true, securityId: identity, symbol: "OLD")]);
        var same = PostedPeriodComparisonService.CompareLines(current, prior);
        var renamed = Assert.Single(same, row => row.AccountName == "Selected account");
        Assert.Equal(identity, renamed.SecurityId);
        Assert.Equal(20m, renamed.Change);
        Assert.Equal("NEW", renamed.Symbol);
        var other = Project([Record(10m, securityId: Guid.NewGuid(), symbol: "NEW")]);
        var distinct = PostedPeriodComparisonService.CompareLines(current.Concat(other).ToArray(), prior);
        Assert.Equal(2, distinct.Count(row => row.AccountName == "Selected account"));
        var legacy = Project([Record(10m, symbol: "NEW")]);
        Assert.Equal(2, PostedPeriodComparisonService.CompareLines(current.Concat(legacy).ToArray(), prior)
            .Count(row => row.AccountName == "Selected account"));
    }

    [Fact]
    public void FinancialAccountsAndDimensionsStayDistinctWhileAccountCaseMatchesLedgerIdentity()
    {
        var current = Project([Record(120m, accountId: "ACCOUNT-A")]);
        var prior = Project([Record(100m, prior: true, accountId: "account-a")]);
        Assert.Equal(20m, Assert.Single(PostedPeriodComparisonService.CompareLines(current, prior),
            row => row.AccountName == "Selected account").Change);
        var other = Project([Record(10m, accountId: "account-b")]);
        Assert.Equal(2, PostedPeriodComparisonService.CompareLines(current.Concat(other).ToArray(), prior)
            .Count(row => row.AccountName == "Selected account"));
        var dimensioned = current.Select(journal => journal with
        { Lines = journal.Lines.Select(line => line with { Dimensions = new(EntityId: "entity-b") }).ToArray() }).ToArray();
        Assert.Equal(2, PostedPeriodComparisonService.CompareLines(dimensioned, prior)
            .Count(row => row.AccountName == "Selected account"));
    }

    private sealed class Fixture
    {
        public ILedgerJournalStore Journals { get; } = Substitute.For<ILedgerJournalStore>();
        public List<LedgerJournalEntryRecord> Sources { get; }
        public PostedPeriodComparisonService Service { get; }

        public Fixture(IReadOnlyList<LedgerJournalEntryRecord> records)
        {
            Sources = records.ToList();
            var books = Substitute.For<ILedgerBookService>();
            books.GetBookAsync(BookId, Arg.Any<CancellationToken>()).Returns(new LedgerBookDto(BookId, "synthetic-fund",
                Guid.NewGuid(), FundStructureNodeKindDto.Account, "Synthetic book", "USD", Cutoff, Cutoff));
            var tenancy = Substitute.For<IFundProfileTenancyRegistry>();
            tenancy.ResolveAsync("synthetic-fund", Arg.Any<CancellationToken>()).Returns(new FundProfileOwnership("synthetic-fund", "tenant", "company"));
            var prior = Period(PriorPeriodId, 2);
            var current = Period(CurrentPeriodId, 3);
            Journals.GetPeriodAsync(PriorPeriodId, Arg.Any<CancellationToken>()).Returns(prior);
            Journals.GetPeriodAsync(CurrentPeriodId, Arg.Any<CancellationToken>()).Returns(current);
            Journals.ListPeriodsAsync(BookId, null, null, null, Arg.Any<CancellationToken>()).Returns([prior, current]);
            Journals.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>()).Returns(call =>
            {
                var query = call.ArgAt<LedgerJournalEntryQuery>(0);
                return Sources.Where(row => query.PeriodId is null || row.PeriodId == query.PeriodId).ToArray();
            });
            Service = new(Journals, books, tenancy);
        }

        public Task<PostedPeriodComparisonDto> Compare(string? key = null, string? hash = null,
            PostedComparisonMeasureDto measure = PostedComparisonMeasureDto.ClosingBalances,
            Func<IReadOnlyList<LedgerJournalEntryRecord>, IReadOnlyList<LedgerJournalEntryDto>>? projection = null)
            => Service.GetAsync("tenant", "company", BookId, CurrentPeriodId, PriorPeriodId, Cutoff, null, projection ?? Project,
                measure: measure, explainAccountKey: key, expectedPopulationHash: hash);

        private static LedgerAccountingPeriod Period(Guid id, int month)
            => new(id, BookId, 2026, month, $"2026-{month:D2}", new(2026, month, 1),
                new(2026, month, DateTime.DaysInMonth(2026, month)), "HardClosed", Cutoff.AddMonths(-3), Cutoff, 1);
    }
}
