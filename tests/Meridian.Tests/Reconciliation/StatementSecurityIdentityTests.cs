using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.DataIntegration.Reconciliation;
using Meridian.Domain.Reconciliation;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Storage.Archival;

namespace Meridian.Tests.Reconciliation;

/// <summary>Statement rows and book records that name one security by different identifiers.</summary>
public sealed partial class StatementSecurityIdentityTests : IDisposable
{
    private const string Header =
        "account,symbol,quantity,price,cashAmount,activityType,tradeDate,settlementDate,currency,feesCommission,externalTransactionId";
    private static readonly DateOnly MonthEnd = new(2026, 5, 29);
    private static readonly Guid Apple = Guid.Parse("a0000000-0000-0000-0000-000000000001");
    private static readonly Guid MetaPlatforms = Guid.Parse("a0000000-0000-0000-0000-000000000002");
    private static readonly Guid MetaverseFund = Guid.Parse("a0000000-0000-0000-0000-000000000003");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-statement-identity-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("037833100")]
    [InlineData("US0378331005")]
    [InlineData("aapl")]
    public async Task StatementIdentifier_MatchesTheHoldingBookedUnderItsTicker(string stated)
    {
        var result = await RunAsync(Position(stated), Book("AAPL"), Master());

        result.Breaks.Should().BeEmpty();
        result.AutoMatchedStatementCount.Should().Be(1);
        var artifact = await ArtifactAsync(result);
        artifact.SecurityResolutions.Should().Contain(item => item.Identifier == stated.ToUpperInvariant()
            && item.Status == "Resolved" && item.SecurityId == Apple && item.AsOf == MonthEnd);
    }

    [Fact]
    public async Task HostWithoutSecurityMaster_ComparesTextAsBefore()
    {
        var result = await RunAsync(Position("037833100"), Book("AAPL"), securities: null);

        result.Breaks.Should().HaveCount(2).And.OnlyContain(item => item.Classification == null);
        (await ArtifactAsync(result)).SecurityResolutions.Should().BeNull();
    }

    [Fact]
    public async Task TradeByIsin_MatchesTheLedgerTickerAtItsTradeDate()
    {
        var trade = "EXT-1,US0378331005,5,200,-1000,trade,2026-05-20,2026-05-21,USD,,";
        var book = new InternalReconciliationPopulations([], [], [new InternalLedgerTransaction("i-tx", null, "EXT-1", "AAPL", "USD",
            new DateOnly(2026, 5, 20), new DateOnly(2026, 5, 21), "trade", 5m, -1000m, "internal:tx")]);

        (await RunAsync(trade, book, Master())).Breaks.Should().BeEmpty();
    }

    [Fact]
    public async Task ReusedTicker_IsNotMatchedToItsLaterOwner()
    {
        // META named a fund until February 2022; the statement's CUSIP is the fund's.
        var result = await RunAsync(Position("53656F417"), Book("META"), Master());

        result.Breaks.Should().HaveCount(2).And.OnlyContain(item => item.BreakCode == "POSITION_UNMATCHED" && item.Classification == null,
            "both identifiers resolved, to different securities");
    }

    [Fact]
    public async Task AmbiguousIdentifier_IsASecurityMappingBreakThatNamesTheReason()
    {
        var master = Master();
        master.Claims.Add((SecurityIdentifierKind.Cusip, "037833100", MetaPlatforms, null, null));

        var result = await RunAsync(Position("037833100"), Book("AAPL"), master);

        var item = result.Breaks.Single(item => item.SourceReference.EndsWith(":2", StringComparison.Ordinal)
            || !item.SourceReference.StartsWith("internal", StringComparison.Ordinal));
        item.Classification.Should().Be(ReconciliationBreakClassifications.SecurityMapping);
        result.Cases.Single(entry => entry.CaseId == $"case:{item.BreakId}").Rationale
            .Should().Contain("Cusip '037833100' names 2 securities on 2026-05-29");
        result.Breaks.Single(other => other != item).Classification.Should().BeNull("AAPL itself is mapped");
        (await ArtifactAsync(result)).SecurityResolutions!.Single(entry => entry.Status == "Ambiguous")
            .CandidateSecurityIds.Should().Equal(Apple, MetaPlatforms);
    }

    [Fact]
    public async Task UnknownIdentifier_StillMatchesTheSameText_AndOtherwiseAsksForAMapping()
    {
        (await RunAsync(Position("PRIVCO"), Book("PRIVCO"), Master())).Breaks.Should().BeEmpty();

        var other = await RunAsync(Position("PRIVNOTE"), Book("AAPL"), Master(), "other.csv");
        other.Breaks.Count(item => item.Classification == ReconciliationBreakClassifications.SecurityMapping).Should().Be(1);
    }

    [Fact]
    public async Task UnreadableSecurityMaster_StopsTheRunBeforeItsComparisonIsRetained_SoARetryCompares()
    {
        var master = Master();
        master.Fail = true;
        var request = Request(await WriteAsync("outage.csv", Position("037833100")));

        var refused = await Workflow(Book("AAPL"), master).Invoking(workflow => workflow.CreateAsync(request))
            .Should().ThrowAsync<InvalidOperationException>();

        refused.Which.Message.Should().Contain("Security Master could not be read").And.Contain("import it again");
        var runId = (await new JsonCanonicalStatementStore(_root, new AtomicFileWriterAdapter()).ListImportsAsync()).Single().ImportId;
        (await new FileStatementRunMatchArtifactStore(_root, new AtomicFileWriterAdapter()).GetAsync(runId))
            .Should().BeNull("an outage says nothing about the statement, so it is not evidence");
        (await Workflow(Book("AAPL"), master).GetAsync(runId)).Should().Match<StatementRunWorkflowResult>(run => run.IsIncomplete && run.Breaks.Count == 0);

        master.Fail = false;
        var retried = await Workflow(Book("AAPL"), master).CreateAsync(request);

        retried.Import.ImportId.Should().Be(runId);
        (await Workflow(Book("AAPL"), master).GetAsync(runId))!.IsIncomplete.Should().BeFalse();
        retried.Breaks.Should().BeEmpty();
        (await ArtifactAsync(retried)).SecurityResolutions.Should().OnlyContain(item => item.Status == "Resolved");
    }

    [Fact]
    public async Task StoppedRun_IsFinishedUnderItsFirstDescription_ButNotForAnotherSource()
    {
        var master = Master();
        master.Fail = true;
        var request = Request(await WriteAsync("second-operator.csv", Position("037833100")));
        await Workflow(Book("AAPL"), master).Invoking(workflow => workflow.CreateAsync(request)).Should().ThrowAsync<StatementSecurityMasterUnavailableException>();
        var retry = request with { ImportedBy = "second-operator", SourceInstitution = "Sample  Custodian Ltd", OriginalFileName = "renamed.csv" };

        await Workflow(Book("AAPL"), master).Invoking(workflow => workflow.CreateAsync(retry))
            .Should().ThrowAsync<StatementSecurityMasterUnavailableException>("the outage continues");
        master.Fail = false;
        await Workflow(Book("AAPL"), master).Invoking(workflow => workflow.CreateAsync(retry with { ExternalAccountId = "EXT-2" }))
            .Should().ThrowAsync<StatementRunRecoveryConflictException>("another account is not the same statement");
        var retried = await Workflow(Book("AAPL"), master).CreateAsync(retry);

        retried.Breaks.Should().BeEmpty();
        retried.Import.ImportedBy.Should().Be("ops-user");
        retried.Import.SourceInstitution.Should().Be("Sample Custodian");
        await Workflow(Book("AAPL"), master).Invoking(workflow => workflow.CreateAsync(retry))
            .Should().ThrowAsync<StatementRunRecoveryConflictException>("a finished run is still bound to its request");
    }

    [Fact]
    public async Task ResumedRun_UsesTheToleranceVersionInForceForItsPeriod_NotTheNewestOne()
    {
        var master = Master();
        master.Fail = true;
        var tolerances = new DatedTolerances();
        var request = Request(await WriteAsync("resumed-period.csv", Position("037833100")));
        await Workflow(Book("AAPL"), master, tolerances: tolerances).Invoking(workflow => workflow.CreateAsync(request))
            .Should().ThrowAsync<StatementSecurityMasterUnavailableException>();
        var runId = (await new JsonCanonicalStatementStore(_root, new AtomicFileWriterAdapter()).ListImportsAsync()).Single().ImportId;
        master.Fail = false;

        var resumed = await Workflow(Book("AAPL"), master, tolerances: tolerances).ResumeAsync(runId);

        (await ArtifactAsync(resumed)).ExecutedTolerancePolicy!.Version.Should().Be(1, "version 2 starts in June and this statement ends in May");
    }

    [Fact]
    public async Task RunRetainedWithUnreadableAnswers_StillReplaysWithThem()
    {
        var request = Request(await WriteAsync("retained-outage.csv", Position("AAPL")));
        var interrupted = async () => await Workflow(Book("AAPL"), Master(), new FailOnce()).CreateAsync(request);
        await interrupted.Should().ThrowAsync<InvalidOperationException>();
        var runId = (await new JsonCanonicalStatementStore(_root, new AtomicFileWriterAdapter()).ListImportsAsync()).Single().ImportId;
        var current = (await new FileStatementRunMatchArtifactStore(_root, new AtomicFileWriterAdapter()).GetAsync(runId))!;
        await RewriteArtifactAsync(current with
        {
            SecurityResolutions = [new("AAPL", MonthEnd, "Unavailable", null, null, [])]
        });

        var recovered = await Workflow(Book("AAPL"), Master()).CreateAsync(request);

        recovered.Breaks.Should().BeEmpty();
        (await ArtifactAsync(recovered)).SecurityResolutions.Should().OnlyContain(item => item.Status == "Unavailable");
    }

    [Fact]
    public async Task Preview_ReportsNoComparison_WhileTheSecurityMasterCannotBeRead()
    {
        var master = Master();
        var result = await RunAsync(Position("037833100"), Book("AAPL"), master);
        master.Fail = true;

        (await Workflow(Book("AAPL"), master).PreviewMatchingAsync(result)).Should().BeNull("a text comparison would report breaks the run does not have");
    }

    [Fact]
    public async Task RetainedMatch_ShowsTheIdentifierEachSideStated()
    {
        var matched = await RunAsync(Position("037833100"), Book("AAPL"), Master());
        var group = (await ArtifactAsync(matched)).MatchGroupAllocations!.Values.Should().ContainSingle().Subject;
        group.SourceAllocations.Single().Instrument.Should().Be("037833100", "that is what the statement stated");
        group.LedgerAllocations.Single().Instrument.Should().Be("AAPL");
        group.SourceAllocations.Single().ComparedAs.Should().Be("AAPL");
        group.LedgerAllocations.Single().ComparedAs.Should().BeNull("the book's own identifier is the shared label");

        // A quantity variance is a candidate pair: one break whose evidence names both records.
        var varied = await RunAsync(Position("037833100").Replace(",100,195,19500,", ",90,195,17550,", StringComparison.Ordinal),
            Book("AAPL"), Master(), "varied.csv");
        var evidence = (await ArtifactAsync(varied)).CaseMatchEvidence!.Values.Should().ContainSingle(item => item.LedgerAllocations.Count == 1
            && item.SourceAllocations.Count == 1).Subject;
        evidence.SourceAllocations.Single().Instrument.Should().Be("037833100");
        evidence.LedgerAllocations.Single().Instrument.Should().Be("AAPL");
        evidence.Residuals.Should().Contain(item => item.Measure == "Quantity" && item.Residual == "-10", "the two records are still one security");
    }

    private static readonly DateOnly DayBefore = MonthEnd.AddDays(-1);

    [Theory]
    [InlineData("Ambiguous")]
    [InlineData("Unavailable")]
    [InlineData("NotRecordedOnDate")]
    public void UnsettledIdentifier_DoesNotTakeTheSecurityItNamedOnAnotherDate(string status)
    {
        // The ticker names Apple on the day before and nothing certain at month end.
        var (rows, book) = Apply([("AAPL", MonthEnd)], [("AAPL", DayBefore), ("037833100", DayBefore)],
            Resolved("AAPL", DayBefore), Resolved("037833100", DayBefore), new("AAPL", MonthEnd, status, null, null, []));

        rows.Should().Equal("AAPL");
        book.Distinct().Should().ContainSingle("both book records are Apple").Which.Should().NotBe("AAPL");
    }

    [Fact]
    public void UnsettledIdentifier_StillMatchesTheSameUnsettledText()
    {
        var (rows, book) = Apply([("AAPL", MonthEnd)], [("AAPL", MonthEnd), ("AAPL", DayBefore)],
            Resolved("AAPL", DayBefore), new("AAPL", MonthEnd, "Ambiguous", "Ticker", null, [Apple, MetaPlatforms]));

        book[0].Should().Be(rows[0]);
        book[1].Should().Be(Apple.ToString("D"), "no identifier of Apple is left that is not also kept as text");
    }

    [Fact]
    public void UnknownIdentifier_FollowsTheSameTextThatWasRelabelled()
    {
        // The book's AAPL is relabelled to the CUSIP. The statement's AAPL is unknown on its own date
        // and matched the book by its text before identifiers were resolved.
        var (rows, book) = Apply([("AAPL", MonthEnd)], [("AAPL", DayBefore), ("037833100", DayBefore)],
            Resolved("AAPL", DayBefore), Resolved("037833100", DayBefore), new("AAPL", MonthEnd, "NotFound", null, null, []));

        book.Should().Equal("037833100", "037833100");
        rows.Should().Equal("037833100");
    }

    private static StatementSecurityResolution Resolved(string identifier, DateOnly asOf)
        => new(identifier, asOf, "Resolved", "Ticker", Apple, []);

    private static (string[] Rows, string[] Book) Apply((string Text, DateOnly AsOf)[] rows, (string Text, DateOnly AsOf)[] book,
        params StatementSecurityResolution[] resolutions)
    {
        var applied = StatementSecurityIdentity.Apply(
            rows.Select((row, index) => new CanonicalStatementRow("run", index + 1, "EXT-1", row.Text, 100m, 195m, 19_500m, "position", row.AsOf, "hash")).ToArray(),
            new(book.Select((item, index) => new InternalPortfolioPosition($"i-{index}", "EXT-1", item.Text, item.AsOf, 100m, 19_500m, $"internal:{index}")).ToArray(), [], []),
            resolutions);
        return (applied.Rows.Select(row => row.Symbol).ToArray(), applied.Populations.Positions.Select(position => position.SecurityId).ToArray());
    }

    [Fact]
    public async Task InterruptedRun_ReplaysWithTheAnswersItRetained()
    {
        var request = Request(await WriteAsync("replay.csv", Position("037833100")));
        var interrupted = async () => await Workflow(Book("AAPL"), Master(), new FailOnce()).CreateAsync(request);
        await interrupted.Should().ThrowAsync<InvalidOperationException>();
        var changed = Master();
        changed.Claims.RemoveAll(claim => claim.Kind == SecurityIdentifierKind.Cusip);

        var recovered = await Workflow(Book("AAPL"), changed).CreateAsync(request);

        recovered.Breaks.Should().BeEmpty("the retained comparison used the mapping that existed then");
        (await Workflow(Book("AAPL"), changed).PreviewMatchingAsync(recovered))!.AgreesWithRetainedRun.Should().BeFalse();
        (await Workflow(Book("AAPL"), Master()).PreviewMatchingAsync(recovered))!.AgreesWithRetainedRun.Should().BeTrue();
    }

    [Fact]
    public async Task RunRetainedByAnEarlierMatcher_WithResolvedSecurities_ReplaysUnderThatMatcher()
    {
        var request = Request(await WriteAsync("earlier-matcher.csv", Position("037833100")));
        var interrupted = async () => await Workflow(Book("AAPL"), Master(), new FailOnce()).CreateAsync(request);
        await interrupted.Should().ThrowAsync<InvalidOperationException>();
        var runId = (await new JsonCanonicalStatementStore(_root, new AtomicFileWriterAdapter()).ListImportsAsync()).Single().ImportId;
        var current = (await new FileStatementRunMatchArtifactStore(_root, new AtomicFileWriterAdapter()).GetAsync(runId))!;
        // This position is valued in USD on both sides, so v5 differs from today only in its fingerprint and in
        // retaining no decision about the total accepted inside tolerance.
        var fingerprint = StatementSecurityIdentity.PolicyFingerprint(StatementRunComparisonEvidence.PolicyFingerprint(
            StatementToleranceProfile.Default, current.SourceComparisonMappingFingerprint, matcher: StatementMatcherRevision.V5), current.SecurityResolutions);
        var retained = current with
        {
            SourceComparisonPolicyFingerprint = fingerprint,
            ExecutedTolerancePolicy = current.ExecutedTolerancePolicy! with { ComparisonPolicyFingerprint = fingerprint, Aggregate = null }
        };
        await RewriteArtifactAsync(retained);

        var recovered = await Workflow(Book("AAPL"), Master()).CreateAsync(request);

        recovered.Breaks.Should().BeEmpty();
        (await ArtifactAsync(recovered)).SourceComparisonPolicyFingerprint.Should().Be(fingerprint, "retained evidence is never rewritten");
        (await Workflow(Book("AAPL"), Master()).PreviewMatchingAsync(recovered))
            .Should().Be(new StatementMatchingPreviewDto(1, 0, true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunRetainedBeforeSecurityMasterWasUsed_StillVerifiesAndAgreesWhenTheOutcomeIsTheSame(bool beforeToleranceDecisions)
    {
        var request = Request(await WriteAsync("earlier.csv", Position("AAPL")));
        var interrupted = async () => await Workflow(Book("AAPL"), null, new FailOnce()).CreateAsync(request);
        await interrupted.Should().ThrowAsync<InvalidOperationException>();
        if (beforeToleranceDecisions)
        {
            // An older run also retained no decision about the total accepted inside tolerance.
            var runId = (await new JsonCanonicalStatementStore(_root, new AtomicFileWriterAdapter()).ListImportsAsync()).Single().ImportId;
            var written = (await new FileStatementRunMatchArtifactStore(_root, new AtomicFileWriterAdapter()).GetAsync(runId))!;
            written.ExecutedTolerancePolicy!.Aggregate.Should().NotBeNull();
            await RewriteArtifactAsync(written with { ExecutedTolerancePolicy = written.ExecutedTolerancePolicy with { Aggregate = null } });
        }

        var recovered = await Workflow(Book("AAPL"), Master()).CreateAsync(request);

        (await ArtifactAsync(recovered)).SecurityResolutions.Should().BeNull("retained evidence is never rewritten");
        (await Workflow(Book("AAPL"), Master()).PreviewMatchingAsync(recovered))
            .Should().Be(new StatementMatchingPreviewDto(1, 0, true));
    }

    private static string Position(string symbol) => $"EXT-1,{symbol},100,195,19500,position,2026-05-29,,USD,,";

    private static InternalReconciliationPopulations Book(string symbol) => new(
        [new InternalPortfolioPosition("i-pos", "EXT-1", symbol, MonthEnd, 100m, 19_500m, "internal:pos")], [], []);

    private static StubMaster Master() => new()
    {
        Claims =
        {
            (SecurityIdentifierKind.Ticker, "AAPL", Apple, null, null),
            (SecurityIdentifierKind.Cusip, "037833100", Apple, null, null),
            (SecurityIdentifierKind.Isin, "US0378331005", Apple, null, null),
            (SecurityIdentifierKind.Ticker, "META", MetaPlatforms, new DateOnly(2022, 6, 9), null),
            (SecurityIdentifierKind.Ticker, "META", MetaverseFund, null, new DateOnly(2022, 2, 1)),
            (SecurityIdentifierKind.Cusip, "53656F417", MetaverseFund, null, null)
        }
    };

    private async Task<StatementRunWorkflowResult> RunAsync(string row, InternalReconciliationPopulations book,
        ISecurityResolver? securities, string file = "statement.csv")
        => await Workflow(book, securities).CreateAsync(Request(await WriteAsync(file, row)));

    private async Task<StatementRunMatchArtifact> ArtifactAsync(StatementRunWorkflowResult result)
        => (await new FileStatementRunMatchArtifactStore(_root, new AtomicFileWriterAdapter()).GetAsync(result.Import.ImportId))!;

    private Task RewriteArtifactAsync(StatementRunMatchArtifact artifact) => File.WriteAllTextAsync(
        Path.Combine(_root, "reconciliation", "statement-runs", ReconciliationRecordFileName.For(artifact.RunId), "workflow-match-artifact.json"),
        System.Text.Json.JsonSerializer.Serialize(artifact, StatementRunRecoveryJsonContext.Default.StatementRunMatchArtifact));

    private StatementRunWorkflowService Workflow(InternalReconciliationPopulations book, ISecurityResolver? securities,
        IStatementRunWorkflowFaultInjector? fault = null, IStatementToleranceProfileProvider? tolerances = null)
    {
        var writer = new AtomicFileWriterAdapter();
        var imports = new JsonCanonicalStatementStore(_root, writer);
        return new StatementRunWorkflowService(imports, new JsonReconciliationCaseStore(_root, writer),
            new JsonReconciliationBreakStore(_root, writer), new CsvBrokerStatementService(imports),
            new StatementReconciliationContextAdapter(new StatementReconciliationService()), new FixedBook(book),
            toleranceProfileProvider: tolerances, recoveryRepository: new FileStatementRunRecoveryRepository(_root),
            matchArtifactStore: new FileStatementRunMatchArtifactStore(_root, writer), faultInjector: fault,
            caseworkCommitStore: new FileStatementCaseworkCommitStore(_root, writer), securityResolver: securities);
    }

    private async Task<string> WriteAsync(string file, string row)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, file);
        await File.WriteAllLinesAsync(path, [Header, row]);
        return path;
    }

    private static StatementRunRequest Request(string path) => new("custodian", "Sample Custodian", "FUND-1", "EXT-1",
        new DateOnly(2026, 5, 1), new DateOnly(2026, 5, 31), path, Path.GetFileName(path), "canonical-csv-v1",
        StatementToleranceProfile.DefaultProfileId, "ops-user", string.Empty);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private sealed class FixedBook(InternalReconciliationPopulations book) : IInternalReconciliationPopulationProvider
    {
        public Task<InternalReconciliationPopulations> GetPopulationsAsync(InternalReconciliationPopulationContext context,
            CancellationToken ct = default) => Task.FromResult(book);
    }

    /// <summary>Version 2 of the default profile applies to periods that end in June 2026 or later.</summary>
    private sealed class DatedTolerances : IStatementToleranceProfileProvider
    {
        public ValueTask<StatementToleranceProfile> GetProfileAsync(string profileId, CancellationToken ct = default)
            => ValueTask.FromResult(StatementToleranceProfile.Default with { Version = 2 });

        public ValueTask<StatementToleranceProfile> GetProfileAsync(string profileId, DateOnly periodEnd, CancellationToken ct = default)
            => ValueTask.FromResult(StatementToleranceProfile.Default with { Version = periodEnd < new DateOnly(2026, 6, 1) ? 1 : 2 });
    }

    private sealed class FailOnce : IStatementRunWorkflowFaultInjector
    {
        public Task OnPointAsync(StatementRunWorkflowFaultPoint faultPoint, string runId, CancellationToken ct = default)
            => faultPoint == StatementRunWorkflowFaultPoint.MatchArtifactVerified
                ? throw new InvalidOperationException("Injected fault.") : Task.CompletedTask;
    }

    private sealed class StubMaster : ISecurityResolver
    {
        public List<(SecurityIdentifierKind Kind, string Value, Guid SecurityId, DateOnly? From, DateOnly? To)> Claims { get; } = [];
        public Dictionary<Guid, Guid> Merged { get; } = [];
        /// <summary>Securities that were retired, and when. Their identifiers stay open.</summary>
        public Dictionary<Guid, DateOnly> Retired { get; } = [];
        public HashSet<(SecurityIdentifierKind Kind, string Value)> FollowAnotherValue { get; } = [];
        public bool Fail { get; set; }

        /// <summary>False answers one date at a time, as a resolver without claim windows does.</summary>
        public bool ListsWindows { get; set; } = true;
        public int Reads { get; private set; }

        public Task<Guid?> ResolveAsync(ResolveSecurityRequest request, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<SecurityCanonicalResolution> ResolveCanonicalAsync(ResolveSecurityRequest request, CancellationToken ct = default)
        {
            Read();
            var claims = SecurityIdentityClaims.InWindow(Windows(request.IdentifierKind, request.IdentifierValue), request.AsOfUtc!.Value, request.AsOfUtc.Value);
            return Task.FromResult(SecurityCanonicalResolution.FromClaims(claims, request.ActiveOnly));
        }

        public Task<IReadOnlyList<SecurityIdentityClaimWindow>?> FindClaimWindowsAsync(SecurityIdentifierKind kind, string value, CancellationToken ct = default)
        {
            if (!ListsWindows)
                return Task.FromResult<IReadOnlyList<SecurityIdentityClaimWindow>?>(null);
            Read();
            return Task.FromResult<IReadOnlyList<SecurityIdentityClaimWindow>?>(Windows(kind, value));
        }

        private void Read()
        {
            Reads++;
            if (Fail)
                throw new TimeoutException("Synthetic outage.");
        }

        private SecurityIdentityClaimWindow[] Windows(SecurityIdentifierKind kind, string value) =>
        [
            .. Claims.Where(claim => claim.Kind == kind && claim.Value == SecurityIdentifierNormalizer.NormalizeValue(kind, value))
                .Select(claim => new SecurityIdentityClaimWindow(claim.SecurityId,
                    !Merged.ContainsKey(claim.SecurityId) && !Retired.ContainsKey(claim.SecurityId), At(claim.From), At(claim.To))
                {
                    SecurityEndedAt = Retired.TryGetValue(claim.SecurityId, out var ended) ? At(ended) : null,
                    MergedInto = Merged.TryGetValue(claim.SecurityId, out var survivor) ? new(survivor, true) : null,
                    FollowsAnotherValue = FollowAnotherValue.Contains((kind, claim.Value))
                })
        ];

        private static DateTimeOffset? At(DateOnly? date) => date is { } day ? new(day, TimeOnly.MinValue, TimeSpan.Zero) : null;
    }
}
