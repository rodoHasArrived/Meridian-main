using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.PrivateCapital;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// A fund short 1,000 shares before a $0.50 ex-date owes its lender $500. The monthly run must keep
/// that month open until the payment in lieu is journalled through the short-carry intake or an
/// operator records why none is due.
/// </summary>
public sealed class AutomatedJournalShortDividendTests
{
    private const string Fund = "fund-alpha";
    private static readonly Guid BookId = Guid.Parse("5d000000-0000-0000-0000-0000000000b1");
    private static readonly Guid LotRecordId = Guid.Parse("5d000000-0000-0000-0000-0000000000a1");
    private static readonly Guid SecurityId = Guid.Parse("5d000000-0000-0000-0000-0000000000c1");
    private static readonly Guid ActionId = Guid.Parse("5d000000-0000-0000-0000-0000000000d1");
    private static readonly DateOnly ExDate = new(2026, 7, 9);
    private static readonly DateOnly PayDate = new(2026, 7, 23);
    private static readonly DateTimeOffset DueAt = new(2026, 8, 1, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task AShortHolding_KeepsTheMonthOpenAndNamesTheAmountOwed()
    {
        var fixture = await CreateAsync(("short-account", -1_000m));

        var run = (await fixture.Worker.RunDueAsync(DueAt)).Runs.Should().ContainSingle().Subject;

        run.State.Should().Be(AutomatedJournalScheduleStateDto.NeedsInvestigation);
        run.NextPeriodId.Should().BeNull("the month still has a payment to record");
        run.Blockers.Should().ContainSingle().Which.Should()
            .Contain("XYZ").And.Contain("payment in lieu of USD 500.00").And.Contain("short-account").And.Contain("2026-07-09");
        (await fixture.Store.GetAsync("dividends"))!.PeriodId.Should().Be("2026-07");
    }

    [Fact]
    public async Task ALongAndAShortInOneMonth_DraftsTheDividendAndStillShowsThePaymentOwed()
    {
        var fixture = await CreateAsync(("long-account", 400m), ("short-account", -1_000m));

        var run = (await fixture.Worker.RunDueAsync(DueAt)).Runs.Should().ContainSingle().Subject;

        run.State.Should().Be(AutomatedJournalScheduleStateDto.NeedsInvestigation);
        run.JournalEntryIds.Should().ContainSingle("the long holding's dividend is still drafted");
        run.Blockers.Should().ContainSingle().Which.Should().Contain("payment in lieu of USD 500.00");
        run.NextPeriodId.Should().BeNull("after advancing, the month could no longer be cleared");
    }

    [Fact]
    public async Task TheShortCarryJournal_ClearsTheMonth()
    {
        var fixture = await CreateAsync(("short-account", -1_000m));
        await fixture.Worker.RunDueAsync(DueAt);
        var charge = await fixture.Runner.RunShortCarryIntakeAsync(PaymentInLieu(1_000m));
        await RearmAsync(fixture);

        var run = (await fixture.Worker.RunDueAsync(DueAt)).Runs.Should().ContainSingle().Subject;

        run.State.Should().Be(AutomatedJournalScheduleStateDto.DraftReady, string.Join(" ", run.Blockers));
        run.JournalEntryIds.Should().Equal(charge.Intake.Created.Single().JournalEntryId);
        run.Summary.Should().Contain("payment in lieu of USD 500.00");
        run.NextPeriodId.Should().Be("2026-08");
    }

    [Theory]
    [InlineData(ManualJournalEntryStatusDto.Draft, false)]
    [InlineData(ManualJournalEntryStatusDto.Posted, true)]
    public async Task TheCloseLane_WaitsForTheShortCarryJournalToBePosted(ManualJournalEntryStatusDto status, bool ready)
    {
        var fixture = await CreateAsync(("short-account", -1_000m));
        // Paid in August, a month after the ex-date it belongs to.
        await fixture.Runner.RunShortCarryIntakeAsync(PaymentInLieu(1_000m));
        await fixture.Worker.RunDueAsync(DueAt);
        var retained = await fixture.Workbench.GetWorkbenchAsync(Fund, BookId, tenantId: "tenant-alpha", companyId: "company-alpha");
        var workbench = Substitute.For<IManualJournalEntryWorkbenchService>();
        workbench.GetWorkbenchAsync(default, default, default, default, default).ReturnsForAnyArgs(retained with
        {
            Drafts = [retained.Drafts.Single() with { Status = status, PeriodId = "2026-08", AccountingDate = new DateOnly(2026, 8, 3), EntityId = null }]
        });

        var cockpit = await new PrivateCapitalCloseCockpitService(workbench, null, automatedJournalScheduleStatusSource: fixture.Store)
            .GetCockpitAsync(Fund, BookId, periodId: "2026-07", entityId: "entity-alpha", tenantId: "tenant-alpha", companyId: "company-alpha");

        cockpit.Lanes.Single(static lane => lane.LaneId == "scheduled-accruals").IsReady.Should().Be(ready);
    }

    [Theory]
    [InlineData(600, "2026-07-23", "USD 300.00 is recorded")]
    [InlineData(1000, "2026-08-23", "payment in lieu of USD 500.00")]
    public async Task AChargeForLessOrForAnotherPayDate_DoesNotClearTheMonth(int quantity, string payDate, string reason)
    {
        var fixture = await CreateAsync(("short-account", -1_000m));
        await fixture.Runner.RunShortCarryIntakeAsync(PaymentInLieu(quantity, DateOnly.Parse(payDate)));

        var run = (await fixture.Worker.RunDueAsync(DueAt)).Runs.Should().ContainSingle().Subject;

        run.State.Should().Be(AutomatedJournalScheduleStateDto.NeedsInvestigation);
        run.NextPeriodId.Should().BeNull();
        run.Blockers.Should().ContainSingle().Which.Should().Contain(reason);
    }

    [Fact]
    public async Task AnAcknowledgedPayment_ClearsTheMonthAndStaysInItsHistory()
    {
        var fixture = await CreateAsync(("short-account", -1_000m));
        await fixture.Worker.RunDueAsync(DueAt);
        await RearmAsync(fixture, new ShortDividendAcknowledgement(ActionId, "short-account",
            "Lot covered before the charge; booked in journal 41", "evidence://journals/41", "controller", DueAt));

        var run = (await fixture.Worker.RunDueAsync(DueAt)).Runs.Should().ContainSingle().Subject;

        run.State.Should().Be(AutomatedJournalScheduleStateDto.NoDraftRequired);
        run.NextPeriodId.Should().Be("2026-08");
        var retained = (await fixture.Store.GetAsync("dividends"))!;
        retained.ShortDividendAcknowledgements.Should().BeEmpty("an acknowledgement covers one period");
        retained.RunHistory.Single(history => history.PeriodId == "2026-07").Summary.Should()
            .Contain("Acknowledged by controller").And.Contain("Lot covered before the charge").And.Contain("evidence://journals/41");
    }

    [Fact]
    public async Task AnAcknowledgementForAnotherAccount_ClearsNothing()
    {
        var fixture = await CreateAsync(("short-account", -1_000m));
        await RearmAsync(fixture, new ShortDividendAcknowledgement(ActionId, "other-account", "Booked", "evidence://journals/41", "controller", DueAt));

        var run = (await fixture.Worker.RunDueAsync(DueAt)).Runs.Should().ContainSingle().Subject;

        run.State.Should().Be(AutomatedJournalScheduleStateDto.NeedsInvestigation);
    }

    [Theory]
    [InlineData("", "evidence://journals/41", "controller")]
    [InlineData("Booked", " ", "controller")]
    [InlineData("Booked", "evidence://journals/41", null)]
    public async Task AnAcknowledgementNeedsAReasonEvidenceAndAnActor(string reason, string evidence, string? actor)
    {
        var fixture = await CreateAsync(("short-account", -1_000m));

        await FluentActions.Awaiting(() => RearmAsync(fixture, new ShortDividendAcknowledgement(ActionId, "short-account", reason, evidence, actor)))
            .Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task AScheduleRetainedBeforeAcknowledgements_StillLoads()
    {
        var directory = Path.Combine(Path.GetTempPath(), "short-dividend-schedule-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var fixture = await CreateAsync(("short-account", -1_000m));
            var path = Path.Combine(directory, "schedules.json");
            await new FileAutomatedJournalScheduleStore(path).SaveAsync((await fixture.Store.GetAsync("dividends"))! with { Version = 0 });
            var json = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(path))!;
            json["workItems"]![0]!.AsObject().Remove("shortDividendAcknowledgements").Should().BeTrue();
            await File.WriteAllTextAsync(path, json.ToJsonString());

            (await new FileAutomatedJournalScheduleStore(path).GetAsync("dividends"))!.ShortDividendAcknowledgements.Should().BeEmpty();
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task RearmAsync(Fixture fixture, params ShortDividendAcknowledgement[] acknowledgements)
    {
        var retained = (await fixture.Store.GetAsync("dividends"))!;
        await fixture.Store.SaveAsync(retained with
        {
            State = AutomatedJournalScheduleStateDto.Scheduled,
            LastScheduledForUtc = null,
            JournalEntryIds = [],
            Blockers = [],
            ShortDividendAcknowledgements = acknowledgements
        });
    }

    private static RunShortCarryDraftIntakeRequest PaymentInLieu(decimal quantity, DateOnly? payDate = null)
        => new(Fund, BookId, "ops-user", new ShortCarryInstruction(
            LotRecordId, "short-lot-1", OpenLotDirection.Short, ShortCarryKind.PaymentInLieu,
            ExDate, payDate ?? PayDate, quantity, ReferencePrice: null, AnnualRate: null, DaysPerYear: null,
            AmountPerUnit: 0.50m, Currency: "USD", FunctionalCurrency: "USD", SourceEvidenceId: "dividend-notice-xyz"),
            EntityId: "entity-alpha", TenantId: "tenant-alpha", CompanyId: "company-alpha");

    private static async Task<Fixture> CreateAsync(params (string Account, decimal Quantity)[] holdings)
    {
        var configurationStore = new InMemoryAccountingConfigurationStore();
        await configurationStore.SaveAsync(new AccountingConfigurationWorkspaceDto(
            Fund, LedgerBookId: null, AccountingConfigurationStatusDto.Draft, "test", DateTimeOffset.UtcNow,
            LedgerBooks: [],
            ChartOfAccounts:
            [
                Node("Assets:Dividend Receivable", "Dividend Receivable", "Asset"),
                Node("Income:Dividend Income", "Dividend Income", "Revenue"),
                Node("Expenses:Dividend Expense", "Dividend Expense", "Expense"),
                Node("Assets:Cash", "Cash", "Asset")
            ],
            JournalTemplates: [], PostingRules: [], ValidationIssues: [], AuditTrail: [],
            TenantId: "tenant-alpha", CompanyId: "company-alpha"));
        var configuration = new AccountingConfigurationService(configurationStore, new InMemoryAccountingActionAuditStore());
        var drafts = new InMemoryManualJournalEntryDraftStore();
        var workbench = new ManualJournalEntryWorkbenchService(drafts, configuration, new InMemoryAccountingActionAuditStore());

        var ledger = Substitute.For<ILedgerJournalStore>();
        ledger.GetLedgerBookAsync(BookId, Arg.Any<CancellationToken>()).Returns(new LedgerBookRecord(
            BookId, Fund, Guid.NewGuid(), FundStructureNodeKindDto.Fund, "Primary book", "USD", DueAt, DueAt));
        ledger.GetTaxLotsByIdsAsync(BookId, Arg.Any<IReadOnlyList<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(new[] { ShortLot() });

        var securityMaster = Substitute.For<ISecurityMasterQueryService>();
        securityMaster.GetCorporateActionsAsync(SecurityId, Arg.Any<CancellationToken>()).Returns(new[]
        {
            new CorporateActionDto(ActionId, SecurityId, CorporateActionEventTypes.Dividend, ExDate, PayDate, 0.50m, "USD",
                null, null, null, null, null, null, null, RecordDate: ExDate)
        });
        securityMaster.GetByIdAsOfAsync(SecurityId, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(
            new SecurityDetailDto(SecurityId, "Equity", SecurityStatusDto.Active, "XYZ Corp", "USD",
                JsonSerializer.SerializeToElement(new { primaryListingMic = "XNYS" }), JsonSerializer.SerializeToElement(new { }),
                [], [], 1, DueAt.AddYears(-5), null));

        var runner = new AutomatedJournalIntakeRunner(
            new AutomatedJournalDraftIntakeService(workbench, drafts, configuration),
            new FeeScheduleAccrualEventProducer(),
            new CorporateActionDividendEventProducer(securityMaster),
            ledgerJournalStore: ledger);
        var store = new InMemoryAutomatedJournalScheduleStore();
        await store.SaveAsync(new AutomatedJournalScheduleWorkItem(
            "dividends", AutomatedJournalScheduleKind.DividendCapture, Fund, BookId, "2026-07", "entity-alpha", "USD",
            new DateOnly(2026, 7, 1), new DateOnly(2026, 7, 31), new DateOnly(2026, 8, 1), new TimeOnly(9, 0), "UTC",
            "automated-journal-scheduler", TenantId: "tenant-alpha", CompanyId: "company-alpha",
            PositionSnapshotScopes: [new AutomatedJournalPositionSnapshotScope("run-alpha", "short-account")]));
        var worker = new AutomatedJournalScheduledWorker(
            store, runner, NullLogger<AutomatedJournalScheduledWorker>.Instance, new Holdings(holdings));
        return new Fixture(worker, runner, store, workbench);
    }

    private static ChartOfAccountsNodeDto Node(string path, string name, string type) => new(path, path, name, type);

    private static LedgerTaxLotRecord ShortLot()
    {
        var evidence = new RetainedEvidenceIdentityDto("acquisition-evidence", "evidence://synthetic/short-open", new string('a', 64),
            "Synthetic", LotRecordId.ToString("D"), "Accepted", "synthetic-source-validation", DueAt,
            new DateOnly(2026, 6, 1), 1, DueAt, "synthetic-source-validation", "OpenLotAcquisition", LotRecordId.ToString("D"));
        var batch = Guid.NewGuid();
        return new LedgerTaxLotRecord(LotRecordId, BookId,
            LedgerAccounts.ShortSecuritiesPayable(LedgerSecurityKey.Unresolved("XYZ")), "short-lot-1", new DateOnly(2026, 6, 1),
            1_000m, 1_000m, 50m, "USD", DueAt, DueAt, Version: 1,
            OriginatingMutationBatchId: batch, LastMutationBatchId: batch, SecurityId: SecurityId, BookPositionId: Guid.NewGuid(),
            Acquisition: new OpenLotAcquisitionDto(LotQuantityBasis.Units, "USD", "USD", 1m, 50_000m, 50_000m,
                new DateOnly(2026, 6, 1), null, [evidence])
            { Direction = OpenLotDirection.Short });
    }

    private sealed record Fixture(
        AutomatedJournalScheduledWorker Worker, AutomatedJournalIntakeRunner Runner, InMemoryAutomatedJournalScheduleStore Store,
        ManualJournalEntryWorkbenchService Workbench);

    /// <summary>Each account's holding in the snapshot of the evening before the ex-date.</summary>
    private sealed class Holdings((string Account, decimal Quantity)[] holdings) : IAutomatedJournalDividendPositionResolver
    {
        public Task<AutomatedJournalDividendPositionResolution> ResolveAsync(
            AutomatedJournalScheduleWorkItem workItem, DateTimeOffset evaluatedAtUtc, CancellationToken ct = default)
        {
            var asOf = new DateTimeOffset(2026, 7, 8, 20, 0, 0, TimeSpan.Zero);
            var evidence = new JournalEvidenceReference("snapshot-2026-07-08", "evidence://position-snapshots/2026-07-08",
                "position-snapshot", "position-snapshot-store", asOf, "automated-journal", "short-account");
            return Task.FromResult(new AutomatedJournalDividendPositionResolution(
                holdings.Select(held => new DividendAccrualPosition("XYZ", held.Quantity, SecurityId, held.Account, asOf, [evidence])).ToArray(),
                [new OperationsEvidenceLinkDto(evidence.EvidenceId, "Position snapshot", evidence.Uri, evidence.SourceSystem, asOf)],
                []));
        }
    }
}
