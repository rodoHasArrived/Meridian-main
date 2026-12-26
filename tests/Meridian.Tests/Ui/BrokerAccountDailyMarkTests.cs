using FluentAssertions;
using Meridian.Application.Accounting;
using Meridian.Application.Composition;
using Meridian.Contracts.Catalog;
using Meridian.Contracts.Domain;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Tests.Storage;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.Ui;

/// <summary>
/// Marks a broker account day after day against a ledger that holds what the platform really posts:
/// fill journals without an entity, and valuation journals with one.
/// </summary>
public sealed class BrokerAccountDailyMarkTests
{
    private const string Entity = "entity-a";
    private static readonly Guid BookId = Guid.NewGuid();
    private static readonly Guid Aapl = Guid.NewGuid();
    private static readonly Guid Bond = Guid.NewGuid();
    private static readonly string Account = Guid.NewGuid().ToString("D");
    private static readonly DateTimeOffset Day1 = DateTimeOffset.Parse("2026-07-13T22:00:00Z");

    private readonly List<LedgerJournalEntryRecord> _journals = [];
    private readonly Dictionary<DateOnly, decimal> _closes = [];
    private IReadOnlyList<PositionRecord> _held = [];
    private SecurityStatusDto _status = SecurityStatusDto.Active;

    [Fact]
    public async Task EachDaysMark_MovesTheHoldingToItsMarketValue()
    {
        Fill(Day1.AddHours(-4), debit: 1_000m);
        Hold(10m, 100m);

        (await MarkAsync(Day1, close: 110m)).Should().Be(100m);
        (await MarkAsync(Day1.AddDays(1), close: 112m)).Should().Be(20m, "yesterday's mark and the cost are both already carried");
        (await MarkAsync(Day1.AddDays(2), close: 95m)).Should().Be(-170m);

        SecuritiesBalance().Should().Be(950m);
        Unrealized().Should().Be(-50m);
    }

    [Fact]
    public async Task PartialSale_LeavesTheRestAtMarketValue()
    {
        Fill(Day1.AddHours(-4), debit: 1_000m);
        Hold(10m, 100m);
        await MarkAsync(Day1, close: 110m);

        Fill(Day1.AddDays(1).AddHours(-4), credit: 600m);
        Hold(4m, 100m);
        await MarkAsync(Day1.AddDays(1), close: 112m);

        SecuritiesBalance().Should().Be(448m);
        Unrealized().Should().Be(48m);
    }

    [Fact]
    public async Task FullSale_ReleasesTheRemainingMarkOnce()
    {
        Fill(Day1.AddHours(-4), debit: 1_000m);
        Hold(10m, 100m);
        await MarkAsync(Day1, close: 110m);
        Fill(Day1.AddDays(1).AddHours(-4), credit: 1_000m);
        _held = [];

        (await MarkAsync(Day1.AddDays(1), close: 112m)).Should().Be(-100m);

        SecuritiesBalance().Should().Be(0m);
        Unrealized().Should().Be(0m);
        (await ResolveAsync(Day1.AddDays(2))).Positions.Should().BeEmpty("nothing is left to release");
    }

    [Fact]
    public async Task ScheduledRun_StillDraftsTheReleaseOfASoldHolding()
    {
        Fill(Day1.AddHours(-4), debit: 1_000m);
        Hold(10m, 100m);
        await MarkAsync(Day1, close: 110m);
        Fill(Day1.AddDays(1).AddHours(-4), credit: 1_000m);
        _held = [];
        var asOf = Day1.AddDays(1);
        var quotes = Substitute.For<IMarkPriceSource>();
        quotes.GetMarkPriceAsync("AAPL", Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(call => new MarkPriceQuote(112m, "official-close", "price://aapl", PriceAsOf: call.Arg<DateOnly>()));
        // The ledger's default setting refuses a background run that does not name its tenant.
        var ledger = Substitute.For<ILedgerJournalStore>();
        ledger.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>()).Returns(_ =>
            FundScopeTenantAuthority.CurrentTenantId == "tenant-a" ? _journals.ToArray() : throw new TenantScopeRejectedException("ledger journal entries"));

        var run = await RunScheduleAsync(ledger, quotes, asOf);

        run.JournalEntryIds.Should().ContainSingle(run.Summary + string.Join(" ", run.Blockers));
        FundScopeTenantAuthority.CurrentTenantId.Should().BeNull("the tenant must not outlive the run");
    }

    [Theory]
    [InlineData(true, DailyValuationScheduleStateDto.NoAdjustment)]
    [InlineData(false, DailyValuationScheduleStateDto.Blocked)]
    public async Task SoldHoldingWithoutAPrice_BlocksOnlyAHeldBondThatIsNotExcluded(bool excluded, DailyValuationScheduleStateDto expected)
    {
        // The bond is valued elsewhere. Blocking the run would also refuse to confirm its value.
        Fill(Day1.AddHours(-4), debit: 1_000m);
        Hold(10m, 100m);
        await MarkAsync(Day1, close: 110m);
        Fill(Day1.AddDays(1).AddHours(-4), credit: 1_000m);
        _held = [new PositionRecord("BOND1", 5_000m, 98m, 0m, 0m) { SecurityId = Bond }];

        var run = await RunScheduleAsync(Store(), Substitute.For<IMarkPriceSource>(), Day1.AddDays(1),
            excluded ? [new DailyValuationExclusionDto(Bond, null, "Bond position valuation", "evidence://bond/1", "controller", Day1)] : []);

        run.State.Should().Be(expected, run.Summary);
        run.Blockers.Should().Contain(blocker => blocker.StartsWith("AAPL"), "the leftover mark still needs review");
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task ScheduledRun_ReadsTheDatabaseLedgerUnderTheDefaultTenantSetting()
    {
        await using var database = await LedgerPostgresTestDatabase.CreateAsync();
        var ledger = new PostgresLedgerJournalStore(database.Options, new RetainedAuthorityFundScopeTenantAccessor(), TenantScopeEnforcementOptions.FailClosed);

        var run = await RunScheduleAsync(ledger, Substitute.For<IMarkPriceSource>(), Day1);

        run.State.Should().Be(DailyValuationScheduleStateDto.NoAdjustment, run.Summary);
    }

    private async Task<DailyValuationScheduledRunResult> RunScheduleAsync(ILedgerJournalStore ledger, IMarkPriceSource quotes, DateTimeOffset asOf,
        IReadOnlyList<DailyValuationExclusionDto>? exclusions = null)
    {
        var positions = PositionService(asOf, ledger);
        var drafts = new InMemoryManualJournalEntryDraftStore();
        var configuration = new AccountingConfigurationService(new InMemoryAccountingConfigurationStore(), new InMemoryAccountingActionAuditStore());
        var runner = new AutomatedJournalIntakeRunner(
            new AutomatedJournalDraftIntakeService(
                new ManualJournalEntryWorkbenchService(drafts, configuration, new InMemoryAccountingActionAuditStore()), drafts, configuration),
            new FeeScheduleAccrualEventProducer(),
            dailyMarkToMarketService: new DailyMarkToMarketService(quotes, new LedgerMarkToMarketCarryingValueSource(ledger)),
            dailyValuationPositionService: positions);
        var schedules = new InMemoryDailyValuationPortfolioSource();
        await schedules.SaveAsync(WorkItem() with { NextRunAtUtc = asOf, Exclusions = exclusions ?? [] });

        var batch = await new DailyValuationScheduledWorker(schedules, runner, NullLogger<DailyValuationScheduledWorker>.Instance, positions)
            .RunDueAsync(asOf);

        return batch.Runs.Should().ContainSingle().Subject;
    }

    [Fact]
    public async Task SaleNotYetInTheLedger_IsReportedAndNotWrittenOff()
    {
        Fill(Day1.AddHours(-4), debit: 1_000m);
        Hold(10m, 100m);
        await MarkAsync(Day1, close: 110m);
        _held = [];

        var resolution = await ResolveAsync(Day1.AddDays(1));

        resolution.IsReady.Should().BeTrue();
        resolution.Positions.Should().BeEmpty();
        resolution.Notes.Should().ContainSingle().Which.Should().Contain("AAPL").And.Contain("1000");
    }

    [Fact]
    public async Task ReversedMark_LeavesNothingToRelease()
    {
        Fill(Day1.AddHours(-4), debit: 1_000m);
        Hold(10m, 100m);
        await MarkAsync(Day1, close: 110m);
        var mark = _journals[^1].Entry;
        Post(Day1.AddHours(2), "prior-period-adjustment",
            mark.Lines.Select(line => (line.Account, line.Credit, line.Debit, line.Dimensions)).ToArray());
        Fill(Day1.AddDays(1).AddHours(-4), credit: 1_000m);
        _held = [];

        var resolution = await ResolveAsync(Day1.AddDays(1));

        resolution.Positions.Should().BeEmpty();
        resolution.Notes.Should().BeEmpty();
    }

    [Fact]
    public async Task RetiredSecurity_IsReportedAndDoesNotBlock()
    {
        Fill(Day1.AddHours(-4), debit: 1_000m);
        Hold(10m, 100m);
        await MarkAsync(Day1, close: 110m);
        Fill(Day1.AddDays(1).AddHours(-4), credit: 1_000m);
        _held = [];
        _status = SecurityStatusDto.Inactive;

        var resolution = await ResolveAsync(Day1.AddDays(1));

        resolution.IsReady.Should().BeTrue();
        resolution.Positions.Should().BeEmpty();
        resolution.Notes.Should().ContainSingle().Which.Should().Contain("Inactive");
    }

    [Fact]
    public async Task SoldHoldingStillOnATickerKeyedAccount_IsNotReleased()
    {
        // The carrying value merges ticker-keyed cost, so releasing would write that cost off too.
        Post(Day1.AddDays(-30), "trade-fill",
            (LedgerAccounts.Securities(LedgerSecurityKey.Unresolved("AAPL"), Account), 1_000m, 0m, null),
            (LedgerAccounts.Cash, 0m, 1_000m, null));
        Hold(10m, 100m);
        await MarkAsync(Day1, close: 110m);
        _held = [];

        var resolution = await ResolveAsync(Day1.AddDays(1));

        resolution.Positions.Should().BeEmpty();
        resolution.Notes.Should().ContainSingle().Which.Should().Contain("reclassed");
    }

    [Fact]
    public async Task AccountSharedWithAnotherEntity_IsNotReleasedWhenSomeJournalsNameNoEntity()
    {
        Fill(Day1.AddHours(-4), debit: 1_000m);
        Hold(10m, 100m);
        await MarkAsync(Day1, close: 110m);
        Post(Day1.AddHours(1), "trade-fill",
            (Securities, 500m, 0m, new LedgerLineDimensionSet(EntityId: "entity-b")),
            (LedgerAccounts.Cash, 0m, 500m, new LedgerLineDimensionSet(EntityId: "entity-b")));
        Fill(Day1.AddDays(1).AddHours(-4), credit: 1_000m);
        _held = [];

        var resolution = await ResolveAsync(Day1.AddDays(1));

        resolution.Positions.Should().BeEmpty();
        resolution.Notes.Should().ContainSingle().Which.Should().Contain("other entities");
    }

    [Fact]
    public async Task SoldHoldingWithoutAPrice_DoesNotStopHeldPositionsFromBeingMarked()
    {
        var msft = Guid.NewGuid();
        Fill(Day1.AddHours(-4), debit: 1_000m);
        Hold(10m, 100m);
        await MarkAsync(Day1, close: 110m);
        Fill(Day1.AddDays(1).AddHours(-4), credit: 1_000m);
        var quotes = Substitute.For<IMarkPriceSource>();
        quotes.GetMarkPriceAsync("MSFT", Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(call => new MarkPriceQuote(210m, "official-close", "price://msft", PriceAsOf: call.Arg<DateOnly>()));

        var run = await RunAsync(quotes, Day1.AddDays(1),
        [
            new MarkToMarketPosition("MSFT", 1m, 200m, Account, SecurityId: msft),
            new MarkToMarketPosition("AAPL", 0m, 0m, Account, SecurityId: Aapl)
        ]);

        run.Approvals.Should().ContainSingle().Which.Draft.Metadata.Symbol.Should().Be("MSFT");
        run.RejectedMarks.Should().ContainSingle().Which.Symbol.Should().Be("AAPL");
    }

    private static LedgerAccount Securities => LedgerAccounts.Securities(LedgerSecurityKey.From(Aapl, "AAPL"), Account);

    private void Hold(decimal quantity, decimal cost)
        => _held = [new PositionRecord("AAPL", quantity, cost, 0m, 0m) { SecurityId = Aapl }];

    // A sale at cost keeps realized gains out of the way of what these tests check.
    private void Fill(DateTimeOffset at, decimal debit = 0m, decimal credit = 0m)
        => Post(at, "trade-fill", (Securities, debit, credit, null), (LedgerAccounts.Cash, credit, debit, null));

    private void Post(DateTimeOffset at, string activity,
        params (LedgerAccount Account, decimal Debit, decimal Credit, LedgerLineDimensionSet? Dimensions)[] lines)
    {
        var id = Guid.NewGuid();
        Retain(new JournalEntry(id, at, activity, lines.Select(line => new LedgerEntry(Guid.NewGuid(), id, at, line.Account,
            line.Debit, line.Credit, activity, line.Dimensions)).ToArray(), new JournalEntryMetadata(ActivityType: activity)));
    }

    private void Retain(JournalEntry entry)
    {
        entry.IsBalanced.Should().BeTrue();
        _journals.Add(new LedgerJournalEntryRecord(entry, BookId, Guid.NewGuid(), null, null, _journals.Count + 1, entry.Timestamp));
    }

    private async Task<decimal> MarkAsync(DateTimeOffset asOf, decimal close)
    {
        var date = DateOnly.FromDateTime(asOf.UtcDateTime);
        _closes[date] = close;
        var resolution = await ResolveAsync(asOf);
        resolution.Blockers.Should().BeEmpty();
        var quotes = Substitute.For<IMarkPriceSource>();
        quotes.GetMarkPriceAsync("AAPL", Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(call => new MarkPriceQuote(_closes[call.Arg<DateOnly>()], "official-close", "price://aapl", PriceAsOf: call.Arg<DateOnly>()));

        var run = await RunAsync(quotes, asOf, resolution.Positions);

        var draft = run.Approvals.Should().ContainSingle().Subject.Draft;
        ValuationMarkEvidenceGuard.EnsureValid(draft);
        var id = Guid.NewGuid();
        Retain(new JournalEntry(id, asOf, draft.Description, draft.Lines.Select(line => new LedgerEntry(Guid.NewGuid(), id, asOf,
            line.account, line.debit, line.credit, draft.Description, line.dimensions)).ToArray(), draft.Metadata));
        return run.Projection!.NetMarkAdjustment;
    }

    private Task<DailyMarkToMarketRun> RunAsync(IMarkPriceSource quotes, DateTimeOffset asOf, IReadOnlyList<MarkToMarketPosition> positions)
        => new DailyMarkToMarketService(quotes, new LedgerMarkToMarketCarryingValueSource(Store())).PrepareAsync(
            new DailyMarkToMarketRequest(new DailyPortfolioPricingPolicy("fund-a", "policy-a", "Daily close", "market-close",
                "controller", Day1.AddDays(-1)), "2026-07", asOf, "USD", positions, "preparer", "Daily close",
                LedgerBookId: BookId, EntityId: Entity));

    private Task<DailyValuationPositionResolution> ResolveAsync(DateTimeOffset asOf)
        => PositionService(asOf).ResolveConfiguredAsync(WorkItem(), asOf);

    private static DailyValuationScheduleWorkItem WorkItem()
        => DailyValuationPositionServiceTests.WorkItem() with
        {
            LedgerBookId = BookId,
            EntityId = Entity,
            PositionSnapshotScopes = [new("run-a", Account)]
        };

    private DailyValuationPositionService PositionService(DateTimeOffset asOf, ILedgerJournalStore? ledger = null)
    {
        var snapshots = Substitute.For<IPositionSnapshotStore>();
        snapshots.GetSnapshotHistoryAsync("run-a", Account, Arg.Any<PositionSnapshotOwnerScope>(), Arg.Any<DateTimeOffset>(),
                Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(_ => One(new AccountSnapshotRecord("run-a", Account, "Broker", "Brokerage", 0m, 0m, 0m, 0m, _held,
                asOf.AddMinutes(-15), "tenant-a", "company-a", "fund-a", BookId, Entity)));
        var registry = Substitute.For<ICanonicalSymbolRegistry>();
        registry.GetDefinition("AAPL").Returns(new CanonicalSymbolDefinition
        {
            Canonical = "AAPL",
            DisplayName = "Apple Inc.",
            SecurityId = Aapl,
            AssetClass = "Equity",
            Currency = "USD",
            Aliases = ["AAPL"]
        });
        var detail = DailyValuationPositionServiceTests.SecurityDetail(_status, "USD") with { SecurityId = Aapl };
        var master = Substitute.For<ISecurityMasterQueryService>();
        master.GetRecordedByIdAsOfAsync(Aapl, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(detail);
        registry.GetDefinition("BOND1").Returns(new CanonicalSymbolDefinition
        {
            Canonical = "BOND1",
            DisplayName = "Bond 1",
            SecurityId = Bond,
            AssetClass = "Bond",
            Currency = "USD",
            Aliases = ["BOND1"]
        });
        master.GetRecordedByIdAsOfAsync(Bond, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(DailyValuationPositionServiceTests.SecurityDetail(SecurityStatusDto.Active, "USD") with
            {
                SecurityId = Bond,
                AssetClass = "Bond",
                Identifiers = [new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, "BOND1", true, Day1.AddYears(-1))]
            });
        return new DailyValuationPositionService(snapshots, registry, master, ledger ?? Store());
    }

    private ILedgerJournalStore Store()
    {
        var store = Substitute.For<ILedgerJournalStore>();
        store.QueryAsync(Arg.Any<LedgerJournalEntryQuery>(), Arg.Any<CancellationToken>()).Returns(_ => _journals.ToArray());
        return store;
    }

    private decimal SecuritiesBalance() => Sum(account => account.Name == LedgerAccounts.SecuritiesAccountName);

    private decimal Unrealized() => -Sum(account => account.Name is "Unrealized Gain" or "Unrealized Loss");

    private decimal Sum(Func<LedgerAccount, bool> selected) => _journals.SelectMany(record => record.Entry.Lines)
        .Where(line => selected(line.Account)).Sum(line => line.Debit - line.Credit);

    private static async IAsyncEnumerable<AccountSnapshotRecord> One(AccountSnapshotRecord snapshot)
    {
        await Task.Yield();
        yield return snapshot;
    }
}
