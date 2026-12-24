using FluentAssertions;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Strategies.Services;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Meridian.Tests.Ui;

/// <summary>Unbooked corporate actions, configurable tolerances and the opted-in intraday comparison.</summary>
public sealed class ThreeWayCorporateActionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-three-way-actions-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTimeOffset Cutoff = new(2026, 11, 13, 15, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly ActionDate = new(2026, 11, 12);
    private static readonly Guid SecurityId = Guid.Parse("4b558109-5326-437e-9fd1-c025875ca0e6");
    private static readonly ThreeWayReconciliationScopeDto Scope = new("tenant", "company", "profile",
        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "USD");
    private static readonly string Account = Scope.FinancialAccountId.ToString("D");

    [Fact]
    public void UnbookedDividend_IsABreakTracedToTheBrokerActivity_WithAReviewOnlySuggestion()
    {
        var sources = new[] { Snapshot("ledger", cash: 1_000m, actions: []), Snapshot("oms", cash: 1_000m),
            Snapshot("broker", cash: 1_012m, actions: [Dividend("div-1", 12m)]) };

        var checks = Compare(sources);

        var check = checks.Single(check => check.Measure == "corporate-action");
        check.Status.Should().Be("Break");
        check.Classification.Should().Be("UnbookedCorporateAction");
        check.RightAmount.Should().Be(12m);
        check.LeftAmount.Should().BeNull();
        check.EvidenceIds.Should().Equal("broker-activity:div-1");
        var proposal = ThreeWayAdjustmentProposalBuilder.Build(sources, checks, Cutoff).Single(item => item.CheckId == check.CheckId);
        proposal.Status.Should().Be("ManualReview", "only a Ready proposal can prepare a draft");
        proposal.Amount.Should().Be(12m);
        proposal.EvidenceIds.Should().Equal("broker-activity:div-1");
    }

    [Fact]
    public void BrokerReadBeforeTheLedger_StillReportsUnbookedCash_ButNotShareLegs()
    {
        // The ledger was read ten minutes after the broker and still has no posting.
        var checks = Compare([Snapshot("ledger", actions: []), Snapshot("oms"),
            Snapshot("broker", quantity: 20m, actions: [Dividend("div-1", 12m), Split("split-1")]) with { AsOfUtc = Cutoff.AddMinutes(-10) }]);

        checks.Should().Contain(check => check.CheckId == "timing:ledger:broker" && check.Status == "Blocked");
        checks.Single(check => check.CheckId == "corporate-action:cash:div-1").Should().Match<ThreeWayReconciliationCheckDto>(check =>
            check.Status == "Break" && check.Classification == "UnbookedCorporateAction" && check.RightAmount == 12m);
        checks.Single(check => check.CheckId.StartsWith("corporate-action:shares:", StringComparison.Ordinal)).Status
            .Should().Be("NotCompared", "share counts read apart in time were not compared");
    }

    [Theory]
    [InlineData("TEST", 12.01, 5, "Matched")]
    [InlineData("TEST", 12.02, 0, "Break")]
    [InlineData("TEST", 12, 6, "Break")]
    [InlineData("OTHER", 12, 0, "Break")]
    [InlineData(null, 12, 0, "Break")]
    public void Dividend_IsBookedOnlyWithinSymbolAmountAndDateTolerance(string? symbol, double amount, int daysLater, string expected)
        => Compare([Snapshot("ledger", actions: [Posted("j1", symbol, (decimal)amount, ActionDate.AddDays(daysLater))]),
                Snapshot("oms"), Snapshot("broker", actions: [Dividend("div-1", 12m)])])
            .Single(check => check.Measure == "corporate-action").Status.Should().Be(expected);

    [Fact]
    public void ExactActivityId_WinsAndReportsADifferentPostedAmount()
    {
        var check = Compare([Snapshot("ledger", actions: [Posted("j1", null, 10m, ActionDate) with { BrokerActivityId = "div-1" }]),
                Snapshot("oms"), Snapshot("broker", actions: [Dividend("div-1", 12m)])])
            .Single(check => check.Measure == "corporate-action");

        check.Status.Should().Be("Break");
        check.LeftAmount.Should().Be(10m);
        check.EvidenceIds.Should().Equal("broker-activity:div-1", "journal-entry:j1");
    }

    [Fact]
    public void OneJournalBooksOneDividend_ButMayNetItsWithholding()
    {
        var twoPayments = Compare([Snapshot("ledger", actions: [Posted("j1", "TEST", 12m, ActionDate)]), Snapshot("oms"),
            Snapshot("broker", actions: [Dividend("div-1", 12m), Dividend("div-2", 12m)])]);
        twoPayments.Count(check => check is { Measure: "corporate-action", Status: "Break" }).Should().Be(1);

        var netted = Compare([Snapshot("ledger", actions: [Posted("j1", "TEST", 10.2m, ActionDate)]), Snapshot("oms"),
            Snapshot("broker", actions: [Dividend("div-1", 12m), Dividend("tax-1", -1.8m) with { ActionType = "DividendWithholding" }])]);
        netted.Where(check => check.Measure == "corporate-action").Should().HaveCount(2)
            .And.OnlyContain(check => check.Status == "Matched");
    }

    [Fact]
    public void SourcesTooFarApartInTime_AreNotCompared_SoABookedActionIsNeverCalledUnbooked()
    {
        // The broker synced six minutes after the ledger was read; the limit is five.
        var ledger = Snapshot("ledger", quantity: 10m, actions: []) with { AsOfUtc = Cutoff.AddMinutes(-6) };
        var broker = Snapshot("broker", quantity: 20m, cash: 1_012m, actions: [Split("split-1"), Dividend("div-1", 12m)]);

        var checks = Compare([ledger, Snapshot("oms", 20m) with { AsOfUtc = Cutoff.AddMinutes(-3) }, broker]);

        checks.Should().Contain(check => check.CheckId == "timing:ledger:broker");
        var action = checks.Where(check => check.Measure == "corporate-action").Should().ContainSingle().Subject;
        action.Status.Should().Be(ThreeWayFillMatcher.NotComparedStatus);
        action.Classification.Should().Be("CorporateActionCoverageUnavailable");
    }

    [Fact]
    public void ShareCountsThatWereNotCompared_LeaveTheSplitNotCompared()
    {
        ThreeWayReconciliationCheckDto[] blocked = [new("quantity:x:ledger:broker", "quantity", SecurityId, "TEST", "ledger", "broker",
            null, null, 0m, "Blocked", "unavailable")];

        var check = ThreeWayCorporateActionMatcher.Match(Snapshot("ledger", actions: []), Snapshot("broker", actions: [Split("split-1")]),
            blocked, 0.01m, 5).Should().ContainSingle().Subject;

        check.Status.Should().Be(ThreeWayFillMatcher.NotComparedStatus);
        check.Classification.Should().Be("CorporateActionCoverageUnavailable");
    }

    [Theory]
    [InlineData(85, true)]
    [InlineData(100, false)]
    [InlineData(80, false)]
    public void NetDividendJournalNamingTheDividend_BooksItsWithholdingToo(int posted, bool booksBoth)
    {
        ThreeWayCorporateActionDto[] reported = [Dividend("div-1", 100m), Dividend("tax-1", -15m) with { ActionType = "DividendWithholding" }];

        var checks = Compare([Snapshot("ledger", actions: [Posted("j1", "TEST", posted, ActionDate) with { BrokerActivityId = "div-1" }]),
            Snapshot("oms"), Snapshot("broker", actions: reported)]).Where(check => check.Measure == "corporate-action").ToArray();

        checks.Should().HaveCount(2);
        if (booksBoth)
        {
            checks.Should().OnlyContain(check => check.Status == "Matched" && check.EvidenceIds.Contains("journal-entry:j1"));
            return;
        }

        // Only the exact net counts: a journal for the gross still leaves the withholding unbooked.
        checks.Single(check => check.CheckId.EndsWith("tax-1", StringComparison.Ordinal)).Status.Should().Be("Break");
        checks.Single(check => check.CheckId.EndsWith("div-1", StringComparison.Ordinal)).Status.Should().Be(posted == 100 ? "Matched" : "Break");
    }

    [Fact]
    public void ReversalThatWasItselfReversed_LeavesTheOriginalBooked()
    {
        var cash = LedgerAccounts.CashAccount(Account);
        var income = LedgerAccounts.DividendIncomeFor(Account);
        var dividend = Journal(cash, 12m, income, new("DividendReceived", "TEST"));
        var reversal = Journal(income, 12m, cash, ReversalOf(dividend));
        var undone = Journal(cash, 12m, income, ReversalOf(reversal));

        ThreeWayCorporateActionSources.FromLedger([dividend, reversal, undone], Account, ActionDate.AddDays(-5), "USD", "urn:ledger")
            .Should().ContainSingle().Which.JournalEntryIds.Should().Equal(dividend.Entry.JournalEntryId.ToString("D"));

        var again = Journal(income, 12m, cash, ReversalOf(dividend));
        ThreeWayCorporateActionSources.FromLedger([dividend, reversal, undone, again], Account, ActionDate.AddDays(-5), "USD", "urn:ledger")
            .Should().BeEmpty("a second, standing reversal takes the dividend back");

        static JournalEntryMetadata ReversalOf(LedgerJournalEntryRecord target) => new("Reversal", "TEST",
            Tags: new Dictionary<string, string> { [LedgerJournalReversal.ReversalOfTag] = target.Entry.JournalEntryId.ToString("D") });
    }

    [Theory]
    [InlineData(10, false, "Break")]
    [InlineData(20, false, "Matched")]
    [InlineData(10, true, "Matched")]
    public void Split_IsUnbookedOnlyWhileSharesDifferAndNoLotRestatementIsPosted(int ledgerQuantity, bool restated, string expected)
    {
        ThreeWayCorporateActionDto[] posted = restated
            ? [Posted("j1", "TEST", null, ActionDate) with { ActionType = ThreeWayCorporateActionSources.PostedLotAction }] : [];
        var checks = Compare([Snapshot("ledger", ledgerQuantity, actions: posted), Snapshot("oms", 20m),
            Snapshot("broker", 20m, actions: [Split("split-1")])]);

        var check = checks.Single(check => check.Measure == "corporate-action");
        check.Status.Should().Be(expected);
        check.LeftAmount.Should().Be(ledgerQuantity);
        check.RightAmount.Should().Be(20m);
    }

    [Fact]
    public void MissingEvidence_IsNotComparedNeverClean_AndOldSnapshotsAreUnchanged()
    {
        var missing = Compare([Snapshot("ledger", actions: []), Snapshot("oms"), Snapshot("broker")])
            .Single(check => check.Measure == "corporate-action");
        missing.Status.Should().Be(ThreeWayFillMatcher.NotComparedStatus);

        Compare([Snapshot("ledger"), Snapshot("oms"), Snapshot("broker")])
            .Should().NotContain(check => check.Measure == "corporate-action");
        Compare([Snapshot("ledger", actions: []), Snapshot("oms"), Snapshot("broker", actions: [Dividend("d", 5m) with { Currency = "EUR" }])])
            .Single(check => check.Measure == "corporate-action").Status.Should().Be(ThreeWayFillMatcher.NotComparedStatus);
    }

    [Fact]
    public void BalanceTolerances_AreConfigurableAndDefaultUnchanged()
    {
        ThreeWaySourceSnapshotDto[] sources = [Snapshot("ledger"), Snapshot("oms"),
            Snapshot("broker", 10.001m, cash: 1_000.5m) with { Positions = [new(SecurityId, "TEST", 10.001m, 1_000.5m)] }];

        Compare(sources).Where(check => check.Status == "Break").Select(check => check.Measure).Distinct()
            .Should().BeEquivalentTo("cash", "quantity", "cost-basis");
        ThreeWayReconciliationComparer.Compare(sources, Cutoff, new ThreeWayReconciliationOptions
        {
            CashTolerance = 1m,
            QuantityTolerance = 0.01m,
            CostBasisTolerance = 1m
        }).Should().OnlyContain(check => check.Status == "Matched");
    }

    [Fact]
    public void LedgerProjection_KeepsCashAndLotActions_AndDropsTradesReversalsAndOtherAccounts()
    {
        var cash = LedgerAccounts.CashAccount(Account);
        var income = LedgerAccounts.DividendIncomeFor(Account);
        var dividend = Journal(cash, 12m, income, new("DividendReceived", "TEST"));
        var takenBack = Journal(cash, 7m, income, new("DividendReceived", "TEST"));
        var reversal = Journal(income, 7m, cash, new("Reversal", "TEST",
            Tags: new Dictionary<string, string> { [LedgerJournalReversal.ReversalOfTag] = takenBack.Entry.JournalEntryId.ToString("D") }));
        var corrected = Journal(cash, 8m, income, new("DividendReceived", "TEST"));
        var correction = Journal(income, 8m, cash, new("Correction", "TEST")) with { SourceJournalEntryId = corrected.Entry.JournalEntryId };
        var trade = Journal(cash, 100m, income, new("trade-fill", "TEST"));
        var other = Journal(LedgerAccounts.CashAccount("other"), 9m, LedgerAccounts.DividendIncomeFor("other"), new("DividendReceived", "TEST"));
        var securities = LedgerAccounts.Securities(LedgerSecurityKey.Unresolved("TEST"), Account);
        var successor = LedgerAccounts.Securities(LedgerSecurityKey.Unresolved("NEWCO"), Account);
        var merger = Journal(successor, 50m, securities, new("Merger", Tags: new Dictionary<string, string> { [OpenLotSuccessors.JournalFingerprintTag] = "x" }));

        var rows = ThreeWayCorporateActionSources.FromLedger(
            [dividend, takenBack, reversal, corrected, correction, trade, other, merger], Account, ActionDate.AddDays(-5), "USD", "urn:ledger");

        rows.Where(row => row.ActionType == ThreeWayCorporateActionSources.PostedCashEntry).Should().ContainSingle()
            .Which.JournalEntryIds.Should().Equal(dividend.Entry.JournalEntryId.ToString("D"));
        rows.Where(row => row.ActionType == ThreeWayCorporateActionSources.PostedLotAction).Select(row => row.Symbol)
            .Should().BeEquivalentTo("TEST", "NEWCO");
    }

    [Fact]
    public void BrokerProjection_IgnoresTheHeldShareCountOnADividendAndKeepsUnknownHistoryUnknown()
    {
        ThreeWayCorporateActionSources.FromBroker(null, ActionDate, ActionDate, "USD", "urn").Should().BeNull();
        var rows = ThreeWayCorporateActionSources.FromBroker(
            [new("div-1", "CashDividend", "TEST", ActionDate, null, 12m, Quantity: 100m), new("split-1", "StockSplit", "TEST", ActionDate, null, 0m, 10m),
                new("late", "StockSplit", "TEST", ActionDate.AddDays(1), null)], ActionDate, ActionDate, "USD", "urn")!;

        rows.Should().HaveCount(2);
        rows[0].Should().Match<ThreeWayCorporateActionDto>(row => row.CashAmount == 12m && row.ShareQuantity == null && row.Currency == "USD");
        rows[1].Should().Match<ThreeWayCorporateActionDto>(row => row.CashAmount == null && row.ShareQuantity == 10m);
    }

    [Fact]
    public async Task SourceRetainedBeforeCorporateActions_StillPassesItsContentHash()
    {
        var store = new FileThreeWayReconciliationEvidenceStore(new ThreeWayReconciliationOptions { RootDirectory = _root });
        await store.SaveSourceAsync(Scope, Snapshot("broker"), default);

        var file = Directory.EnumerateFiles(_root, "*.json", SearchOption.AllDirectories).Single();
        var json = await File.ReadAllTextAsync(file);
        json.Should().NotContain("corporateActions", "an absent field must not change earlier evidence hashes");
        Path.GetFileNameWithoutExtension(file).Should().EndWith(Sha256Digest.ComputeUtf8(json));
        (await store.ReadSourceAsync(Scope, "broker", Cutoff, default)).Should().NotBeNull();

        await store.SaveSourceAsync(Scope, Snapshot("broker", actions: [Dividend("div-1", 12m)]) with { AsOfUtc = Cutoff.AddSeconds(-1) }, default);
        (await store.ReadSourceAsync(Scope, "broker", Cutoff.AddSeconds(-1), default))!.CorporateActions.Should().ContainSingle();
    }

    [Fact]
    public async Task UnbookedAction_OpensOneMissingLedgerCaseThatKeepsItsTrace()
    {
        var fixture = Fixture(new ThreeWayReconciliationOptions { RootDirectory = _root },
            Snapshot("ledger", actions: []), Snapshot("oms"), Snapshot("broker", actions: [Dividend("div-1", 12m)]));

        await fixture.Service.RunAsync(Scope.FinancialAccountId, Access(), new(Scope.LedgerBookId, Scope.AccountingPeriodId, "run-1", Cutoff));

        var item = (await fixture.Queue.GetAllAsync(Access())).Should().ContainSingle().Subject;
        item.Category.Should().Be(ReconciliationBreakCategory.MissingLedgerCoverage);
        item.Reason.Should().StartWith("UnbookedCorporateAction:");
        item.EvidenceLinks.Should().Contain("broker-activity:div-1");
        item.RecommendedAction.Should().Contain("corporate-action case");
    }

    [Fact]
    public async Task Intraday_IsOffByDefaultAndRunsOncePerIntervalWhenSet()
    {
        var off = Fixture(Scheduled(null), Snapshot("ledger"), Snapshot("oms"), Snapshot("broker"));
        (await off.Runner.RunDueAsync(Cutoff)).Should().Be(0);

        var on = Fixture(Scheduled(TimeSpan.FromMinutes(15)), Snapshot("ledger"), Snapshot("oms"), Snapshot("broker"));
        (await on.Runner.RunDueAsync(Cutoff)).Should().Be(1);
        (await on.Runner.RunDueAsync(Cutoff.AddMinutes(1))).Should().Be(0);
        (await on.Runner.RunDueAsync(Cutoff.AddMinutes(15))).Should().Be(1);
        (await on.Service.GetLatestAsync(Scope.FinancialAccountId, Access(), Scope.LedgerBookId, Scope.AccountingPeriodId))!
            .OperationId.Should().StartWith("intraday:2026-11-13T15:");
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(-6, 1)]
    public async Task Intraday_WaitsForAFillStillPosting_ThenReportsItOnceItIsOld(int executedMinutesAgo, int expectedRuns)
    {
        var fill = new ThreeWayFillDto("broker:act-1", "TEST", "Buy", 1m, 100m, null, Cutoff.AddMinutes(executedMinutesAgo), "urn")
        {
            BrokerActivityId = "act-1"
        };
        var fixture = Fixture(Scheduled(TimeSpan.FromMinutes(15)), Snapshot("ledger") with { FillCoverageComplete = true },
            Snapshot("oms"), Snapshot("broker") with { FillCoverageComplete = true, Fills = [fill] });

        (await fixture.Runner.RunDueAsync(Cutoff)).Should().Be(expectedRuns);

        (await fixture.Queue.GetAllAsync(Access())).Should().HaveCount(expectedRuns);
    }

    [Fact]
    public async Task Restart_RepublishesTheLatestRetainedHealth()
    {
        var options = Scheduled(null);
        var metrics = new ThreeWayReconciliationMetrics(new FakeTimeProvider(Cutoff));
        var fill = new ThreeWayFillDto("broker:act-1", "TEST", "Buy", 1m, 100m, null, Cutoff.AddHours(-2), "urn") { BrokerActivityId = "act-1" };
        var fixture = Fixture(options, metrics, Snapshot("ledger") with { FillCoverageComplete = true }, Snapshot("oms"),
            Snapshot("broker") with { FillCoverageComplete = true, Fills = [fill] });
        // Retained by a service without metrics, as if the process that ran it has gone.
        await fixture.Service.RunAsync(Scope.FinancialAccountId, Access(), new(Scope.LedgerBookId, Scope.AccountingPeriodId, "before-restart", Cutoff));
        metrics.HasRun(Scope.FinancialAccountId).Should().BeFalse();

        await fixture.Runner.RunDueAsync(Cutoff);

        metrics.HasRun(Scope.FinancialAccountId).Should().BeTrue();
        ThreeWayReconciliationMetrics.HealthValue(Scope.FinancialAccountId).Should().Be(ThreeWayReconciliationMetrics.Unhealthy);
    }

    private static ThreeWayReconciliationOptions Scheduled(TimeSpan? interval) => new()
    {
        IntradayRunInterval = interval,
        DailyRunAfterUtc = new(23, 59),
        Schedules = [new("tenant", "company", Scope.FinancialAccountId, Scope.LedgerBookId, Scope.AccountingPeriodId, true)]
    };

    private (ThreeWayReconciliationService Service, ThreeWayReconciliationScheduleRunner Runner, FileReconciliationBreakQueueRepository Queue)
        Fixture(ThreeWayReconciliationOptions options, params ThreeWaySourceSnapshotDto[] sources) => Fixture(options, null, sources);

    private (ThreeWayReconciliationService Service, ThreeWayReconciliationScheduleRunner Runner, FileReconciliationBreakQueueRepository Queue)
        Fixture(ThreeWayReconciliationOptions options, ThreeWayReconciliationMetrics? metrics, params ThreeWaySourceSnapshotDto[] sources)
    {
        var root = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        options.RootDirectory = root;
        var reader = Substitute.For<IThreeWayReconciliationSourceReader>();
        reader.AuthorizeAsync(default, default!, default, default).ReturnsForAnyArgs(Scope);
        reader.ReadAsync(default!, default).ReturnsForAnyArgs(sources);
        var clock = new FakeTimeProvider(Cutoff);
        var queue = new FileReconciliationBreakQueueRepository(root, NullLogger<FileReconciliationBreakQueueRepository>.Instance);
        var service = new ThreeWayReconciliationService(reader, new FileThreeWayReconciliationEvidenceStore(options), queue, options, clock);
        return (service, new ThreeWayReconciliationScheduleRunner(reader, service, options,
            NullLogger<ThreeWayReconciliationScheduleRunner>.Instance, metrics: metrics, timeProvider: clock), queue);
    }

    private static IReadOnlyList<ThreeWayReconciliationCheckDto> Compare(IReadOnlyList<ThreeWaySourceSnapshotDto> sources)
        => ThreeWayReconciliationComparer.Compare(sources, Cutoff, new ThreeWayReconciliationOptions());

    private static ThreeWaySourceSnapshotDto Snapshot(string name, decimal quantity = 10m, decimal cash = 1_000m,
        IReadOnlyList<ThreeWayCorporateActionDto>? actions = null)
        => new(name, Cutoff, "evidence:" + name, cash, [new(SecurityId, "TEST", quantity, 1_000m)],
            ThreeWayReconciliationOptions.SupportedBasisConvention, [], "simulated")
        { CorporateActions = actions };

    private static ThreeWayCorporateActionDto Dividend(string id, decimal amount)
        => new("broker:" + id, "CashDividend", "TEST", ActionDate, amount, null, "USD", "urn:broker") { BrokerActivityId = id };

    private static ThreeWayCorporateActionDto Split(string id)
        => new("broker:" + id, "StockSplit", "TEST", ActionDate, null, 10m, "USD", "urn:broker") { BrokerActivityId = id };

    private static ThreeWayCorporateActionDto Posted(string id, string? symbol, decimal? cash, DateOnly date)
        => new("ledger:" + id, ThreeWayCorporateActionSources.PostedCashEntry, symbol, date, cash, null, "USD", "urn:ledger") { JournalEntryIds = [id] };

    private static LedgerJournalEntryRecord Journal(LedgerAccount debit, decimal amount, LedgerAccount credit, JournalEntryMetadata metadata)
    {
        var id = Guid.NewGuid();
        var time = new DateTimeOffset(ActionDate.ToDateTime(new(12, 0)), TimeSpan.Zero);
        return new(new JournalEntry(id, time, "Synthetic",
        [
            new(Guid.NewGuid(), id, time, debit, amount, 0m, "Synthetic"),
            new(Guid.NewGuid(), id, time, credit, 0m, amount, "Synthetic")
        ], metadata), Scope.LedgerBookId, Scope.AccountingPeriodId, null, null, 1, time);
    }

    private static ReconciliationBreakQueueScope Access() => new("tenant", "company");

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
