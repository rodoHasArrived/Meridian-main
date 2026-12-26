using System.Text.Json;
using FluentAssertions;
using Meridian.Application.Accounting;
using Meridian.Contracts.Catalog;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Operations;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.PrivateCapital;
using Meridian.Ui.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// A listed option cannot be marked by quantity times price. One in the book blocks the whole daily
/// batch until the operator excludes it on the schedule; the batch then marks the shares, names the
/// option everywhere the batch is read, and leaves the close open for it.
/// </summary>
public sealed class DailyValuationExclusionTests
{
    private const string Partial = "Partial batch: 1 holding(s) are valued elsewhere and are not marked here: OPT1.";
    private static readonly Guid BookId = Guid.Parse("6e000000-0000-0000-0000-0000000000b1");
    private static readonly Guid PeriodId = Guid.Parse("6e000000-0000-0000-0000-0000000000f1");
    private static readonly Guid SharesId = Guid.Parse("6e000000-0000-0000-0000-0000000000c1");
    private static readonly Guid OptionId = Guid.Parse("6e000000-0000-0000-0000-0000000000c2");
    private static readonly DateTimeOffset DueAt = new(2026, 7, 15, 21, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task WithoutAnExclusion_OneOptionBlocksTheBatchAndSaysHowToProceed()
    {
        var fixture = await CreateAsync();

        var run = (await fixture.Worker.RunDueAsync(DueAt)).Runs.Should().ContainSingle().Subject;

        run.State.Should().Be(DailyValuationScheduleStateDto.Blocked);
        run.JournalEntryIds.Should().BeEmpty();
        run.Blockers.Should().ContainSingle().Which.Should().Contain("OPT1").And.Contain("exclude it on the valuation schedule");
    }

    [Fact]
    public async Task AnExcludedOption_LetsTheSharesBeMarkedAndIsNamedOnTheDraftTheStatusAndTheEvidence()
    {
        var fixture = await CreateAsync(Exclude(OptionId));

        var run = (await fixture.Worker.RunDueAsync(DueAt)).Runs.Should().ContainSingle().Subject;

        var draft = (await fixture.Drafts.ListAsync("fund-a", BookId, default, "tenant-a", "company-a")).Should().ContainSingle().Subject;
        run.State.Should().Be(DailyValuationScheduleStateDto.DraftReady, string.Join(" ", draft.ValidationIssues.Select(static issue => issue.Message)));
        run.Summary.Should().Contain(Partial);
        draft.TotalDebits.Should().Be(100m, "10 shares moved from 150 to 160");
        draft.Memo.Should().Contain("SHR").And.Contain(Partial);
        draft.EvidenceLinks.Should().Contain("evidence://broker/statement-2026-07-15");
        var status = await StatusAsync(fixture);
        status.Summary.Should().Contain(Partial);
        status.EvidenceLinks.Should().Contain(link => link.Route == "evidence://broker/statement-2026-07-15" && link.Label.Contains("OPT1"));
        var excluded = status.ExcludedHoldings.Should().ContainSingle().Subject;
        excluded.Should().BeEquivalentTo(new { Symbol = "OPT1", SecurityId = OptionId, AssetClass = "Option", Quantity = 5m, AuthorizedBy = "controller" });
        excluded.Reason.Should().Contain("contract multiplier");
    }

    [Theory]
    [InlineData(ManualJournalEntryStatusDto.Draft)]
    [InlineData(ManualJournalEntryStatusDto.Posted)]
    public async Task APartialBatch_NeverMakesTheCloseLaneReady(ManualJournalEntryStatusDto draftStatus)
    {
        var fixture = await CreateAsync(Exclude(OptionId));
        await fixture.Worker.RunDueAsync(DueAt);
        var draft = (await fixture.Drafts.ListAsync("fund-a", BookId, default, "tenant-a", "company-a")).Single() with { Status = draftStatus };
        var workbench = Substitute.For<IManualJournalEntryWorkbenchService>();
        workbench.GetWorkbenchAsync(default, default, default, default, default).ReturnsForAnyArgs(
            (await fixture.Workbench.GetWorkbenchAsync("fund-a", BookId, tenantId: "tenant-a", companyId: "company-a")) with { Drafts = [draft] });

        var cockpit = await new PrivateCapitalCloseCockpitService(workbench, null, fixture.Schedules)
            .GetCockpitAsync("fund-a", BookId, periodId: "2026-07", entityId: "entity-a", tenantId: "tenant-a", companyId: "company-a");

        var lane = cockpit.Lanes.Single(static lane => lane.LaneId == "daily-valuation");
        lane.IsReady.Should().BeFalse("nobody has confirmed the option's value");
        lane.Status.Should().Be(EvidenceStatusDto.ReviewRequired);
        lane.Summary.Should().Contain(Partial);
        lane.RequiredActions.Should().Contain(static action => action.Contains("1 holding(s) valued elsewhere"));
        cockpit.IsReadyToClose.Should().BeFalse();
    }

    [Fact]
    public async Task AConfirmedValue_LetsTheCloseLaneBecomeReadyAndStillSaysTheBatchIsPartial()
    {
        var fixture = await CreateAsync(Exclude(OptionId));
        await fixture.Worker.RunDueAsync(DueAt);
        await PostDraftAsync(fixture);

        var result = await ApproveAsync(fixture, Confirm());

        result.IsComplete.Should().BeTrue(string.Join(" ", result.Blockers));
        var confirmation = result.ExcludedHoldings.Should().ContainSingle().Which.Confirmation!;
        confirmation.Should().BeEquivalentTo(new { MarketValue = 1_500m, Currency = "USD", EvidenceReference = "evidence://broker/option-value", ConfirmedBy = "approver-a" });
        confirmation.ConfirmedAtUtc.Should().NotBeNull();
        var status = await StatusAsync(fixture);
        status.Summary.Should().Contain(Partial).And.Contain("1 of 1 value(s) confirmed");
        status.EvidenceLinks.Should().Contain(static link => link.Route == "evidence://broker/option-value" && link.Label.Contains("USD 1500") && link.Label.Contains("approver-a"));
        var lane = await LaneAsync(fixture);
        lane.IsReady.Should().BeTrue(lane.Summary);
        lane.Summary.Should().Contain(Partial).And.Contain("1 of 1 value(s) confirmed");
        var audit = (await fixture.Audits.ListAsync("fund-a", BookId, default, "tenant-a", "company-a"))
            .Should().ContainSingle(static entry => entry.Action == "daily-valuation.confirm-excluded-holdings").Subject;
        audit.Actor.Should().Be("approver-a");
        audit.EvidenceLinks.Should().Equal("evidence://broker/option-value");
        audit.BeforeHash.Should().NotBe(audit.AfterHash);
    }

    [Fact]
    public async Task AValueConfirmedAfterPosting_AlsoOpensTheLane()
    {
        var fixture = await CreateAsync(Exclude(OptionId));
        await fixture.Worker.RunDueAsync(DueAt);
        await PostDraftAsync(fixture);
        (await ApproveAsync(fixture)).IsComplete.Should().BeTrue();
        (await LaneAsync(fixture)).IsReady.Should().BeFalse();

        await ApproveAsync(fixture, Confirm());

        (await LaneAsync(fixture)).IsReady.Should().BeTrue();
    }

    [Fact]
    public async Task WhenEveryHoldingIsExcluded_AValueCanBeConfirmedWithoutADraft()
    {
        var fixture = await CreateAsync(sharesHeld: 0m, Exclude(OptionId));
        await fixture.Worker.RunDueAsync(DueAt);
        (await LaneAsync(fixture)).IsReady.Should().BeFalse();

        (await ApproveAsync(fixture, Confirm())).JournalEntryIds.Should().BeEmpty();

        var lane = await LaneAsync(fixture);
        lane.IsReady.Should().BeTrue(lane.Summary);
        lane.Summary.Should().Contain("marked nothing").And.Contain("1 of 1 value(s) confirmed");
    }

    [Fact]
    public async Task EachExcludedHolding_NeedsItsOwnValue()
    {
        var fixture = await CreateAsync(10m, Exclude(OptionId), optionAccounts: ["account-a", "account-b"]);
        await fixture.Worker.RunDueAsync(DueAt);
        await PostDraftAsync(fixture);

        await ApproveAsync(fixture, Confirm());

        var lane = await LaneAsync(fixture);
        lane.IsReady.Should().BeFalse("the option in account-b has no value");
        lane.Summary.Should().Contain("1 of 2 value(s) confirmed");
        lane.RequiredActions.Should().ContainSingle().Which.Should().Contain("the 1 holding(s) valued elsewhere");
    }

    [Fact]
    public async Task ANewRun_NeedsANewValue()
    {
        var fixture = await CreateAsync(Exclude(OptionId));
        await fixture.Worker.RunDueAsync(DueAt);
        await ApproveAsync(fixture, Confirm());
        var posted = (await fixture.Schedules.GetAsync("daily-a"))!;
        await fixture.Schedules.SaveAsync(posted with { StaticPositionsAsOfUtc = DueAt.AddDays(1) });

        await fixture.Worker.RunDueAsync(DueAt.AddDays(1));

        (await StatusAsync(fixture)).ExcludedHoldings.Should().ContainSingle().Which.Confirmation.Should().BeNull();
        await FluentActions.Awaiting(() => ApproveAsync(fixture, Confirm())).Should().ThrowAsync<ArgumentException>().WithMessage("*2026-07-15*2026-07-16*");
    }

    [Fact]
    public async Task AConfirmationThatCannotBeAccepted_IsRefusedBeforeAnythingPosts()
    {
        var fixture = await CreateAsync(Exclude(OptionId));
        await fixture.Worker.RunDueAsync(DueAt);

        await FluentActions.Awaiting(() => ApproveAsync(fixture, Confirm() with { SecurityId = SharesId })).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => ApproveAsync(fixture, Confirm() with { FinancialAccountId = null })).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => ApproveAsync(fixture, Confirm() with { Currency = "dollars" })).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => ApproveAsync(fixture, Confirm() with { EvidenceReference = " " })).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => ApproveAsync(fixture, "controller", OperationsActionOriginDto.HumanOperator, Confirm()))
            .Should().ThrowAsync<InvalidOperationException>("the person who excluded the option cannot confirm it").WithMessage("*another person*");
        await FluentActions.Awaiting(() => ApproveAsync(fixture, "approver-a", OperationsActionOriginDto.AutomationAssistant, Confirm()))
            .Should().ThrowAsync<HumanOperatorRequiredException>();

        (await fixture.Drafts.ListAsync("fund-a", BookId, default, "tenant-a", "company-a")).Single().Status.Should().Be(ManualJournalEntryStatusDto.Draft);
        (await StatusAsync(fixture)).ExcludedHoldings.Single().Confirmation.Should().BeNull();
    }

    [Fact]
    public async Task ARunThatMeetsAPendingDraft_StillNamesTheExcludedHoldingAfterTheDraftIsPosted()
    {
        var fixture = await CreateAsync(Exclude(OptionId));
        // An earlier same-day intake marked eight shares; its draft is still waiting for approval.
        await fixture.Runner.RunDailyMarkToMarketIntakeAsync(new RunDailyMarkToMarketDraftIntakeRequest(
            "fund-a", "USD", "preparer-a", BookId, PeriodId, DueAt, [new MarkToMarketPosition("SHR", 8m, 150m, "account-a", SecurityId: SharesId)],
            "policy-a", "Close", "Provider close", "controller", DueAt.AddDays(-1), "Daily close", EntityId: "entity-a",
            TenantId: "tenant-a", CompanyId: "company-a"));

        var run = (await fixture.Worker.RunDueAsync(DueAt)).Runs.Should().ContainSingle().Subject;

        run.State.Should().Be(DailyValuationScheduleStateDto.Blocked);
        run.JournalEntryIds.Should().ContainSingle();
        run.Summary.Should().Contain(Partial);
        var status = await StatusAsync(fixture);
        status.ExcludedHoldings.Should().ContainSingle().Which.Symbol.Should().Be("OPT1");
        status.EvidenceLinks.Should().Contain(static link => link.Route == "evidence://broker/statement-2026-07-15");

        await PostDraftAsync(fixture);
        (await ApproveAsync(fixture)).IsComplete.Should().BeTrue();

        (await StatusAsync(fixture)).Summary.Should().Contain("posted all 1").And.Contain(Partial);
        var lane = await LaneAsync(fixture);
        lane.IsReady.Should().BeFalse("the option was never valued");
        lane.Summary.Should().Contain(Partial);
    }

    [Fact]
    public async Task AnExclusionCannotHideAHoldingTheDailyMarkValues()
    {
        // The shares have no mark today; excluding them would drop a missing mark out of sight.
        var fixture = await CreateAsync(Exclude(OptionId), Exclude(SharesId));

        var run = (await fixture.Worker.RunDueAsync(DueAt)).Runs.Should().ContainSingle().Subject;

        run.State.Should().Be(DailyValuationScheduleStateDto.Blocked);
        run.Blockers.Should().ContainSingle().Which.Should().Contain("SHR").And.Contain("cannot be excluded");
    }

    [Fact]
    public async Task WhenEveryHoldingIsExcluded_TheRunSaysNothingWasMarked()
    {
        var fixture = await CreateAsync(sharesHeld: 0m, Exclude(OptionId));

        var run = (await fixture.Worker.RunDueAsync(DueAt)).Runs.Should().ContainSingle().Subject;

        run.State.Should().Be(DailyValuationScheduleStateDto.NoAdjustment);
        run.Summary.Should().Contain("marked nothing").And.Contain(Partial).And.NotContain("trusted marks");
        (await StatusAsync(fixture)).ExcludedHoldings.Should().ContainSingle();
    }

    [Fact]
    public async Task AnExclusionForAnotherAccount_LeavesTheBatchBlocked()
    {
        var fixture = await CreateAsync(Exclude(OptionId) with { FinancialAccountId = "account-b" });

        (await fixture.Worker.RunDueAsync(DueAt)).Runs.Single().State.Should().Be(DailyValuationScheduleStateDto.Blocked);
    }

    [Fact]
    public async Task ThePreview_CountsTheExcludedHoldingApartFromBlockedOnes()
    {
        var fixture = await CreateAsync(Exclude(OptionId));
        var schedule = (await fixture.Schedules.GetAsync("daily-a"))!;

        var preview = await fixture.Runner.PreviewDailyMarkToMarketAsync(new RunDailyMarkToMarketDraftIntakeRequest(
            "fund-a", "USD", "preparer-a", BookId, PeriodId, DueAt, schedule.Positions, "policy-a", "Close", "Provider close",
            "controller", DueAt.AddDays(-1), "Daily close")
        { Exclusions = schedule.Exclusions });

        preview.BlockedPositionCount.Should().Be(0);
        preview.Positions.Single(static position => position.Symbol == "OPT1").Status.Should().Be("ValuedElsewhere");
    }

    [Theory]
    [InlineData("", "evidence://broker", "controller")]
    [InlineData("Valued by the broker", " ", "controller")]
    [InlineData("Valued by the broker", "evidence://broker", null)]
    public async Task AnExclusionNeedsARationaleEvidenceAndAnActor(string rationale, string evidence, string? actor)
        => await FluentActions.Awaiting(() => CreateAsync(new DailyValuationExclusionDto(OptionId, null, rationale, evidence, actor)))
            .Should().ThrowAsync<ArgumentException>();

    /// <summary>Stands in for the ledger posting, which this fixture has no journal store for.</summary>
    private static async Task PostDraftAsync(Fixture fixture)
    {
        var draft = (await fixture.Drafts.ListAsync("fund-a", BookId, default, "tenant-a", "company-a")).Single();
        await fixture.Drafts.SaveAsync(draft with { Status = ManualJournalEntryStatusDto.Posted });
    }

    private static Task<DailyValuationBatchLifecycleResultDto> ApproveAsync(Fixture fixture, params DailyValuationHoldingConfirmationDto[] confirmations)
        => ApproveAsync(fixture, "approver-a", OperationsActionOriginDto.HumanOperator, confirmations);

    private static Task<DailyValuationBatchLifecycleResultDto> ApproveAsync(
        Fixture fixture, string actor, OperationsActionOriginDto origin, params DailyValuationHoldingConfirmationDto[] confirmations)
        => new DailyValuationBatchLifecycleService(fixture.Schedules, fixture.Drafts, fixture.Workbench, fixture.Audits).ApproveAndPostAsync(
            new DailyValuationBatchLifecycleRequestDto("daily-a", "fund-a", actor, "Reviewed the marks", ["evidence://operator/approval"],
                "tenant-a", "company-a", origin)
            { HoldingConfirmations = confirmations });

    private static DailyValuationHoldingConfirmationDto Confirm()
        => new(OptionId, "account-a", new DateOnly(2026, 7, 15), 1_500m, "usd", "evidence://broker/option-value", "someone-else");

    private static async Task<PrivateCapitalCloseCockpitLaneDto> LaneAsync(Fixture fixture)
        => (await new PrivateCapitalCloseCockpitService(fixture.Workbench, null, fixture.Schedules)
                .GetCockpitAsync("fund-a", BookId, periodId: "2026-07", entityId: "entity-a", tenantId: "tenant-a", companyId: "company-a"))
            .Lanes.Single(static lane => lane.LaneId == "daily-valuation");

    private static DailyValuationExclusionDto Exclude(Guid securityId)
        => new(securityId, null, "Valued from the broker statement", "evidence://broker/statement-2026-07-15", "controller", DueAt.AddDays(-1));

    private static Task<DailyValuationScheduleStatusDto> StatusAsync(Fixture fixture)
        => fixture.Schedules.GetStatusAsync("fund-a", BookId, "2026-07", entityId: "entity-a", tenantId: "tenant-a", companyId: "company-a");

    private static Task<Fixture> CreateAsync(params DailyValuationExclusionDto[] exclusions) => CreateAsync(10m, exclusions);

    private static Task<Fixture> CreateAsync(decimal sharesHeld, params DailyValuationExclusionDto[] exclusions)
        => CreateAsync(sharesHeld, exclusions, ["account-a"]);

    private static Task<Fixture> CreateAsync(decimal sharesHeld, DailyValuationExclusionDto exclusion, string[] optionAccounts)
        => CreateAsync(sharesHeld, [exclusion], optionAccounts);

    private static async Task<Fixture> CreateAsync(decimal sharesHeld, DailyValuationExclusionDto[] exclusions, string[] optionAccounts)
    {
        var configurationStore = new InMemoryAccountingConfigurationStore();
        await configurationStore.SaveAsync(new AccountingConfigurationWorkspaceDto(
            "fund-a", LedgerBookId: null, AccountingConfigurationStatusDto.Draft, "test", DateTimeOffset.UtcNow, LedgerBooks: [],
            ChartOfAccounts:
            [
                new ChartOfAccountsNodeDto("securities", "Assets:Securities", "Securities", "Asset", Symbol: "SHR", FinancialAccountId: "account-a"),
                new ChartOfAccountsNodeDto("gain", "Income:Unrealized Gain", "Unrealized Gain", "Revenue", FinancialAccountId: "account-a")
            ],
            JournalTemplates: [], PostingRules: [], ValidationIssues: [], AuditTrail: [], TenantId: "tenant-a", CompanyId: "company-a"));
        var configuration = new AccountingConfigurationService(configurationStore, new InMemoryAccountingActionAuditStore());
        var drafts = new InMemoryManualJournalEntryDraftStore();

        var registry = Substitute.For<ICanonicalSymbolRegistry>();
        var securityMaster = Substitute.For<ISecurityMasterQueryService>();
        foreach (var (symbol, id, assetClass) in new[] { ("SHR", SharesId, "Equity"), ("OPT1", OptionId, "Option") })
        {
            registry.GetDefinition(symbol).Returns(new CanonicalSymbolDefinition
            {
                Canonical = symbol,
                DisplayName = symbol,
                SecurityId = id,
                AssetClass = assetClass,
                Exchange = "XNAS",
                Currency = "USD",
                Aliases = [symbol]
            });
            var terms = JsonSerializer.SerializeToElement(new { multiplier = 100 });
            var security = new SecurityDetailDto(id, assetClass, SecurityStatusDto.Active, symbol, "USD", JsonSerializer.SerializeToElement(new { }), terms,
                [new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, symbol, true, DueAt.AddYears(-1))], [], 1, DueAt.AddYears(-1), null);
            securityMaster.GetRecordedByIdAsOfAsync(id, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(security);
            securityMaster.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(security);
        }

        var audits = new InMemoryAccountingActionAuditStore();
        var workbench = new ManualJournalEntryWorkbenchService(drafts, configuration, audits,
            securityMasterQueryService: securityMaster);

        var prices = Substitute.For<IMarkPriceSource>();
        prices.GetMarkPriceAsync("SHR", Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(new MarkPriceQuote(160m, "close", "evidence://prices/SHR", new DateOnly(2026, 7, 15)));
        var positions = new DailyValuationPositionService(null, registry, securityMaster);
        var runner = new AutomatedJournalIntakeRunner(
            new AutomatedJournalDraftIntakeService(workbench, drafts, configuration), new FeeScheduleAccrualEventProducer(),
            dailyMarkToMarketService: new DailyMarkToMarketService(prices), dailyValuationPositionService: positions);
        MarkToMarketPosition[] held =
        [
            new("SHR", sharesHeld, 150m, "account-a", SecurityId: SharesId),
            .. optionAccounts.Select(static account => new MarkToMarketPosition("OPT1", 5m, 3m, account, SecurityId: OptionId))
        ];
        var schedules = new InMemoryDailyValuationPortfolioSource();
        await schedules.SaveAsync(new DailyValuationScheduleWorkItem(
            "daily-a", "fund-a", "USD", "preparer-a", BookId, PeriodId, DueAt, held.Where(static position => position.Quantity != 0m).ToArray(),
            "policy-a", "Close", "Provider close", "controller", DueAt.AddDays(-1), "Daily close", ClosePeriodId: "2026-07",
            EntityId: "entity-a", TenantId: "tenant-a", CompanyId: "company-a", UseStaticPositionOverride: true, StaticPositionsAsOfUtc: DueAt)
        { Exclusions = exclusions });
        var worker = new DailyValuationScheduledWorker(schedules, runner, NullLogger<DailyValuationScheduledWorker>.Instance, positions);
        return new Fixture(worker, runner, schedules, drafts, workbench, audits);
    }

    private sealed record Fixture(
        DailyValuationScheduledWorker Worker, AutomatedJournalIntakeRunner Runner, InMemoryDailyValuationPortfolioSource Schedules,
        InMemoryManualJournalEntryDraftStore Drafts, ManualJournalEntryWorkbenchService Workbench, InMemoryAccountingActionAuditStore Audits);
}
