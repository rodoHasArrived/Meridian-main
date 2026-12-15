using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Services;
using NSubstitute;

namespace Meridian.Tests.Ui;

public sealed class PostedPeriodComparisonTests
{
    private static readonly DateTimeOffset Cutoff = new(2026, 3, 15, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid BookId = Guid.NewGuid();

    [Fact]
    public void OpenPeriodUsesEquivalentElapsedDaysAndNeverTheFullPriorMonth()
    {
        var current = Period(3, 31, "Open");
        var baseline = Period(2, 28, "HardClosed");
        var result = PostedPeriodComparisonService.SelectWindows(current, baseline, Cutoff);
        Assert.Null(result.Reason);
        Assert.Equal(new DateOnly(2026, 3, 15), result.Current.RangeEnd);
        Assert.Equal(new DateOnly(2026, 2, 15), result.Baseline!.RangeEnd);
        Assert.True(result.Baseline.IsPartial);
    }

    [Fact]
    public void ShortPriorPeriodRefusesEquivalentIntervalInsteadOfTruncating()
    {
        var result = PostedPeriodComparisonService.SelectWindows(Period(3, 31, "Open"), Period(2, 28, "HardClosed"), Cutoff.AddDays(15));
        Assert.NotNull(result.Reason);
        Assert.Null(result.Baseline);
    }

    [Fact]
    public void CompletedPeriodsUseTheirOwnDeclaredBoundaries()
    {
        var result = PostedPeriodComparisonService.SelectWindows(Period(3, 31, "HardClosed"), Period(2, 28, "HardClosed"), Cutoff.AddMonths(1));
        Assert.Null(result.Reason);
        Assert.Equal(new DateOnly(2026, 3, 31), result.Current.RangeEnd);
        Assert.Equal(new DateOnly(2026, 2, 28), result.Baseline!.RangeEnd);
        Assert.False(result.Current.IsPartial);
    }

    [Fact]
    public void DeltasUseTheSharedNaturalBalanceKernelAndNeverFakePercentOnZero()
    {
        var current = JournalDto(new("Cash", "Asset", 120m, 0m), new("Liability", "Liability", 0m, 80m), new("New", "Asset", 20m, 0m));
        var prior = JournalDto(new("Cash", "Asset", 100m, 0m), new("Liability", "Liability", 0m, 50m));
        var lines = PostedPeriodComparisonService.CompareLines([current], [prior]);
        var liability = Assert.Single(lines, line => line.AccountName == "Liability");
        Assert.Equal(80m, liability.CurrentBalance);
        Assert.Equal(30m, liability.Change);
        Assert.Equal(60m, liability.PercentChange);
        Assert.Null(Assert.Single(lines, line => line.AccountName == "New").PercentChange);
    }

    [Fact]
    public void RequestedDimensionsRemainSeparateAndExactDecimalsArePreserved()
    {
        var first = new LedgerJournalEntryLineDto(Guid.NewGuid(), Guid.NewGuid(), Cutoff, "Cash", "Asset", null, "bank-a",
            9007199254740993.01m, 0m, "Posted cash", new(EntityId: "entity-a"));
        var second = first with { EntryId = Guid.NewGuid(), Debit = 0.02m, Dimensions = new(EntityId: "entity-b") };
        var journal = JournalDto() with { Lines = [first, second] };
        var lines = PostedPeriodComparisonService.CompareLines([journal], []);
        Assert.Equal(2, lines.Count);
        Assert.Equal(9007199254740993.01m, Assert.Single(lines, line => line.Dimensions!.EntityId == "entity-a").Change);
    }

    [Fact]
    public async Task MissingPriorPeriodReturnsUnavailableWithoutNumericRows()
    {
        var fixture = new Fixture();
        var result = await fixture.Service.GetAsync("tenant", "company", BookId, fixture.Current.PeriodId, null,
            Cutoff, null, _ => []);
        Assert.Equal("Unavailable", result.Status);
        Assert.Null(result.Baseline);
        Assert.Empty(result.Lines);
    }

    [Theory]
    [InlineData("foreign", "company")]
    [InlineData("tenant", "foreign")]
    public async Task BroadReadServiceCannotBypassRetainedTenantAndCompanyOwnership(string tenant, string company)
    {
        var fixture = new Fixture();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Service.GetAsync(tenant, company,
            BookId, fixture.Current.PeriodId, null, Cutoff, null, _ => []));
        _ = fixture.Journals.DidNotReceive().QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ForeignBaselineIsRejectedBeforeReadingItsJournalPopulation()
    {
        var fixture = new Fixture();
        var foreign = Period(2, 28, "HardClosed") with { LedgerBookId = Guid.NewGuid() };
        fixture.Journals.GetPeriodAsync(foreign.PeriodId, Arg.Any<CancellationToken>()).Returns(foreign);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Service.GetAsync("tenant", "company", BookId,
            fixture.Current.PeriodId, foreign.PeriodId, Cutoff, null, _ => []));
    }

    [Theory]
    [InlineData("book")]
    [InlineData("current")]
    [InlineData("baseline")]
    public async Task MismatchedReturnedSourceIdentityCannotAuthorizeAnotherRequestedBookOrPeriod(string variation)
    {
        var fixture = new Fixture();
        var baseline = Period(2, 28, "HardClosed");
        fixture.Journals.GetPeriodAsync(baseline.PeriodId, Arg.Any<CancellationToken>()).Returns(baseline);
        if (variation == "book")
            fixture.Books.GetBookAsync(BookId, Arg.Any<CancellationToken>()).Returns(new LedgerBookDto(
                Guid.NewGuid(), "fund", Guid.NewGuid(), FundStructureNodeKindDto.Account, "Different owned book", "USD", Cutoff, Cutoff));
        else if (variation == "current")
            fixture.Journals.GetPeriodAsync(fixture.Current.PeriodId, Arg.Any<CancellationToken>())
                .Returns(fixture.Current with { PeriodId = Guid.NewGuid() });
        else
            fixture.Journals.GetPeriodAsync(baseline.PeriodId, Arg.Any<CancellationToken>())
                .Returns(baseline with { PeriodId = Guid.NewGuid() });
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Service.GetAsync("tenant", "company", BookId,
            fixture.Current.PeriodId, baseline.PeriodId, Cutoff, null, _ => []));
        _ = fixture.Journals.DidNotReceive().QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true, "USD")]
    [InlineData(false, "EUR")]
    public async Task IncompatiblePoliciesOrFunctionalCurrenciesNeverProduceComparisonTotals(bool differentPolicy, string currency)
    {
        var fixture = new Fixture();
        var prior = Period(2, 28, "HardClosed");
        fixture.Journals.GetPeriodAsync(prior.PeriodId, Arg.Any<CancellationToken>()).Returns(prior);
        fixture.Journals.ListPeriodsAsync(BookId, null, null, null, Arg.Any<CancellationToken>()).Returns([fixture.Current, prior]);
        var journalId = Guid.NewGuid();
        var posted = Cutoff.AddDays(-1);
        var rawLines = new[]
        {
            new LedgerEntry(Guid.NewGuid(), journalId, posted, new("Cash", LedgerAccountType.Asset), 100m, 0m, "Retained posting",
                currency: new(currency, currency, 100m, 0m, 1m)),
            new LedgerEntry(Guid.NewGuid(), journalId, posted, new("Capital", LedgerAccountType.Equity), 0m, 100m, "Retained posting",
                currency: new(currency, currency, 0m, 100m, 1m))
        };
        var record = new LedgerJournalEntryRecord(new JournalEntry(journalId, posted, "Retained posting", rawLines),
            Guid.NewGuid(), fixture.Current.PeriodId, null, null, 1, posted,
            AccountingPolicyVersion: differentPolicy ? "different-v2" : "legacy-v1");
        fixture.Journals.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => { var query = callInfo.ArgAt<LedgerJournalEntryQuery>(0); return query.PeriodId == fixture.Current.PeriodId ? [record] : []; });
        var projected = JournalDto() with
        {
            JournalEntryId = journalId,
            PeriodId = fixture.Current.PeriodId,
            Lines = rawLines.Select(line => new LedgerJournalEntryLineDto(line.EntryId, journalId, posted,
                line.Account.Name, line.Account.AccountType.ToString(), null, null, line.Debit, line.Credit, line.Description)).ToArray()
        };
        var result = await fixture.Service.GetAsync("tenant", "company", BookId, fixture.Current.PeriodId, null,
            Cutoff, null, records => records.Count > 0 ? [projected] : []);
        Assert.Equal("Incompatible", result.Status);
        Assert.Empty(result.Lines);
    }

    [Fact]
    public async Task MultiBasisPeriodsCompareOnlyTheExplicitSelectedBasis_DefaultingToBookBasis()
    {
        var fixture = new Fixture();
        var prior = Period(2, 28, "HardClosed");
        fixture.Journals.GetPeriodAsync(prior.PeriodId, Arg.Any<CancellationToken>()).Returns(prior);
        fixture.Journals.ListPeriodsAsync(BookId, null, null, null, Arg.Any<CancellationToken>()).Returns([fixture.Current, prior]);
        var currentRecords = new[] { Record(fixture.Current, 100m, AccountingBasisKindDto.Primary), Record(fixture.Current, 70m, AccountingBasisKindDto.Gaap) };
        var priorRecords = new[] { Record(prior, 40m, AccountingBasisKindDto.Primary), Record(prior, 50m, AccountingBasisKindDto.Gaap) };
        fixture.Journals.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => { var query = callInfo.ArgAt<LedgerJournalEntryQuery>(0); return query.PeriodId == fixture.Current.PeriodId ? currentRecords : priorRecords; });
        foreach (var (basis, currentAmount, priorAmount) in new[]
                 {
                     (AccountingBasisKindDto.Primary, 100m, 40m), (AccountingBasisKindDto.Gaap, 70m, 50m)
                 })
        {
            var result = await fixture.Service.GetAsync("tenant", "company", BookId, fixture.Current.PeriodId, null,
                Cutoff, null, Project, accountingBasis: basis);
            Assert.Equal("Ready", result.Status);
            Assert.Equal(basis, result.AccountingBasis);
            var cash = Assert.Single(result.Lines, line => line.AccountName == "Cash");
            Assert.Equal(currentAmount, cash.CurrentBalance);
            Assert.Equal(priorAmount, cash.PriorBalance);
            Assert.Equal(currentAmount - priorAmount, cash.Change);
            Assert.Single(result.CurrentJournalIds);
            Assert.Single(result.BaselineJournalIds);
        }
        var defaultResult = await fixture.Service.GetAsync("tenant", "company", BookId, fixture.Current.PeriodId, null,
            Cutoff, null, Project);
        Assert.Equal(AccountingBasisKindDto.Primary, defaultResult.AccountingBasis);
        Assert.Equal(100m, Assert.Single(defaultResult.Lines, line => line.AccountName == "Cash").CurrentBalance);
    }

    [Fact]
    public void DirectAggregationAlsoRefusesMixedAccountingBases()
    {
        var current = JournalDto(new Line("Cash", "Asset", 100m, 0m));
        var prior = JournalDto(new Line("Cash", "Asset", 50m, 0m)) with { AccountingBasis = AccountingBasisKindDto.Gaap };
        Assert.Throws<InvalidDataException>(() => PostedPeriodComparisonService.CompareLines([current], [prior]));
    }

    [Fact]
    public async Task MissingPriorBasisCannotMasqueradeAsAZeroBaseline()
    {
        var fixture = new Fixture();
        var prior = Period(2, 28, "HardClosed");
        fixture.Journals.GetPeriodAsync(prior.PeriodId, Arg.Any<CancellationToken>()).Returns(prior);
        fixture.Journals.ListPeriodsAsync(BookId, null, null, null, Arg.Any<CancellationToken>()).Returns([fixture.Current, prior]);
        var current = Record(fixture.Current, 70m, AccountingBasisKindDto.Gaap);
        var priorPrimary = Record(prior, 40m, AccountingBasisKindDto.Primary);
        fixture.Journals.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => { var query = callInfo.ArgAt<LedgerJournalEntryQuery>(0); return query.PeriodId == fixture.Current.PeriodId ? [current] : [priorPrimary]; });
        var result = await fixture.Service.GetAsync("tenant", "company", BookId, fixture.Current.PeriodId, null,
            Cutoff, null, Project, accountingBasis: AccountingBasisKindDto.Gaap);
        Assert.Equal("Unavailable", result.Status);
        Assert.Empty(result.Lines);
    }

    [Fact]
    public async Task ClosingBalancesAccumulateEarlierPeriodsAndCompareAgainstThePriorClose()
    {
        var fixture = new Fixture();
        var january = Period(1, 31, "HardClosed");
        var february = Period(2, 28, "HardClosed");
        var books = BookWith(fixture, january, february);
        books.Add(RecordOn(january, 10, 100m));
        books.Add(RecordOn(february, 10, 40m));
        books.Add(RecordOn(fixture.Current, 10, 25m));

        var balances = await fixture.Service.GetAsync("tenant", "company", BookId, fixture.Current.PeriodId, null,
            Cutoff, null, Project, measure: PostedComparisonMeasureDto.ClosingBalances);

        Assert.Equal("Ready", balances.Status);
        Assert.Equal(PostedComparisonMeasureDto.ClosingBalances, balances.Measure);
        var cash = Assert.Single(balances.Lines, line => line.AccountName == "Cash");
        Assert.Equal(165m, cash.CurrentBalance);   // January + February + March to the cutoff
        Assert.Equal(140m, cash.PriorBalance);     // February close: January + February
        Assert.Equal(25m, cash.Change);
        var capital = Assert.Single(balances.Lines, line => line.AccountName == "Capital");
        Assert.Equal(165m, capital.CurrentBalance);
        // Point-in-time: the baseline is the full prior close, the current side stops at the cutoff.
        Assert.Equal(february.EndDate, balances.Baseline!.RangeEnd);
        Assert.False(balances.Baseline.IsPartial);
        Assert.True(balances.Current.IsPartial);
        Assert.Equal(3, balances.CurrentJournalIds.Count);
        Assert.Equal(2, balances.BaselineJournalIds.Count);
        _ = fixture.Journals.Received(2).QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: BookId), Arg.Any<CancellationToken>());

        // The same population as movements is each period's activity, not its balance.
        fixture.Journals.ClearReceivedCalls();
        var movements = await fixture.Service.GetAsync("tenant", "company", BookId, fixture.Current.PeriodId, null,
            Cutoff, null, Project);
        Assert.Equal(PostedComparisonMeasureDto.Movements, movements.Measure);
        var cashMovement = Assert.Single(movements.Lines, line => line.AccountName == "Cash");
        Assert.Equal(25m, cashMovement.CurrentBalance);
        Assert.Equal(40m, cashMovement.PriorBalance);
        Assert.NotEqual(balances.PopulationHash, movements.PopulationHash);
        _ = fixture.Journals.Received(4).QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>());
        foreach (var window in new[] { movements.Current, movements.Baseline! })
        {
            _ = fixture.Journals.Received(2).QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: BookId,
                PeriodId: window.PeriodId, EffectiveFrom: window.RangeStart, EffectiveTo: window.RangeEnd), Arg.Any<CancellationToken>());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClosingBalancesRequireTwoConsecutiveMatchingBookReadsWithinThreeObservations(bool settles)
    {
        var fixture = new Fixture();
        var prior = Period(2, 28, "HardClosed");
        BookWith(fixture, prior);
        var current = RecordOn(fixture.Current, 5, 25m);
        var opening = RecordOn(prior, 10, 40m);
        IReadOnlyList<LedgerJournalEntryRecord> first = [current];
        IReadOnlyList<LedgerJournalEntryRecord> second = [current, opening];
        fixture.Journals.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: BookId), Arg.Any<CancellationToken>())
            .Returns(first, second, settles ? second : first);

        var result = await fixture.Service.GetAsync("tenant", "company", BookId, fixture.Current.PeriodId, null,
            Cutoff, null, Project, measure: PostedComparisonMeasureDto.ClosingBalances);

        _ = fixture.Journals.Received(3).QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>());
        if (settles)
        {
            Assert.Equal("Ready", result.Status);
            var cash = Assert.Single(result.Lines, line => line.AccountName == "Cash");
            Assert.Equal(65m, cash.CurrentBalance);
            Assert.Equal(40m, cash.PriorBalance);
            Assert.Equal(opening.Entry.JournalEntryId, Assert.Single(result.BaselineJournalIds));
        }
        else
        {
            Assert.Equal("Unavailable", result.Status);
            Assert.Contains("changing", result.Reason);
            Assert.Empty(result.Lines);
            Assert.Null(result.PopulationHash);
        }
    }

    [Fact]
    public async Task ClosingBalancesCheckAllBasesForStabilityButFingerprintOnlyTheSelectedBasisForTheViewer()
    {
        var fixture = new Fixture();
        var prior = Period(2, 28, "HardClosed");
        var records = BookWith(fixture, prior);
        records.Add(RecordOn(prior, 1, 40m));
        records.Add(RecordOn(fixture.Current, 2, 25m));
        var primary = await fixture.Service.GetAsync("tenant", "company", BookId, fixture.Current.PeriodId, null,
            Cutoff, null, Project, measure: PostedComparisonMeasureDto.ClosingBalances);
        Assert.NotNull(primary.PopulationHash);

        fixture.Journals.ClearReceivedCalls();
        var other = Record(prior, 30m, AccountingBasisKindDto.Gaap);
        IReadOnlyList<LedgerJournalEntryRecord> first = [.. records, other];
        IReadOnlyList<LedgerJournalEntryRecord> updated = [.. records, other with { RuleVersion = "revised" }];
        fixture.Journals.QueryAsync(new LedgerJournalEntryQuery(LedgerBookId: BookId), Arg.Any<CancellationToken>())
            .Returns(first, updated, updated);

        var result = await fixture.Service.GetAsync("tenant", "company", BookId, fixture.Current.PeriodId, null,
            Cutoff, null, Project, measure: PostedComparisonMeasureDto.ClosingBalances);

        _ = fixture.Journals.Received(3).QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>());
        Assert.Equal(primary.PopulationHash, result.PopulationHash);
    }

    [Fact]
    public async Task ClosingWindowsPreserveSequenceTiesAndApplyEffectiveDatesOnlyWithinTheirOwnPeriod()
    {
        var fixture = new Fixture();
        var prior = Period(2, 28, "HardClosed");
        var records = BookWith(fixture, prior);
        var first = RecordOn(prior, 1, 40m) with { GlobalSequence = 2 };
        var tied = RecordOn(prior, 2, 10m) with { GlobalSequence = 2 };
        // Posted to February, effective in March. Inherited by March, outside February's own cutoff.
        var carried = RecordOn(prior, 29, 5m) with { GlobalSequence = 1 };
        var unknown = RecordOn(prior, 3, 900m) with { CreatedAt = Cutoff.AddTicks(1) };
        records.AddRange([first, tied, carried, unknown]);
        var projections = new List<LedgerJournalEntryRecord[]>();

        var result = await fixture.Service.GetAsync("tenant", "company", BookId, fixture.Current.PeriodId, null,
            Cutoff, null, rows =>
            {
                projections.Add(rows.ToArray());
                return Project(rows);
            }, measure: PostedComparisonMeasureDto.ClosingBalances);

        Assert.Equal("Ready", result.Status);
        Assert.Collection(projections,
            rows => Assert.Equal(new[] { carried, first, tied }, rows),
            rows => Assert.Equal(new[] { first, tied }, rows));
    }

    [Fact]
    public async Task ClosingBalancesRejectDuplicateSourcesEvenBeyondTheKnowledgeCutoff()
    {
        var fixture = new Fixture();
        var prior = Period(2, 28, "HardClosed");
        var records = BookWith(fixture, prior);
        var original = RecordOn(prior, 1, 40m);
        records.Add(original);
        records.Add(original with { PeriodId = fixture.Current.PeriodId, CreatedAt = Cutoff.AddTicks(1) });

        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Service.GetAsync("tenant", "company", BookId,
            fixture.Current.PeriodId, null, Cutoff, null, Project, measure: PostedComparisonMeasureDto.ClosingBalances));
    }

    [Theory]
    [InlineData("book")]
    [InlineData("current")]
    [InlineData("baseline")]
    public async Task StableClosingJournalsCannotOverrideChangedBookOrPeriodMetadata(string changed)
    {
        var fixture = new Fixture();
        var prior = Period(2, 28, "HardClosed");
        BookWith(fixture, prior).Add(RecordOn(prior, 1, 40m));
        if (changed == "book")
        {
            var book = new LedgerBookDto(BookId, "fund", Guid.NewGuid(), FundStructureNodeKindDto.Account,
                "Posted book", "USD", Cutoff, Cutoff);
            fixture.Books.GetBookAsync(BookId, Arg.Any<CancellationToken>()).Returns(book, book with { BaseCurrency = "EUR" });
            fixture.Books.GetBookAsOfAsync(BookId, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns(book, book with { BaseCurrency = "EUR" });
        }
        else
        {
            var period = changed == "current" ? fixture.Current : prior;
            fixture.Journals.GetPeriodAsync(period.PeriodId, Arg.Any<CancellationToken>())
                .Returns(period, period with { Version = period.Version + 1 });
        }

        var result = await fixture.Service.GetAsync("tenant", "company", BookId, fixture.Current.PeriodId, prior.PeriodId,
            Cutoff, null, Project, measure: PostedComparisonMeasureDto.ClosingBalances);

        Assert.Equal("Unavailable", result.Status);
        Assert.Contains("changed during comparison", result.Reason);
        Assert.Empty(result.Lines);
        Assert.Null(result.PopulationHash);
    }

    [Fact]
    public async Task ClosingBalancesExcludeOpenPeriodPostingsAfterTheCutoff()
    {
        var fixture = new Fixture();
        var february = Period(2, 28, "HardClosed");
        var books = BookWith(fixture, february);
        books.Add(RecordOn(february, 10, 40m));
        books.Add(RecordOn(fixture.Current, 5, 25m));
        books.Add(RecordOn(fixture.Current, 25, 900m)); // March 26: after the March 15 cutoff

        var result = await fixture.Service.GetAsync("tenant", "company", BookId, fixture.Current.PeriodId, null,
            Cutoff, null, Project, measure: PostedComparisonMeasureDto.ClosingBalances);

        Assert.Equal("Ready", result.Status);
        Assert.Equal(65m, Assert.Single(result.Lines, line => line.AccountName == "Cash").CurrentBalance);
    }

    [Fact]
    public async Task ClosingBalancesRefusePostingsOutsideTheBooksPeriodsInsteadOfGuessing()
    {
        var fixture = new Fixture();
        var february = Period(2, 28, "HardClosed");
        var books = BookWith(fixture, february);
        books.Add(RecordOn(february, 10, 40m));
        books.Add(RecordOn(Period(1, 31, "HardClosed"), 10, 100m)); // its period is not one of this book's

        var result = await fixture.Service.GetAsync("tenant", "company", BookId, fixture.Current.PeriodId, null,
            Cutoff, null, Project, measure: PostedComparisonMeasureDto.ClosingBalances);

        Assert.Equal("Unavailable", result.Status);
        Assert.Contains("not assigned to an accounting period", result.Reason);
        Assert.Empty(result.Lines);
        Assert.Null(result.PopulationHash);
    }

    [Theory]
    [InlineData("measure", "ClosingBalances", false)]
    [InlineData("measure", "Movements", false)]
    [InlineData("baselinePeriodId", "00000000-0000-0000-0000-000000000001", false)]
    [InlineData("notAComparisonKey", "x", true)]
    public void ComparisonQueryAcceptsTheMeasureSelectorAndStillRefusesUnknownKeys(string key, string value, bool unsupported)
    {
        var check = typeof(Meridian.Ui.Shared.Endpoints.LedgerEndpoints).GetMethod("HasUnsupportedComparisonQuery",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var query = new Microsoft.AspNetCore.Http.QueryCollection(
            new Dictionary<string, Microsoft.Extensions.Primitives.StringValues> { [key] = value });
        Assert.Equal(unsupported, (bool)check.Invoke(null, [query])!);
    }

    /// <summary>Registers the book's periods and answers queries from one retained record list.</summary>
    private static List<LedgerJournalEntryRecord> BookWith(Fixture fixture, params LedgerAccountingPeriod[] earlier)
    {
        var records = new List<LedgerJournalEntryRecord>();
        foreach (var period in earlier)
            fixture.Journals.GetPeriodAsync(period.PeriodId, Arg.Any<CancellationToken>()).Returns(period);
        fixture.Journals.ListPeriodsAsync(BookId, null, null, null, Arg.Any<CancellationToken>())
            .Returns([fixture.Current, .. earlier]);
        fixture.Journals.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                var query = callInfo.ArgAt<LedgerJournalEntryQuery>(0);
                return query.PeriodId is { } periodId
                ? records.Where(record => record.PeriodId == periodId).ToArray()
                : records.ToArray();
            });
        return records;
    }

    private static LedgerJournalEntryRecord RecordOn(LedgerAccountingPeriod period, int dayOffset, decimal amount)
    {
        var journalId = Guid.NewGuid();
        var posted = new DateTimeOffset(period.StartDate.AddDays(dayOffset).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var lines = new[]
        {
            new LedgerEntry(Guid.NewGuid(), journalId, posted, new("Cash", LedgerAccountType.Asset), amount, 0m, "Retained posting"),
            new LedgerEntry(Guid.NewGuid(), journalId, posted, new("Capital", LedgerAccountType.Equity), 0m, amount, "Retained posting")
        };
        return new(new JournalEntry(journalId, posted, "Retained posting", lines), Guid.NewGuid(), period.PeriodId,
            null, null, posted.Ticks, posted, AccountingBasis: AccountingBasisKindDto.Primary);
    }

    private static LedgerJournalEntryRecord Record(LedgerAccountingPeriod period, decimal amount, AccountingBasisKindDto basis)
    {
        var journalId = Guid.NewGuid();
        var posted = new DateTimeOffset(period.StartDate.AddDays(13).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        const string description = "Retained basis posting";
        var lines = new[]
        {
            new LedgerEntry(Guid.NewGuid(), journalId, posted, new("Cash", LedgerAccountType.Asset), amount, 0m, description),
            new LedgerEntry(Guid.NewGuid(), journalId, posted, new("Capital", LedgerAccountType.Equity), 0m, amount, description)
        };
        return new(new JournalEntry(journalId, posted, description, lines), Guid.NewGuid(), period.PeriodId,
            null, null, (int)basis + 1, posted, AccountingBasis: basis);
    }

    private static IReadOnlyList<LedgerJournalEntryDto> Project(IReadOnlyList<LedgerJournalEntryRecord> records)
        => records.Select(record => new LedgerJournalEntryDto(record.Entry.JournalEntryId, record.PeriodId,
            BookId, record.AggregateId, null, null, record.GlobalSequence, record.CreatedAt, record.Entry.Timestamp,
            record.Entry.Description, record.Entry.Lines.Sum(line => line.Debit), record.Entry.Lines.Sum(line => line.Credit), true,
            record.Entry.Lines.Select(line => new LedgerJournalEntryLineDto(line.EntryId, line.JournalEntryId, line.Timestamp,
                line.Account.Name, line.Account.AccountType.ToString(), null, null, line.Debit, line.Credit, line.Description)).ToArray(),
            record.AccountingBasis, record.AccountingPolicyId, record.AccountingPolicyVersion)).ToArray();

    private static LedgerAccountingPeriod Period(int month, int end, string status)
        => new(Guid.NewGuid(), BookId, 2026, month, $"2026-{month:D2}", new(2026, month, 1), new(2026, month, end),
            status, Cutoff.AddMonths(-3), status == "Open" ? null : Cutoff.AddMonths(-1), 1);

    private sealed record Line(string Name, string Type, decimal Debit, decimal Credit);
    private static LedgerJournalEntryDto JournalDto(params Line[] lines)
    {
        var id = Guid.NewGuid();
        return new(id, Guid.NewGuid(), BookId, Guid.NewGuid(), null, null, 1, Cutoff, Cutoff, "Posted journal", 0, 0, true,
            lines.Select(line => new LedgerJournalEntryLineDto(Guid.NewGuid(), id, Cutoff, line.Name, line.Type,
                null, null, line.Debit, line.Credit, "Posted line")).ToArray());
    }

    private sealed class Fixture
    {
        public ILedgerJournalStore Journals { get; } = Substitute.For<ILedgerJournalStore>();
        public ILedgerBookService Books { get; } = Substitute.For<ILedgerBookService>();
        public LedgerAccountingPeriod Current { get; } = Period(3, 31, "Open");
        public PostedPeriodComparisonService Service { get; }
        public Fixture()
        {
            Books.GetBookAsync(BookId, Arg.Any<CancellationToken>()).Returns(new LedgerBookDto(
                BookId, "fund", Guid.NewGuid(), FundStructureNodeKindDto.Account, "Posted book", "USD", Cutoff, Cutoff));
            var tenancy = Substitute.For<IFundProfileTenancyRegistry>();
            tenancy.ResolveAsync("fund", Arg.Any<CancellationToken>()).Returns(new FundProfileOwnership("fund", "tenant", "company"));
            Journals.GetPeriodAsync(Current.PeriodId, Arg.Any<CancellationToken>()).Returns(Current);
            Journals.ListPeriodsAsync(BookId, null, null, null, Arg.Any<CancellationToken>()).Returns([Current]);
            Service = new(Journals, Books, tenancy);
        }
    }
}
