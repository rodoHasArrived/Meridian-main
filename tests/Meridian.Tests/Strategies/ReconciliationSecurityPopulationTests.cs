using System.Collections;
using System.Reflection;
using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Services;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Services;
using Meridian.Strategies.Storage;
using NSubstitute;

namespace Meridian.Tests.Strategies;

/// <summary>
/// Protects the coverage and classification boundaries used by RunAsync. These scenarios test
/// retained identity routing, not the Security Master validator or financial balance calculation.
/// The private-boundary delegates avoid widening production APIs just for enumeration assertions.
/// </summary>
public sealed class ReconciliationSecurityPopulationTests
{
    private const string RunId = "synthetic-population-run";
    private static readonly DateTimeOffset AsOf = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid FirstId = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid SecondId = Guid.Parse("10000000-0000-0000-0000-000000000002");
    private static readonly Guid ThirdId = Guid.Parse("10000000-0000-0000-0000-000000000003");
    private static readonly Guid FourthId = Guid.Parse("10000000-0000-0000-0000-000000000004");

    private static readonly Func<ReconciliationRunService, StrategyRunDetail, string, CancellationToken,
        Task<IReadOnlyList<ReconciliationSecurityCoverageIssueDto>>> Coverage =
        typeof(ReconciliationRunService).GetMethod("BuildSecurityCoverageIssuesAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Func<ReconciliationRunService, StrategyRunDetail, string, CancellationToken,
                Task<IReadOnlyList<ReconciliationSecurityCoverageIssueDto>>>>();

    private static readonly Func<StrategyRunDetail, IReadOnlyDictionary<string, SecurityClassificationSummaryDto>> Classifications =
        typeof(ReconciliationRunService).GetMethod("BuildSecurityClassifications", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<StrategyRunDetail, IReadOnlyDictionary<string, SecurityClassificationSummaryDto>>>();

    [Fact]
    public async Task BuildSecurityCoverageIssuesAsync_RetainedMembershipPreservesCaseRawSpellingAndZeroPositions()
    {
        var detail = Detail(Portfolio(
            [Position("BBB"), Position("abc"), Position("ABC"), Position(" ABC "), Position("ZERO"), Position("UNHELD"), Position(" ")],
            [Native("aBc", "account", FirstId), Native("bbb", "account", SecondId), Native("ZERO", "account", ThirdId) with { Quantity = 0m, MonetaryBasis = 0m }]));

        var issues = await InspectAsync(CreateService(), detail);

        issues.Select(issue => issue.Symbol).Should().Equal(["BBB", "abc", "ZERO"],
            "membership ignores case but does not trim, and a retained zero row still belongs to the population");
        issues.Should().OnlyContain(issue => issue.Source == "portfolio" && issue.AccountName == null
            && issue.Code == "SM_RECON_SECURITY_UNRESOLVED" && issue.Severity == ReconciliationBreakSeverity.High);
        issues[1].Reason.Should().Be("Portfolio position 'abc' is missing a Security Master match.",
            "duplicate issue removal preserves the first display row and its spelling");
    }

    [Fact]
    public void BuildSecurityClassifications_FirstRetainedPortfolioReferenceWinsBeforeLedgerFallback()
    {
        var first = Reference(FirstId, "FixedIncome", "CorporateBond", "bond-primary") with
        { MatchedIdentifierKind = "ISIN", MatchedIdentifierValue = "synthetic-isin", MatchedProvider = "synthetic-provider" };
        var detail = Detail(Portfolio(
            [Position("AbC", first), Position("ABC", Reference(SecondId)), Position(" ABC ", Reference(ThirdId)),
                Position("UNHELD", Reference(ThirdId)), Position("NO_PRIMARY", Reference(FourthId) with { PrimaryIdentifier = null })],
            [Native("abc", "account", FirstId), Native("NO_PRIMARY", "account", FourthId)]),
            Ledger([Line("ABC", "account", security: Reference(SecondId)), Line("LEDGER_ONLY", "account", security: Reference(ThirdId))], []));

        var map = Classifications(detail);

        map.Keys.Should().Equal("AbC", "NO_PRIMARY", "LEDGER_ONLY");
        map["aBc"].Should().Be(new SecurityClassificationSummaryDto("FixedIncome", "CorporateBond", "Ticker",
            "bond-primary", "ISIN", "synthetic-isin", "synthetic-provider"));
        map["NO_PRIMARY"].PrimaryIdentifierValue.Should().Be("NO_PRIMARY");
        map["LEDGER_ONLY"].AssetClass.Should().Be("Equity");
        map.Should().NotContainKey(" ABC ").And.NotContainKey("UNHELD");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BuildSecurityCoverageIssuesAsync_RetainedEmptyPopulationDoesNotReuseLegacyDisplayHoldings(bool retained)
    {
        var gate = new GateFixture();
        var detail = Detail(Portfolio([Position("MISSING"), Position("RESOLVED", Reference(FirstId))], [], retained));

        var issues = await InspectAsync(CreateService(gate.Service), detail);
        var classifications = Classifications(detail);

        issues.Select(issue => issue.Symbol).Should().Equal(retained ? [] : new[] { "MISSING" });
        classifications.Keys.Should().Equal(retained ? [] : new[] { "RESOLVED" });
        gate.Calls.Select(call => call.Symbol).Should().Equal(retained ? [] : new[] { "MISSING", "RESOLVED" });
        gate.Calls.Should().OnlyContain(call => call.SecurityId == null,
            "only the legacy population is allowed to resolve its symbols without retained identity authority");
    }

    [Fact]
    public async Task BuildSecurityCoverageIssuesAsync_SameTickerUsesItsOwnAccountIncludingNullAndEmptyAccounts()
    {
        var gate = new GateFixture();
        var detail = Detail(ledger: Ledger(
            [Line("share", "ACCOUNT-A"), Line("SHARE", "account-b"), Line("ShArE", null), Line("SHARE", ""),
                Line("SHARE", " account-a "), Line(" SHARE ", "account-a")],
            [Native("SHARE", "account-a", FirstId), Native("share", "ACCOUNT-B", SecondId),
                Native("share", null, ThirdId), Native("share", "", FourthId)]));

        await InspectAsync(CreateService(gate.Service), detail);

        gate.Calls.Select(call => call.SecurityId).Should().Equal(FirstId, SecondId, ThirdId, FourthId, null, null);
        gate.Calls.Should().OnlyContain(call => call.Symbol == "SHARE"
            && call.Workflow == SecurityValidationWorkflowDto.ReconciliationBreakIntake
            && call.WorkflowReference == RunId && call.Actor == "reconciliation-run-service" && !call.PersistSnapshot);
    }

    [Fact]
    public async Task BuildSecurityCoverageIssuesAsync_SymbolAndAccountSeparatorsCannotCollide()
    {
        var gate = new GateFixture();
        var detail = Detail(ledger: Ledger([Line("A|B", "C"), Line("A", "B|C")],
            [Native("A|B", "C", FirstId), Native("A", "B|C", SecondId)]));

        await InspectAsync(CreateService(gate.Service), detail);

        gate.Calls.Select(call => call.SecurityId).Should().Equal(FirstId, SecondId);
    }

    [Theory]
    [InlineData("Shares", null, true, false)]
    [InlineData("Shares", null, true, true)]
    [InlineData(null, 1, true, false)]
    [InlineData(null, 1, true, true)]
    [InlineData("", null, true, false)]
    [InlineData("", null, true, true)]
    [InlineData(null, 0, true, false)]
    [InlineData(null, 0, true, true)]
    [InlineData(null, null, false, false)]
    [InlineData(null, null, false, true)]
    public async Task BuildSecurityCoverageIssuesAsync_EitherRetainedNativeFieldEstablishesAuthority(
        string? unit, int? multiplier, bool native, bool multipleLines)
    {
        var gate = new GateFixture();
        var lines = multipleLines ? new[] { Line("ABC", "account"), Line(" ", "ignored") } : [Line("ABC", "account")];
        var detail = Detail(ledger: Ledger(lines,
            [Native("ABC", "account", FirstId, unit, multiplier)]));

        await InspectAsync(CreateService(gate.Service), detail);

        gate.Calls.Should().ContainSingle().Which.SecurityId.Should().Be(native ? FirstId : null);
    }

    [Fact]
    public async Task BuildSecurityCoverageIssuesAsync_AmbiguousNullAndEmptyRetainedIdentitiesNeverAdoptCurrentTicker()
    {
        var gate = new GateFixture();
        var detail = Detail(ledger: Ledger(
            [Line("ABC", "ambiguous"), Line("ABC", "missing"), Line("ABC", "empty"), Line("ABC", "mixed"), Line("ABC", "missing-first"),
                Line("ABC", "duplicate"), Line("ABC", "legacy"), Line("ABC", "duplicate-null")],
            [Native("ABC", "ambiguous", FirstId), Native("ABC", "ambiguous", SecondId), Native("ABC", "ambiguous", FirstId),
                Native("ABC", "missing", null), Native("ABC", "empty", Guid.Empty),
                Native("ABC", "mixed", FirstId), Native("ABC", "mixed", null),
                Native("ABC", "missing-first", null), Native("ABC", "missing-first", FirstId),
                Native("ABC", "duplicate", FirstId), Native("ABC", "duplicate", FirstId),
                Native("ABC", "legacy", SecondId, null, null),
                Native("ABC", "duplicate-null", null), Native("ABC", "duplicate-null", null)]));

        await InspectAsync(CreateService(gate.Service), detail);

        gate.Calls.Select(call => call.SecurityId).Should().Equal([FirstId, null],
            "the duplicate known identity is validated once for its trial-balance row; only the legacy row uses symbol resolution");
    }

    [Fact]
    public async Task BuildSecurityCoverageIssuesAsync_EveryRetainedScopeIsValidatedWhileDuplicateIssuesKeepFirstObservation()
    {
        var gate = new GateFixture(emitIssues: true);
        var detail = Detail(Portfolio([], [Native("aBc", "a", FirstId), Native("ABC", "a", FirstId),
            Native("abc", "b", SecondId), Native("MISSING", "a", null), Native("EMPTY", "a", Guid.Empty)]),
            Ledger([Line("abc", "a", security: Reference(FirstId)), Line("ABC", "b", security: Reference(SecondId))],
                [Native("abc", "a", FirstId), Native("abc", "b", SecondId)]));

        var issues = await InspectAsync(CreateService(gate.Service), detail);

        gate.Calls.Select(call => call.SecurityId).Should().Equal([FirstId, FirstId, SecondId, FirstId, SecondId],
            "an index may remove population scans but must not coalesce economically separate validations");
        issues.Select(issue => issue.Source).Should().Equal("portfolio", "ledger");
        issues.Select(issue => issue.Reason).Should().Equal(
            "Security Master validation SYNTHETIC_VALIDATION: Observation 1, revision 1.",
            "Security Master validation SYNTHETIC_VALIDATION: Observation 4, revision 1.");
        issues.Select(issue => issue.EvidenceLink).Should().Equal("/synthetic-observation/1", "/synthetic-observation/4");
        issues.Should().OnlyContain(issue => issue.Symbol == "ABC" && issue.Severity == ReconciliationBreakSeverity.Medium);
    }

    [Fact]
    public async Task BuildSecurityCoverageIssuesAsync_WithoutValidationGateDoesNotReadNativeLedgerPopulation()
    {
        var native = new CountingReadOnlyList<StrategyPositionAccountingEvidence>([Native("ABC", "account", FirstId)]);
        var detail = Detail(ledger: Ledger([Line("ABC", "account")], native));

        var issues = await InspectAsync(CreateService(), detail);

        issues.Should().ContainSingle().Which.Code.Should().Be("SM_RECON_SECURITY_UNRESOLVED");
        native.ItemReads.Should().Be(0);
        native.Enumerations.Should().Be(0, "no native lookup is needed when no validator will consume it");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SecurityPopulation_LargeRetainedPortfolioReadsAccountingPopulationAtMostOnce(bool classify)
    {
        const int count = 128;
        var native = new CountingReadOnlyList<StrategyPositionAccountingEvidence>(Enumerable.Range(0, count)
            .Reverse().Select(index => Native($"SYM{index}", "account", FirstId)).ToArray());
        var positions = Enumerable.Range(0, count).Select(index => Position($"SYM{index}", classify ? Reference(FirstId) : null)).ToArray();
        var detail = Detail(Portfolio(positions, native));

        if (classify)
            Classifications(detail).Should().HaveCount(count);
        else
            (await InspectAsync(CreateService(), detail)).Should().HaveCount(count);

        native.Enumerations.Should().BeLessThanOrEqualTo(1, "retained membership must not rescan the entire population for every display position");
        native.ItemReads.Should().BeLessThanOrEqualTo(count);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(5, false)]
    [InlineData(5, true)]
    public async Task SecurityPopulation_SparseEarlyMatchesStopWhenRequestedSymbolsAreFound(int displayCount, bool classify)
    {
        const int retainedCount = 1_000;
        var native = new CountingReadOnlyList<StrategyPositionAccountingEvidence>(Enumerable.Range(0, retainedCount)
            .Select(index => Native($"SYM{index}", "account", FirstId)).ToArray());
        var symbols = Enumerable.Range(0, displayCount).Select(index => $"SYM{index}").ToArray();
        var detail = Detail(Portfolio(symbols.Select(symbol => Position(symbol, classify ? Reference(FirstId) : null)).ToArray(), native));

        if (classify)
            Classifications(detail).Keys.Should().Equal(symbols);
        else
            (await InspectAsync(CreateService(), detail)).Select(issue => issue.Symbol).Should().Equal(symbols);

        native.Enumerations.Should().Be(1);
        native.ItemReads.Should().Be(displayCount,
            "one or a few early display matches must not require reading the unrelated retained tail");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SecurityPopulation_SparseLateAndMissingMatchesPreserveOrderDuplicatesAndFirstReference(bool classify)
    {
        const int retainedCount = 1_000;
        var native = new CountingReadOnlyList<StrategyPositionAccountingEvidence>(Enumerable.Range(0, retainedCount)
            .Select(index => Native($"SYM{index}", "account", FirstId)).ToArray());
        var symbols = new[] { "MISSING", "sym999", "SYM0", "SYM999", "sym500", " SYM0 " };
        var positions = symbols.Select((symbol, index) => Position(symbol,
            classify ? Reference(index == 1 ? FirstId : SecondId, index == 1 ? "FixedIncome" : "Equity") : null)).ToArray();
        var detail = Detail(Portfolio(positions, native));

        if (classify)
        {
            var map = Classifications(detail);
            map.Keys.Should().Equal("sym999", "SYM0", "sym500");
            map["SYM999"].AssetClass.Should().Be("FixedIncome", "the first display reference remains authoritative");
        }
        else
        {
            (await InspectAsync(CreateService(), detail)).Select(issue => issue.Symbol).Should().Equal("sym999", "SYM0", "sym500");
        }

        native.Enumerations.Should().Be(1, "missing requested symbols require one complete scan, not a scan per display row");
        native.ItemReads.Should().Be(retainedCount);
    }

    [Fact]
    public async Task BuildSecurityCoverageIssuesAsync_LargeTrialBalanceReadsNativePopulationAtMostOnce()
    {
        const int count = 128;
        var gate = new GateFixture();
        var native = new CountingReadOnlyList<StrategyPositionAccountingEvidence>(Enumerable.Range(0, count)
            .Select(index => Native("ABC", $"account-{index}", FirstId)).ToArray());
        var detail = Detail(ledger: Ledger(Enumerable.Range(0, count)
            .Select(index => Line("ABC", $"account-{index}", security: Reference(FirstId))).ToArray(), native));

        (await InspectAsync(CreateService(gate.Service), detail)).Should().BeEmpty();

        gate.Calls.Should().HaveCount(count);
        native.Enumerations.Should().BeLessThanOrEqualTo(1, "each trial-balance row must use its scoped lookup without another population scan");
        native.ItemReads.Should().BeLessThanOrEqualTo(count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuildSecurityCoverageIssuesAsync_RevisedEvidenceIsReadAgainOnTheSameServiceAndDetail(bool multipleLines)
    {
        var gate = new GateFixture(emitIssues: true);
        var rows = new List<StrategyPositionAccountingEvidence> { Native("ABC", "account", FirstId) };
        var lines = multipleLines
            ? new[] { Line("ABC", "account", security: Reference(FirstId)), Line(" ", "ignored") }
            : [Line("ABC", "account", security: Reference(FirstId))];
        var detail = Detail(ledger: Ledger(lines, rows));
        var service = CreateService(gate.Service);

        var first = await InspectAsync(service, detail);
        rows[0] = Native("ABC", "account", SecondId);
        gate.Revision = 2;
        var revised = await InspectAsync(service, detail);
        var otherLines = multipleLines
            ? new[] { Line("ABC", "other", security: Reference(ThirdId)), Line(" ", "ignored") }
            : [Line("ABC", "other", security: Reference(ThirdId))];
        var other = Detail(ledger: Ledger(otherLines, [Native("ABC", "other", ThirdId)]));
        await InspectAsync(service, other);

        gate.Calls.Select(call => call.SecurityId).Should().Equal(FirstId, SecondId, ThirdId);
        first.Single().Reason.Should().Be("Security Master validation SYNTHETIC_VALIDATION: Observation 1, revision 1.");
        revised.Single().Reason.Should().Be("Security Master validation SYNTHETIC_VALIDATION: Observation 2, revision 2.");
    }

    [Fact]
    public void BuildSecurityClassifications_RevisedRetainedPopulationDoesNotReusePreviousMembershipOrReference()
    {
        var native = new List<StrategyPositionAccountingEvidence> { Native("FIRST", "account", FirstId) };
        var positions = new List<PortfolioPositionSummary> { Position("FIRST", Reference(FirstId)), Position("SECOND", Reference(SecondId, "FixedIncome")) };
        var detail = Detail(Portfolio(positions, native));

        var first = Classifications(detail);
        native[0] = Native("SECOND", "account", SecondId);
        positions[1] = positions[1] with { Security = Reference(SecondId, "PreferredEquity") };
        var revised = Classifications(detail);

        first.Keys.Should().Equal("FIRST");
        first["FIRST"].AssetClass.Should().Be("Equity");
        revised.Keys.Should().Equal("SECOND");
        revised["SECOND"].AssetClass.Should().Be("PreferredEquity");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuildSecurityCoverageIssuesAsync_InterleavedAccountsKeepIndependentRetainedIdentity(bool multipleLines)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new GateFixture { BeforeReturn = release.Task };
        var service = CreateService(gate.Service);
        var firstLines = multipleLines ? new[] { Line("ABC", "first"), Line("XYZ", "first") } : [Line("ABC", "first")];
        var secondLines = multipleLines ? new[] { Line("ABC", "second"), Line("XYZ", "second") } : [Line("ABC", "second")];
        var first = Detail(ledger: Ledger(firstLines, [Native("ABC", "first", FirstId), Native("XYZ", "first", ThirdId)]));
        var second = Detail(ledger: Ledger(secondLines, [Native("ABC", "second", SecondId), Native("XYZ", "second", FourthId)]));
        var pendingFirst = Coverage(service, first, "run-first", timeout.Token);
        var pendingSecond = Coverage(service, second, "run-second", timeout.Token);
        release.TrySetResult(true);

        await Task.WhenAll(pendingFirst, pendingSecond).WaitAsync(timeout.Token);

        gate.Calls.Where(call => call.WorkflowReference == "run-first").Select(call => call.SecurityId)
            .Should().Equal(multipleLines ? new Guid?[] { FirstId, ThirdId } : [FirstId]);
        gate.Calls.Where(call => call.WorkflowReference == "run-second").Select(call => call.SecurityId)
            .Should().Equal(multipleLines ? new Guid?[] { SecondId, FourthId } : [SecondId]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuildSecurityCoverageIssuesAsync_CancellationStopsBeforeTheNextValidation(bool cancelAfterFirst)
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var gate = new GateFixture();
        if (cancelAfterFirst)
            gate.OnCall = _ => cancellation.Cancel();
        else
            cancellation.Cancel();
        var detail = Detail(ledger: Ledger([Line("FIRST", "account"), Line("SECOND", "account")], []));

        var inspect = () => Coverage(CreateService(gate.Service), detail, RunId, cancellation.Token);

        (await inspect.Should().ThrowAsync<OperationCanceledException>()).Which.CancellationToken.Should().Be(cancellation.Token);
        gate.Calls.Should().HaveCount(cancelAfterFirst ? 1 : 0);
    }

    [Fact]
    public async Task BuildSecurityCoverageIssuesAsync_ValidationFailurePropagatesWithoutContinuing()
    {
        var gate = new GateFixture { OnCall = _ => throw new InvalidOperationException("Synthetic validation unavailable") };
        var detail = Detail(ledger: Ledger([Line("FIRST", "account"), Line("SECOND", "account")], []));

        var inspect = () => InspectAsync(CreateService(gate.Service), detail);

        await inspect.Should().ThrowAsync<InvalidOperationException>().WithMessage("Synthetic validation unavailable");
        gate.Calls.Should().ContainSingle();
    }

    private static ReconciliationRunService CreateService(ISecurityValidationGateService? gate = null)
        => new(new StrategyRunReadService(new StrategyRunStore(), new PortfolioReadService(), new LedgerReadService()),
            new ReconciliationProjectionService(), new InMemoryReconciliationRunRepository(), securityValidationGate: gate);

    private static async Task<IReadOnlyList<ReconciliationSecurityCoverageIssueDto>> InspectAsync(
        ReconciliationRunService service, StrategyRunDetail detail)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        return await Coverage(service, detail, RunId, timeout.Token).WaitAsync(timeout.Token);
    }

    private static StrategyRunDetail Detail(PortfolioSummary? portfolio = null, LedgerSummary? ledger = null)
        => new(new StrategyRunSummary(RunId, "synthetic-strategy", "Synthetic strategy", StrategyRunMode.Paper,
            StrategyRunEngine.BrokerPaper, StrategyRunStatus.Completed, AsOf, AsOf, null, null,
            portfolio?.PortfolioId, ledger?.LedgerReference, null, null, null, 0, AsOf),
            new Dictionary<string, string>(), portfolio, ledger);

    private static PortfolioSummary Portfolio(IReadOnlyList<PortfolioPositionSummary> positions,
        IReadOnlyList<StrategyPositionAccountingEvidence> native, bool retained = true)
        => new("synthetic-portfolio", RunId, AsOf, Cash: 0m, LongMarketValue: 0m, ShortMarketValue: 0m,
            GrossExposure: 0m, NetExposure: 0m, TotalEquity: 0m, RealizedPnl: 0m, UnrealizedPnl: 0m,
            Commissions: 0m, Financing: null, Positions: positions)
        { AccountingPositions = native, HasRetainedAccountingPositionPopulation = retained };

    private static LedgerSummary Ledger(IReadOnlyList<LedgerTrialBalanceLine> lines, IReadOnlyList<StrategyPositionAccountingEvidence> native)
        => new("synthetic-ledger", RunId, AsOf, 0, 0, 0m, 0m, 0m, 0m, 0m, lines, [])
        { AccountingPositions = native };

    private static PortfolioPositionSummary Position(string symbol, WorkstationSecurityReference? security = null)
        => new(symbol, 1, 100m, 0m, 0m, false, security);

    private static LedgerTrialBalanceLine Line(string symbol, string? account, string accountName = "Securities",
        WorkstationSecurityReference? security = null)
        => new(accountName, "Asset", symbol, account, 100m, 1, security);

    private static StrategyPositionAccountingEvidence Native(string symbol, string? account, Guid? id,
        string? unit = "Shares", decimal? multiplier = 1m)
        => new(symbol, account, id, false, 1m, 100m, unit, multiplier, "USD");

    private static WorkstationSecurityReference Reference(Guid id, string assetClass = "Equity", string? subType = null,
        string? primaryIdentifier = "synthetic-primary")
        => new(id, "Synthetic security", assetClass, "USD", SecurityStatusDto.Active, primaryIdentifier, subType);

    private sealed record ValidationCall(Guid? SecurityId, string? Symbol, SecurityValidationWorkflowDto Workflow,
        string? WorkflowReference, string? Actor, bool PersistSnapshot, CancellationToken Token);

    private sealed class GateFixture
    {
        private readonly bool _emitIssues;
        public ISecurityValidationGateService Service { get; } = Substitute.For<ISecurityValidationGateService>();
        public List<ValidationCall> Calls { get; } = [];
        public int Revision { get; set; } = 1;
        public Action<ValidationCall>? OnCall { get; set; }
        public Task? BeforeReturn { get; set; }

        public GateFixture(bool emitIssues = false)
        {
            _emitIssues = emitIssues;
            Service.ValidateSymbolAsync(Arg.Any<string>(), Arg.Any<SecurityValidationWorkflowDto>(), Arg.Any<string?>(),
                    Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                .Returns(call => CompleteAsync(new(null, call.ArgAt<string>(0), call.ArgAt<SecurityValidationWorkflowDto>(1),
                    call.ArgAt<string?>(2), call.ArgAt<string?>(3), call.ArgAt<bool>(4), call.ArgAt<CancellationToken>(5))));
            Service.ValidateSecurityAsync(Arg.Any<Guid>(), Arg.Any<SecurityValidationWorkflowDto>(), Arg.Any<string?>(),
                    Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(call => CompleteAsync(new(call.ArgAt<Guid>(0), call.ArgAt<string?>(5), call.ArgAt<SecurityValidationWorkflowDto>(1),
                    call.ArgAt<string?>(2), call.ArgAt<string?>(3), call.ArgAt<bool>(4), call.ArgAt<CancellationToken>(6))));
        }

        private async Task<SecurityValidationGateResultDto> CompleteAsync(ValidationCall call)
        {
            call.Token.ThrowIfCancellationRequested();
            int observation;
            lock (Calls)
            {
                Calls.Add(call);
                observation = Calls.Count;
            }
            var revision = Revision;
            OnCall?.Invoke(call);
            if (BeforeReturn is { } pending)
                await pending.WaitAsync(call.Token);
            IReadOnlyList<SecurityValidationIssueDto> issues = _emitIssues
                ? [new(SecurityValidationSeverityDto.Warning, "SYNTHETIC_VALIDATION", "Synthetic observation",
                    $"Observation {observation}, revision {revision}.", [], "Review retained evidence",
                    [new("synthetic", observation.ToString(), $"/synthetic-observation/{observation}", null)])]
                : [];
            return new(call.Workflow, call.Symbol, call.SecurityId, true, false,
                new(call.SecurityId, "Security", AsOf, false, 0, 0, issues), null);
        }
    }

    private sealed class CountingReadOnlyList<T>(IReadOnlyList<T> values) : IReadOnlyList<T>
    {
        public int Enumerations { get; private set; }
        public int ItemReads { get; private set; }
        public int Count => values.Count;
        public T this[int index]
        {
            get
            {
                ItemReads++;
                return values[index];
            }
        }

        public IEnumerator<T> GetEnumerator()
        {
            Enumerations++;
            for (var index = 0; index < Count; index++)
                yield return this[index];
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
