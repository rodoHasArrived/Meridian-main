using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Meridian.DataIntegration.Reconciliation;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.Reconciliation;

namespace Meridian.Tests.Reconciliation;

/// <summary>
/// Statements for dates the Security Master has no record of. Every bulk import and provider feed dates an
/// identifier from its load, so this is the normal case for a statement older than the load.
/// </summary>
public sealed partial class StatementSecurityIdentityTests
{
    private static readonly DateOnly Loaded = MonthEnd.AddDays(1);

    [Fact]
    public async Task IdentifiersLoadedAfterTheStatement_NameTheOnlySecurityRecordedWithThem()
    {
        var result = await RunAsync(Position("037833100"), Book("AAPL"), LoadedLater());

        result.Breaks.Should().BeEmpty();
        (await ArtifactAsync(result)).SecurityResolutions.Should().HaveCount(2).And.OnlyContain(item =>
            item.Status == "AssumedFromCurrentRecord" && item.SecurityId == Apple && item.RecordedFrom == Loaded);
    }

    [Fact]
    public async Task AssumedIdentity_ReplaysAsRetained_AfterTheSecurityMasterChanged()
    {
        var request = Request(await WriteAsync("assumed.csv", Position("037833100")));
        var interrupted = async () => await Workflow(Book("AAPL"), LoadedLater(), new FailOnce()).CreateAsync(request);
        await interrupted.Should().ThrowAsync<InvalidOperationException>();
        var contested = LoadedLater();
        contested.Claims.Add((SecurityIdentifierKind.Cusip, "037833100", MetaPlatforms, Loaded, null));

        var recovered = await Workflow(Book("AAPL"), contested).CreateAsync(request);

        recovered.Breaks.Should().BeEmpty("the retained comparison used the only record there was then");
        (await Workflow(Book("AAPL"), contested).PreviewMatchingAsync(recovered))!.AgreesWithRetainedRun.Should().BeFalse();
        (await Workflow(Book("AAPL"), LoadedLater()).PreviewMatchingAsync(recovered))!.AgreesWithRetainedRun.Should().BeTrue();
    }

    [Theory]
    [InlineData("several")]
    [InlineData("renamed")]
    [InlineData("ended")]
    public async Task LaterTickerRecord_IsNotUsed_WhenItMayNotReachBackThatFar(string record)
    {
        var master = LoadedLater();
        master.Claims.RemoveAll(claim => claim.Kind == SecurityIdentifierKind.Ticker);
        master.Claims.Add((SecurityIdentifierKind.Ticker, "AAPL", Apple, record == "ended" ? new DateOnly(2020, 1, 1) : Loaded, record == "ended" ? new DateOnly(2021, 1, 1) : null));
        if (record == "several")
            master.Claims.Add((SecurityIdentifierKind.Ticker, "AAPL", MetaPlatforms, Loaded.AddDays(30), null));
        if (record == "renamed")
            master.FollowAnotherValue.Add((SecurityIdentifierKind.Ticker, "AAPL"));

        var result = await RunAsync(Position("037833100"), Book("AAPL"), master);

        result.Breaks.Should().HaveCount(2).And.OnlyContain(item => item.Classification == null,
            "the identifier is recorded, so there is no missing mapping to add");
        result.Cases.Select(item => item.Rationale).Should().ContainSingle(text =>
            text.Contains("'AAPL' is recorded in the Security Master, but for no security on 2026-05-29"));
        (await ArtifactAsync(result)).SecurityResolutions!.Single(item => item.Identifier == "AAPL")
            .Should().Match<StatementSecurityResolution>(item => item.Status == "NotRecordedOnDate" && item.SecurityId == null);
    }

    [Theory]
    [InlineData("2026-04-20", "2026-05-10")]
    [InlineData("2026-05-10", "2026-04-20")]
    public async Task ReusedTicker_OutsideItsRecordedDates_DoesNotNameTheHolderOfAnotherDate(string refusedOn, string heldOn)
    {
        // XYZ changes hands on 1 May. Only one of its holders is recorded: the later one, which carried another
        // ticker before, or the earlier one, which gave it up that day.
        var (refused, held) = (DateOnly.Parse(refusedOn), DateOnly.Parse(heldOn));
        var master = new StubMaster();
        var laterHolder = refused < held;
        master.Claims.Add((SecurityIdentifierKind.Ticker, "XYZ", MetaPlatforms, laterHolder ? TickerReused : null, laterHolder ? null : TickerReused));
        if (laterHolder)
            master.FollowAnotherValue.Add((SecurityIdentifierKind.Ticker, "XYZ"));
        CanonicalStatementRow[] rows = [Row(1, refused), Row(2, held)];
        var book = new InternalReconciliationPopulations([Holding("i-1", refused), Holding("i-2", held)], [], []);

        var resolved = await StatementSecurityIdentity.ResolveAsync(master, rows, book, null, CancellationToken.None);
        var (compared, populations) = StatementSecurityIdentity.Apply(rows, book, resolved);

        resolved!.Single(item => item.AsOf == refused).Status.Should().Be("NotRecordedOnDate");
        resolved!.Single(item => item.AsOf == held).SecurityId.Should().Be(MetaPlatforms);
        // Each statement row still pairs with the book row that states the same text on the same date.
        compared.Select(row => row.Symbol).Should().Equal("XYZ", MetaPlatforms.ToString("D"));
        populations.Positions.Select(position => position.SecurityId).Should().Equal("XYZ", MetaPlatforms.ToString("D"));

        static CanonicalStatementRow Row(int number, DateOnly date)
            => new("run", number, "EXT-1", "XYZ", 1_250m, 42.50m, 53_125m, "position", date, "hash");
    }

    [Fact]
    public async Task HoldingStatedBeforeATickerChangedHands_IsNotPairedWithTheNewHolder()
    {
        var master = new StubMaster();
        master.Claims.Add((SecurityIdentifierKind.Ticker, "XYZ", MetaPlatforms, new DateOnly(2026, 5, 15), null));
        master.FollowAnotherValue.Add((SecurityIdentifierKind.Ticker, "XYZ"));

        var result = await RunAsync("EXT-1,XYZ,1250,42.50,53125,position,2026-05-04,,USD,,",
            new InternalReconciliationPopulations([Holding("i-1", MonthEnd)], [], []), master);

        result.Breaks.Should().HaveCount(2).And.OnlyContain(item => item.BreakCode == "POSITION_UNMATCHED");
        result.Cases.Should().ContainSingle(item => item.Rationale.Contains("'XYZ' is recorded in the Security Master, but for no security on 2026-05-04"));
    }

    [Theory]
    [InlineData("037833100", true)]
    [InlineData("US0378331005", false)]
    [InlineData("AAPL", false)]
    public async Task MatchThatReliedOnAnAssumedIdentity_SaysSo(string stated, bool assumed)
    {
        // The ticker and the ISIN are recorded for the statement date; the CUSIP only from its load.
        var master = Master();
        master.Claims.RemoveAll(claim => claim.Kind == SecurityIdentifierKind.Cusip);
        master.Claims.Add((SecurityIdentifierKind.Cusip, "037833100", Apple, Loaded, null));

        var result = await RunAsync(Position(stated), Book("AAPL"), master);

        result.Breaks.Should().BeEmpty();
        var explanation = (await ArtifactAsync(result)).MatchGroupAllocations!.Values.Should().ContainSingle().Which.Explanation;
        explanation.Should().Contain("Exact position match");
        explanation.StartsWith("Identity assumed: the Security Master records '037833100' for other dates only", StringComparison.Ordinal).Should().Be(assumed);
    }

    [Fact]
    public async Task SameTickerOnBothSides_ReliesOnNoAssumption()
    {
        var result = await RunAsync(Position("AAPL"), Book("AAPL"), LoadedLater());

        (await ArtifactAsync(result)).MatchGroupAllocations!.Values.Should().ContainSingle()
            .Which.Explanation.Should().NotContain("Identity assumed");
    }

    [Fact]
    public async Task SameTickerOnTwoDates_OneOfThemAssumed_SaysSo()
    {
        // The ticker is recorded from the book's date only, so the statement's row was read as Apple by assumption.
        var master = LoadedLater();
        var book = Book("AAPL");

        var result = await RunAsync(Position("AAPL"), book with { Positions = [.. book.Positions.Select(position => position with { AsOfDate = Loaded })] }, master);

        result.Breaks.Should().NotBeEmpty("the dates differ");
        (await ArtifactAsync(result)).CaseMatchEvidence!.Values.Should().Contain(evidence =>
            evidence.Explanation.StartsWith("Identity assumed: the Security Master records 'AAPL' for other dates only", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ContestedCusip_LoadedLater_IsNotGuessed()
    {
        var master = LoadedLater();
        master.Claims.Add((SecurityIdentifierKind.Cusip, "037833100", MetaPlatforms, Loaded, null));

        (await RunAsync(Position("037833100"), Book("AAPL"), master)).Breaks.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DuplicateMergedIntoItsSurvivor_IsOneSecurity(bool listsWindows)
    {
        var master = Master();
        master.ListsWindows = listsWindows;
        var duplicate = Guid.Parse("a0000000-0000-0000-0000-000000000009");
        master.Claims.Add((SecurityIdentifierKind.Cusip, "037833100", duplicate, null, null));
        master.Merged[duplicate] = Apple;

        (await RunAsync(Position("037833100"), Book("AAPL"), master)).Breaks.Should().BeEmpty();
    }

    [Fact]
    public async Task RetiredHolder_IsNotNamed_OnceAnotherSecurityIsRecordedWithTheTicker()
    {
        // Meta gave the ticker up long ago and nobody closed it; Apple is recorded with it from its load.
        var master = LoadedLater();
        master.Claims.Add((SecurityIdentifierKind.Ticker, "AAPL", MetaPlatforms, new DateOnly(2010, 1, 1), null));
        master.Retired[MetaPlatforms] = new DateOnly(2015, 1, 1);

        var result = await RunAsync(Position("AAPL"), Book("037833100"), master);

        var ticker = (await ArtifactAsync(result)).SecurityResolutions!.Single(item => item.Identifier == "AAPL");
        ticker.Status.Should().Be("NotRecordedOnDate");
        ticker.SecurityId.Should().BeNull();
        ticker.CandidateSecurityIds.Should().BeEquivalentTo([Apple, MetaPlatforms]);
        result.Cases.Should().Contain(item => item.Rationale.Contains("Ticker 'AAPL' is recorded in the Security Master, but for no security on 2026-05-29")
            && item.Rationale.Contains("recorded for 2 securities, first from 2010-01-01"));
    }

    [Fact]
    public async Task IdentifierOnlyTheRetiredDuplicateCarried_NamesTheSurvivor()
    {
        var master = Master();
        var duplicate = Guid.Parse("a0000000-0000-0000-0000-000000000009");
        master.Claims.RemoveAll(claim => claim.Kind == SecurityIdentifierKind.Cusip);
        master.Claims.Add((SecurityIdentifierKind.Cusip, "037833100", duplicate, null, null));
        master.Merged[duplicate] = Apple;

        (await RunAsync(Position("037833100"), Book("AAPL"), master)).Breaks.Should().BeEmpty();
    }

    [Theory]
    [InlineData("0263494", SecurityIdentifierKind.Sedol)]
    [InlineData("BBG000B9XRY4", SecurityIdentifierKind.Figi)]
    [InlineData("AAPL260619C00200000", SecurityIdentifierKind.OccOptionSymbol)]
    public async Task OtherSecurityLevelIdentifiers_AreLookedUpToo(string stated, SecurityIdentifierKind kind)
    {
        var master = Master();
        master.Claims.Add((kind, stated, Apple, null, null));

        var result = await RunAsync(Position(stated), Book("AAPL"), master);

        result.Breaks.Should().BeEmpty();
        (await ArtifactAsync(result)).SecurityResolutions!.Single(item => item.Identifier == stated).IdentifierKind.Should().Be(kind.ToString());
    }

    [Fact]
    public async Task UnknownIdentifier_NamesTheKindsThatWereTried()
    {
        var result = await RunAsync(Position("0263494"), Book("AAPL"), Master());

        result.Breaks.Should().ContainSingle(item => item.Classification == ReconciliationBreakClassifications.SecurityMapping);
        result.Cases.Should().ContainSingle(item => item.Rationale.Contains("'0263494' is not in the Security Master as a SEDOL or ticker on 2026-05-29"));
    }

    [Theory]
    [InlineData("037833100", "AAPL", "trade", "USD", true)]
    [InlineData("AAPL", "037833100", "trade", "USD", true)]
    [InlineData("037833100", "AAPL", "trade", "EUR", false)]
    [InlineData("AAPL", "META", "trade", "USD", false)]
    public async Task TradesThatShareAnExternalId_NameTheMappingGap(string stated, string booked, string bookedType, string bookedCurrency, bool mapping)
    {
        var master = Master();
        master.Claims.RemoveAll(claim => claim.Kind == SecurityIdentifierKind.Cusip);
        var trade = $"EXT-1,{stated},5,200,-1000,trade,2026-05-20,2026-05-21,USD,,FILL-1";
        var book = new InternalReconciliationPopulations([], [], [new InternalLedgerTransaction("i-tx", "FILL-1", "EXT-1", booked, bookedCurrency,
            new DateOnly(2026, 5, 20), new DateOnly(2026, 5, 21), bookedType, 5m, -1000m, "internal:tx")]);

        var result = await RunAsync(trade, book, master);

        var item = result.Breaks.Should().ContainSingle().Which;
        item.BreakCode.Should().Be("TRANSACTION_IDENTITY_CONFLICT");
        item.Classification.Should().Be(mapping ? ReconciliationBreakClassifications.SecurityMapping : null);
        var gap = stated == "037833100" || booked == "037833100";
        result.Cases.Single().Rationale.Contains("'037833100' is not in the Security Master as a CUSIP or ticker on 2026-05-20").Should().Be(gap);
    }

    [Fact]
    public async Task OneIdentifierOnManyDates_IsReadOnce()
    {
        var master = Master();
        var book = new InternalReconciliationPopulations([], [], [.. Enumerable.Range(0, 20).Select(day => new InternalLedgerTransaction(
            $"i-{day}", null, "EXT-1", "AAPL", "USD", new DateOnly(2026, 5, 1).AddDays(day), new DateOnly(2026, 5, 2).AddDays(day), "trade", 5m, -1000m, $"internal:{day}"))]);

        await RunAsync(Position("037833100"), book, master);

        master.Reads.Should().Be(2, "one read for the CUSIP and one for the ticker, however many dates name them");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MoreLookupsThanTheLimit_CompareTheRestAsText(bool listsWindows)
    {
        var master = new StubMaster { ListsWindows = listsWindows };
        var rows = Enumerable.Range(0, StatementSecurityIdentity.MaxLookups + 5).Select(index => new CanonicalStatementRow(
            "run", index + 1, "EXT-1", $"T{index:D5}", 1m, 1m, 1m, "position", MonthEnd, "hash")).ToArray();

        var resolved = await StatementSecurityIdentity.ResolveAsync(master, rows, new InternalReconciliationPopulations([], [], []), null, CancellationToken.None);

        master.Reads.Should().BeLessThanOrEqualTo(StatementSecurityIdentity.MaxLookups);
        resolved.Should().HaveCount(rows.Length);
        resolved![0].Status.Should().Be("NotFound");
        resolved[^1].Status.Should().Be("NotChecked");
    }

    private static readonly DateOnly TickerReused = new(2026, 5, 1);

    private static InternalPortfolioPosition Holding(string id, DateOnly date)
        => new(id, "EXT-1", "XYZ", date, 1_250m, 53_125m, $"internal:{id}");

    private static StubMaster LoadedLater() => new()
    {
        Claims =
        {
            (SecurityIdentifierKind.Ticker, "AAPL", Apple, Loaded, null),
            (SecurityIdentifierKind.Cusip, "037833100", Apple, Loaded, null)
        }
    };
}
