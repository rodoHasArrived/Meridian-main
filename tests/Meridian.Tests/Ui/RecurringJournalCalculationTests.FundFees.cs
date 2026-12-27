using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.FundAdministration;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Services;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>Fee schedules from preview to journal, through the real runner, intake and stores.</summary>
public sealed partial class RecurringJournalCalculationTests
{
    private static FundFeeScheduleInput FeeInput(string kind = FundFeeScheduleService.ManagementFee, DateOnly? firstRun = null) => new(Fund, Book, Entity, kind,
        RecurringJournalCadence.Monthly, firstRun ?? JanuaryEnd, [Source()], RatePercent: kind == FundFeeScheduleService.PerformanceFee ? 20m : 2m, YearBasisDays: 365,
        HighWaterMark: 10_000_000m, HurdleAmount: 0m, HighWaterMarkDate: new(2025, 12, 31));

    private async Task<(FundFeeScheduleService Service, Fixture Fixture)> CreateFeesAsync(DateTimeOffset now,
        string? performanceFeePayablePath = "Liabilities:Performance Fee Payable")
    {
        var store = new FileRecurringJournalStore(Path.Combine(_root, "recurring"));
        if (!Directory.Exists(Path.Combine(_root, "recurring")))
            await store.InitializeAsync();
        var fixture = await CreateFixtureAsync(performanceFeePayablePath: performanceFeePayablePath);
        var ledger = Substitute.For<ILedgerJournalStore>();
        ledger.GetLedgerBookAsync(Book, Arg.Any<CancellationToken>()).Returns(new LedgerBookRecord(Book, Fund, Guid.NewGuid(),
            FundStructureNodeKindDto.Entity, "Fee book", "USD", Registered, Registered));
        return (new FundFeeScheduleService(store, new Periods(_closedMonths), fixture.Drafts, fixture.Runner, ledger, new FixedClock(now), fixture.Configuration), fixture);
    }

    private static async Task<FundFeeScheduleDto> RetainAsync(FundFeeScheduleService service, FundFeeScheduleInput input)
    {
        var preview = await service.PreviewAsync(input, Tenant, Company, CancellationToken.None);
        return await service.ConfigureAsync(input, preview.Fingerprint, "controller", Tenant, Company, CancellationToken.None);
    }

    [Fact]
    public async Task FundFees_PreviewMatchesTheDraftedRun_AndOffersNoFigureItCannotKnow()
    {
        Capitalize(10_000_000m);
        var (service, fixture) = await CreateFeesAsync(Due(FebruaryEnd));

        var preview = await service.PreviewAsync(FeeInput(), Tenant, Company, CancellationToken.None);

        preview.Runs.Should().HaveCount(14, "two runs are due and twelve follow");
        preview.Runs[0].Should().BeEquivalentTo(new { Amount = 16_986.30m, Certainty = "Exact", WindowStart = new DateOnly(2026, 1, 1), Blocker = (string?)null });
        preview.Runs.Skip(1).Should().OnlyContain(static run => run.Amount == null && run.Certainty == "AfterPreviousRun");
        Task<FundFeeScheduleDto> Retain() => service.ConfigureAsync(FeeInput(), preview.Fingerprint, "controller", Tenant, Company, CancellationToken.None);
        var schedule = await Retain();
        (await Retain()).ScheduleId.Should().Be(schedule.ScheduleId, "a retry returns the retained schedule");
        schedule.Terms.RatePercent.Should().Be(2m);

        await fixture.Runner.RunDueAsync(Due(FebruaryEnd));

        var workbench = await service.GetAsync(Tenant, Company, Fund, Book, true, false, CancellationToken.None);
        var january = workbench.Runs.Single(static run => run.EffectiveDate == JanuaryEnd);
        january.Should().BeEquivalentTo(new { Amount = 16_986.30m, JournalStatus = "Draft", Reduces = false });
        january.Basis.Should().Contain(preview.Runs[0].Basis);
        workbench.Runs.Single(static run => run.EffectiveDate == FebruaryEnd).Reason.Should().Contain("post or reject it first");
    }

    [Fact]
    public async Task FundFees_NewTerms_ContinueAfterTheEndedSchedule_WithoutChangingOrRepeatingWhatWasCharged()
    {
        Capitalize(10_000_000m);
        var (service, fixture) = await CreateFeesAsync(Due(JanuaryEnd));
        var old = await RetainAsync(service, FeeInput());
        await fixture.Runner.RunDueAsync(Due(JanuaryEnd));
        var next = FeeInput(firstRun: FebruaryEnd) with { RatePercent = 1m };
        async Task<string> Refused(FundFeeScheduleInput input)
            => (await FluentActions.Awaiting(() => service.PreviewAsync(input, Tenant, Company, CancellationToken.None)).Should().ThrowAsync<ArgumentException>()).Which.Message;
        (await Refused(next)).Should().Contain("End that schedule first");

        await FluentActions.Awaiting(() => service.EndAsync(old.ScheduleId, Fund, Book, 1, null, "Renegotiated", "controller", Tenant, Company, CancellationToken.None))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*2026-01-31 run already has a journal*");
        var ended = await service.EndAsync(old.ScheduleId, Fund, Book, 1, JanuaryEnd, "Renegotiated", "controller", Tenant, Company, CancellationToken.None);
        ended.Should().BeEquivalentTo(new { LastRunOn = JanuaryEnd, EndedBy = "controller", EndReason = "Renegotiated", Version = 1 });
        (await service.EndAsync(old.ScheduleId, Fund, Book, 1, JanuaryEnd, "x", "intruder", "other-tenant", Company, CancellationToken.None)).Should().BeNull();

        var preview = await service.PreviewAsync(next, Tenant, Company, CancellationToken.None);
        preview.Warnings.Should().ContainSingle().Which.Should().Contain("waits until the earlier schedule's 2026-01-31 run is posted");
        preview.Runs[0].Certainty.Should().Be("Estimate", "February has not ended, so a posting can still change its opening net assets");
        await RetainAsync(service, next);

        // January is still a draft, so February would be measured on net assets that miss it.
        var results = await fixture.Runner.RunDueAsync(Due(FebruaryEnd));
        results.Should().HaveCount(2);
        results[1].Blockers.Should().ContainSingle().Which.Should().Contain("2026-01-31 occurrence is a draft");

        var january = (await fixture.Drafts.ListAsync(Fund, Book)).Should().ContainSingle().Subject;
        Post(JanuaryEnd, (LedgerAccounts.ManagementFeeExpenseFor(Fund), 16_986.30m, 0m), (LedgerAccounts.ManagementFeePayableFor(Fund), 0m, 16_986.30m));
        await fixture.Drafts.SaveAsync(january with { Status = ManualJournalEntryStatusDto.Posted, PostedAtUtc = Registered, PostedBy = "controller" });
        await fixture.Runner.RunDueAsync(Due(FebruaryEnd));

        var workbench = await service.GetAsync(Tenant, Company, Fund, Book, true, false, CancellationToken.None);
        // (10,000,000 - 16,986.30) x 1% x 28 / 365
        workbench.Runs.Single(static run => run.EffectiveDate == FebruaryEnd).Amount.Should().Be(7_658.20m);
        // The posted run stays current: a new schedule version would have marked it changed and blocked its period's close.
        workbench.Runs.Single(static run => run.EffectiveDate == JanuaryEnd).Should().BeEquivalentTo(new { State = "Drafted", JournalStatus = "Posted" });
    }

    [Fact]
    public async Task FundFees_ContinuationIsAnEstimateUntilTheEarlierRunIsPosted_ThenExact()
    {
        Capitalize(10_000_000m);
        var (service, fixture) = await CreateFeesAsync(Due(FebruaryEnd));
        var old = await RetainAsync(service, FeeInput());
        await fixture.Runner.RunDueAsync(Due(JanuaryEnd));
        await service.EndAsync(old.ScheduleId, Fund, Book, 1, JanuaryEnd, "Renegotiated", "controller", Tenant, Company, CancellationToken.None);
        var next = FeeInput(firstRun: FebruaryEnd) with { RatePercent = 1m };
        (await service.PreviewAsync(next, Tenant, Company, CancellationToken.None)).Runs[0].Certainty.Should().Be("Estimate");

        var january = (await fixture.Drafts.ListAsync(Fund, Book)).Single();
        await fixture.Drafts.SaveAsync(january with { Status = ManualJournalEntryStatusDto.Posted, PostedAtUtc = Registered, PostedBy = "controller" });

        var settled = await service.PreviewAsync(next, Tenant, Company, CancellationToken.None);
        settled.Runs[0].Certainty.Should().Be("Exact");
        settled.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task FundFees_QuarterlyContinuation_AccruesTheWholeQuarterInAMonthlyBook()
    {
        var (service, _) = await CreateFeesAsync(Due(JanuaryEnd));
        var input = FeeInput(FundFeeScheduleService.FundExpense, new(2026, 3, 31)) with
        { Cadence = RecurringJournalCadence.Quarterly, AnnualAmount = 36_500m, ExpenseId = "audit", EndsOn = new(2026, 6, 30) };
        (await RetainAsync(service, input)).LastRunOn.Should().Be(new DateOnly(2026, 6, 30));

        var next = input with { FirstRunOn = new(2026, 9, 30), EndsOn = null, AccrueFrom = new(2026, 7, 1) };
        var preview = await service.PreviewAsync(next, Tenant, Company, CancellationToken.None);

        preview.Runs[0].Should().BeEquivalentTo(new { Amount = 9_200m, Blocker = (string?)null }, "July to September is 92 days");
        preview.Warnings.Should().BeEmpty();
        // Leaving the field empty charges only September, so the uncharged days are named.
        (await service.PreviewAsync(next with { AccrueFrom = null }, Tenant, Company, CancellationToken.None)).Warnings
            .Should().ContainSingle().Which.Should().Contain("from 2026-07-01 to 2026-08-31");
    }

    [Fact]
    public async Task FundFees_EndCannotMoveBackOnceAnotherScheduleContinuesFromIt()
    {
        var (service, _) = await CreateFeesAsync(Registered);
        var input = FeeInput(FundFeeScheduleService.FundExpense) with { AnnualAmount = 36_500m, ExpenseId = "audit" };
        var first = await RetainAsync(service, input);
        Task<FundFeeScheduleDto?> End(FundFeeScheduleDto schedule, DateOnly? last)
            => service.EndAsync(schedule.ScheduleId, Fund, Book, 1, last, "Terms changed", "controller", Tenant, Company, CancellationToken.None);
        await End(first, new(2026, 3, 31));
        var second = await RetainAsync(service, input with { FirstRunOn = new(2026, 4, 30), AccrueFrom = new(2026, 4, 1) });

        await FluentActions.Awaiting(() => End(first, FebruaryEnd)).Should().ThrowAsync<InvalidOperationException>().WithMessage("*first run on 2026-04-30*leave days uncharged*");
        await FluentActions.Awaiting(() => End(first, null)).Should().ThrowAsync<InvalidOperationException>();
        (await End(first, new(2026, 3, 31)))!.LastRunOn.Should().Be(new DateOnly(2026, 3, 31), "repeating the same end is harmless");

        // With the later schedule ended before it ever ran, nothing is left uncharged unnoticed.
        await End(second, null);
        (await End(first, FebruaryEnd))!.LastRunOn.Should().Be(FebruaryEnd);
    }

    [Fact]
    public async Task FundFees_EarlierScheduleEndedSoonerAfterThePreview_NeedsANewPreviewThatNamesTheGap()
    {
        var (service, _) = await CreateFeesAsync(Registered);
        var input = FeeInput(FundFeeScheduleService.FundExpense) with { AnnualAmount = 36_500m, ExpenseId = "audit" };
        var first = await RetainAsync(service, input);
        Task End(DateOnly last) => service.EndAsync(first.ScheduleId, Fund, Book, 1, last, "Terms changed", "controller", Tenant, Company, CancellationToken.None);
        await End(new(2026, 3, 31));
        var next = input with { FirstRunOn = new(2026, 4, 30), AccrueFrom = new(2026, 4, 1) };
        var reviewed = await service.PreviewAsync(next, Tenant, Company, CancellationToken.None);
        reviewed.Warnings.Should().BeEmpty();

        await End(FebruaryEnd);

        await FluentActions.Awaiting(() => service.ConfigureAsync(next, reviewed.Fingerprint, "controller", Tenant, Company, CancellationToken.None))
            .Should().ThrowAsync<FundFeePreviewStaleException>("March would be charged by neither schedule");
        var again = await service.PreviewAsync(next, Tenant, Company, CancellationToken.None);
        again.Warnings.Should().ContainSingle().Which.Should().Contain("from 2026-03-01 to 2026-03-31");
        (await service.ConfigureAsync(next, again.Fingerprint, "controller", Tenant, Company, CancellationToken.None)).FirstRunOn.Should().Be(new DateOnly(2026, 4, 30));
    }

    [Theory]
    [InlineData(ManualJournalEntryStatusDto.Reversed)]
    [InlineData(ManualJournalEntryStatusDto.Rebooked)]
    public async Task FundFees_ContinuationIsSettledOnceTheEarlierRunsCorrectionIsPosted(ManualJournalEntryStatusDto status)
    {
        Capitalize(10_000_000m);
        var (service, fixture) = await CreateFeesAsync(Due(FebruaryEnd));
        var old = await RetainAsync(service, FeeInput());
        await fixture.Runner.RunDueAsync(Due(JanuaryEnd));
        await service.EndAsync(old.ScheduleId, Fund, Book, 1, JanuaryEnd, "Renegotiated", "controller", Tenant, Company, CancellationToken.None);
        var next = FeeInput(firstRun: FebruaryEnd) with { RatePercent = 1m };
        var january = (await fixture.Drafts.ListAsync(Fund, Book)).Single();
        await fixture.Drafts.SaveAsync(january with { Status = status });
        var correction = january with
        {
            JournalEntryId = Guid.NewGuid(),
            Status = ManualJournalEntryStatusDto.Draft,
            ReversalOfJournalEntryId = status == ManualJournalEntryStatusDto.Reversed ? january.JournalEntryId : null,
            RebookedFromJournalEntryId = status == ManualJournalEntryStatusDto.Rebooked ? january.JournalEntryId : null
        };
        await fixture.Drafts.SaveAsync(correction);

        var waiting = await service.PreviewAsync(next, Tenant, Company, CancellationToken.None);
        waiting.Runs[0].Certainty.Should().Be("Estimate", "the ledger still holds the original amount");
        waiting.Warnings.Should().ContainSingle().Which.Should().Contain("is posted");

        await fixture.Drafts.SaveAsync(correction with { Status = ManualJournalEntryStatusDto.Posted, PostedAtUtc = Registered, PostedBy = "controller" });

        var settled = await service.PreviewAsync(next, Tenant, Company, CancellationToken.None);
        settled.Runs[0].Certainty.Should().Be("Exact");
        settled.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task FundFees_NewVersionCannotRunPastTheScheduleThatContinuesIt()
    {
        var (service, _) = await CreateFeesAsync(Registered);
        var march = new DateOnly(2026, 3, 31);
        var input = FeeInput(FundFeeScheduleService.FundExpense) with { AnnualAmount = 36_500m, ExpenseId = "audit", EndsOn = march };
        var first = await RetainAsync(service, input);
        var second = await RetainAsync(service, input with { FirstRunOn = new(2026, 4, 30), AccrueFrom = new(2026, 4, 1), EndsOn = null });
        async Task Register(DateOnly? endsOn, int expectedVersion)
        {
            await using var session = await new FileRecurringJournalStore(Path.Combine(_root, "recurring")).OpenSessionAsync();
            var current = session.GetCurrentSchedule(first.ScheduleId);
            await session.RegisterScheduleAsync((current.Schedule with { EndsOn = endsOn }).ToSchedule(), current.Scope, current.Evidence, "controller", expectedVersion, Registered);
        }

        foreach (var later in new DateOnly?[] { new(2026, 4, 30), null })
            await FluentActions.Awaiting(() => Register(later, 1)).Should().ThrowAsync<InvalidOperationException>().WithMessage("*first run on 2026-04-30*same days twice*");
        await Register(march, 1);

        // Once the later schedule is ended before it ran, there is nothing to overlap.
        await service.EndAsync(second.ScheduleId, Fund, Book, 1, null, "Mistake", "controller", Tenant, Company, CancellationToken.None);
        await Register(new(2026, 4, 30), 2);
    }

    private async Task RegistryAsync(Func<IRecurringJournalSession, Task> change)
    {
        await using var session = await new FileRecurringJournalStore(Path.Combine(_root, "recurring")).OpenSessionAsync();
        await change(session);
    }

    private Task RegisterEndAsync(string scheduleId, DateOnly? endsOn, int expectedVersion) => RegistryAsync(session =>
    {
        var current = session.GetCurrentSchedule(scheduleId);
        return session.RegisterScheduleAsync((current.Schedule with { EndsOn = endsOn }).ToSchedule(), current.Scope, current.Evidence, "controller", expectedVersion, Registered);
    });

    private Task RestoreAsync(string scheduleId, int version)
        => RegistryAsync(session => session.ActivateDefinitionsAsync(scheduleId, version, 1, "controller", "Correct January", Registered));

    private async Task<DateOnly?> LastRunAsync(FundFeeScheduleService service, string scheduleId)
        => (await service.GetAsync(Tenant, Company, Fund, Book, true, false, CancellationToken.None)).Schedules.Single(item => item.ScheduleId == scheduleId).LastRunOn;

    [Fact]
    public async Task FundFees_RestoringAnOlderVersionToReverseItsJournal_DoesNotChargeTheNextMonthTwice()
    {
        Capitalize(10_000_000m);
        var (service, fixture) = await CreateFeesAsync(Due(JanuaryEnd));
        var old = await RetainAsync(service, FeeInput());
        // January is drafted; February waits for it, so it is claimed without a journal.
        await fixture.Runner.RunDueAsync(Due(FebruaryEnd));
        var january = (await fixture.Drafts.ListAsync(Fund, Book)).Should().ContainSingle().Subject;
        await fixture.Drafts.SaveAsync(january with { Status = ManualJournalEntryStatusDto.Posted, PostedAtUtc = Registered, PostedBy = "controller", Version = january.Version + 1 });
        await RegisterEndAsync(old.ScheduleId, JanuaryEnd, 1);
        var next = await RetainAsync(service, FeeInput(firstRun: FebruaryEnd) with { RatePercent = 1m });
        var reverse = new JournalEntryLifecycleActionRequestDto(january.JournalEntryId, Fund, JournalEntryLifecycleActionDto.Reverse, "correction-preparer", january.Version + 1,
            Notes: "The January fee used the wrong terms.", CorrelationId: "reverse-january", LedgerBookId: Book, TenantId: Tenant, CompanyId: Company,
            EvidenceLinks: [$"evidence://correction/journal/{january.JournalEntryId:D}/ledger-book/{Book:D}/tenant/{Tenant}/company/{Company}"]);
        await FluentActions.Awaiting(() => fixture.Workbench.ApplyLifecycleActionAsync(reverse)).Should().ThrowAsync<RecurringJournalDefinitionChangedException>(
            "the first version must be restored before its journal can be corrected");

        await RestoreAsync(old.ScheduleId, 1);

        (await LastRunAsync(service, old.ScheduleId)).Should().Be(JanuaryEnd, "the first version had no end, but another schedule continues from January");
        await fixture.Runner.RunDueAsync(Due(FebruaryEnd));
        var workbench = await service.GetAsync(Tenant, Company, Fund, Book, true, false, CancellationToken.None);
        var february = workbench.Runs.Where(static run => run.EffectiveDate == FebruaryEnd).ToArray();
        february.Single(static run => run.JournalEntryId is not null).ScheduleId.Should().Be(next.ScheduleId);
        february.Single(run => run.ScheduleId == old.ScheduleId).State.Should().Be(nameof(RecurringOccurrenceState.NoDraftRequired), "an unsettled run would block the period's close");

        var reversal = (await fixture.Workbench.ApplyLifecycleActionAsync(reverse)).GeneratedJournalEntries.Should().ContainSingle().Subject;
        reversal.ReversalOfJournalEntryId.Should().Be(january.JournalEntryId);

        await RestoreAsync(old.ScheduleId, 2);
        (await LastRunAsync(service, old.ScheduleId)).Should().Be(JanuaryEnd);
    }

    [Fact]
    public async Task FundFees_RestoringAShorterVersionFirst_DoesNotCutTheLongerOneShort()
    {
        var (service, _) = await CreateFeesAsync(Registered);
        var march = new DateOnly(2026, 3, 31);
        var input = FeeInput(FundFeeScheduleService.FundExpense) with { AnnualAmount = 36_500m, ExpenseId = "audit", EndsOn = FebruaryEnd };
        var first = await RetainAsync(service, input);
        await RegisterEndAsync(first.ScheduleId, march, 1);
        await RetainAsync(service, input with { FirstRunOn = new(2026, 4, 30), AccrueFrom = new(2026, 4, 1), EndsOn = null });

        await RestoreAsync(first.ScheduleId, 1);
        (await LastRunAsync(service, first.ScheduleId)).Should().Be(FebruaryEnd);
        await RestoreAsync(first.ScheduleId, 2);

        (await LastRunAsync(service, first.ScheduleId)).Should().Be(march, "the later schedule continues from March, so stopping in February would leave March uncharged");
    }

    [Fact]
    public async Task FundFees_RestoringAnOlderVersion_KeepsItsOwnEndWhenNothingContinuesTheSchedule()
    {
        var (service, _) = await CreateFeesAsync(Registered);
        var input = FeeInput(FundFeeScheduleService.FundExpense) with { AnnualAmount = 36_500m, ExpenseId = "audit" };
        var first = await RetainAsync(service, input);
        // A different expense is a different charge, and a schedule ended before its first run charges nothing.
        await RetainAsync(service, input with { ExpenseId = "legal", FirstRunOn = FebruaryEnd });
        await RegisterEndAsync(first.ScheduleId, JanuaryEnd, 1);
        var unused = await RetainAsync(service, input with { FirstRunOn = FebruaryEnd });
        await service.EndAsync(unused.ScheduleId, Fund, Book, 1, null, "Mistake", "controller", Tenant, Company, CancellationToken.None);

        await RestoreAsync(first.ScheduleId, 1);

        (await LastRunAsync(service, first.ScheduleId)).Should().BeNull();
    }

    [Theory]
    [InlineData("Liabilities:Performance Fee Payable")]
    [InlineData("2310:Fees owed to the manager")]
    [InlineData(null)]
    public async Task FundFees_RunThatTakesBackAFee_IsShownAsAReduction_WhereverTheChartFilesThePayable(string? payablePath)
    {
        Capitalize(10_000_000m);
        Post(new(2026, 1, 2), (LedgerAccounts.PerformanceFeeExpenseFor(Fund), 200_000m, 0m), (LedgerAccounts.PerformanceFeePayableFor(Fund), 0m, 200_000m));
        var (service, fixture) = await CreateFeesAsync(Due(JanuaryEnd), payablePath);
        await RetainAsync(service, FeeInput(FundFeeScheduleService.PerformanceFee));

        await fixture.Runner.RunDueAsync(Due(JanuaryEnd));

        var workbench = await service.GetAsync(Tenant, Company, Fund, Book, true, false, CancellationToken.None);
        workbench.Runs.Should().ContainSingle().Which.Should().BeEquivalentTo(new { Amount = 200_000m, Reduces = true });
    }

    [Fact]
    public async Task FundFees_StatedFirstAccrualDay_LimitsTheFirstRun_AndCannotLeaveItsPeriod()
    {
        var (service, fixture) = await CreateFeesAsync(Due(JanuaryEnd));
        var input = FeeInput(FundFeeScheduleService.FundExpense) with { AnnualAmount = 36_500m, ExpenseId = "audit", AccrueFrom = new(2026, 1, 11) };

        await RetainAsync(service, input);
        await fixture.Runner.RunDueAsync(Due(JanuaryEnd));

        (await fixture.Drafts.ListAsync(Fund, Book)).Should().ContainSingle().Which.TotalDebits.Should().Be(2_100m, "21 days at 100 a day");
        var early = await service.PreviewAsync(input with { ExpenseId = "legal", AccrueFrom = new(2025, 12, 31) }, Tenant, Company, CancellationToken.None);
        early.Runs[0].Blocker.Should().Contain("cannot be before 2026-01-01");
        var second = await service.PreviewAsync(input with { ExpenseId = "legal" }, Tenant, Company, CancellationToken.None);
        second.Runs.Should().OnlyContain(static run => run.Amount > 0m && run.Certainty == "Exact", "an expense does not depend on the ledger");
    }

    [Fact]
    public async Task FundFees_PerformanceFee_WarnsWhenTheRunWouldTakeBackAnEarlierFee()
    {
        Capitalize(10_000_000m);
        // Fee booked after the mark date with no performance behind it is taken back.
        Post(new(2026, 1, 2), (LedgerAccounts.PerformanceFeeExpenseFor(Fund), 200_000m, 0m), (LedgerAccounts.PerformanceFeePayableFor(Fund), 0m, 200_000m));
        var (service, _) = await CreateFeesAsync(Due(JanuaryEnd));

        var preview = await service.PreviewAsync(FeeInput(FundFeeScheduleService.PerformanceFee), Tenant, Company, CancellationToken.None);

        preview.Runs[0].Should().BeEquivalentTo(new { Amount = 200_000m, Reduces = true });
        preview.Warnings.Should().ContainSingle().Which.Should().Contain("take back 200000.00 USD");

        // The fee was crystallized on 2 January, so the mark it set is dated then and nothing is taken back.
        var fromTheNewMark = await service.PreviewAsync(FeeInput(FundFeeScheduleService.PerformanceFee) with
        {
            HighWaterMark = 9_800_000m,
            HighWaterMarkDate = new(2026, 1, 2)
        }, Tenant, Company, CancellationToken.None);
        fromTheNewMark.Runs[0].Should().BeEquivalentTo(new { Amount = 0m, Reduces = false });
        fromTheNewMark.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task FundFees_PerformanceFeeContinuation_WarnsThatFeeBookedSinceTheMarkDateIsDeducted_EvenWhenTheRunIsPositive()
    {
        Capitalize(20_000_000m);
        var (service, fixture) = await CreateFeesAsync(Due(FebruaryEnd));
        var input = FeeInput(FundFeeScheduleService.PerformanceFee);
        var old = await RetainAsync(service, input);
        await fixture.Runner.RunDueAsync(Due(JanuaryEnd));
        await service.EndAsync(old.ScheduleId, Fund, Book, 1, JanuaryEnd, "Crystallized", "controller", Tenant, Company, CancellationToken.None);

        var preview = await service.PreviewAsync(input with { FirstRunOn = FebruaryEnd, HighWaterMark = 15_000_000m }, Tenant, Company, CancellationToken.None);

        preview.Runs[0].Should().BeEquivalentTo(new { Amount = 1_000_000m, Reduces = false });
        preview.Warnings.Should().Contain(static warning => warning.Contains("booked after the high-water mark date, 2025-12-31, is deducted"));

        var fromTheNewMark = await service.PreviewAsync(input with { FirstRunOn = FebruaryEnd, HighWaterMark = 15_000_000m, HighWaterMarkDate = JanuaryEnd }, Tenant, Company, CancellationToken.None);
        fromTheNewMark.Warnings.Should().Contain(static warning => warning.Contains("can charge the same performance again"))
            .And.NotContain(static warning => warning.Contains("is deducted"));
    }

    [Fact]
    public async Task FundFees_ContinuingACrystallizingSchedule_SaysTheMarkHasMoved_AndDeductsNothing()
    {
        Capitalize(10_000_000m);
        Post(new(2026, 1, 10), (LedgerAccounts.Cash, 1_000_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 1_000_000m));
        var (service, fixture) = await CreateFeesAsync(Due(FebruaryEnd));
        var input = FeeInput(FundFeeScheduleService.PerformanceFee) with { Crystallize = true };
        var old = await RetainAsync(service, input);
        await fixture.Runner.RunDueAsync(Due(JanuaryEnd));
        var january = (await fixture.Drafts.ListAsync(Fund, Book)).Should().ContainSingle().Subject;
        _ledger.PostLines(At(JanuaryEnd), "Crystallized performance fee",
            [(LedgerAccounts.PerformanceFeeExpenseFor(Fund), 200_000m, 0m), (LedgerAccounts.PerformanceFeePayableFor(Fund), 0m, 200_000m)],
            new JournalEntryMetadata(EffectiveDate: JanuaryEnd, Tags: new Dictionary<string, string>
            {
                [RecurringJournalEvidenceGuard.EvidenceTag] = january.RecurringJournalEvidenceJson!,
                [RecurringJournalEvidenceGuard.DigestTag] = january.RecurringJournalEvidenceDigest!
            }));
        await fixture.Drafts.SaveAsync(january with { Status = ManualJournalEntryStatusDto.Posted, PostedAtUtc = Registered, PostedBy = "controller" });
        await service.EndAsync(old.ScheduleId, Fund, Book, 1, JanuaryEnd, "New terms", "controller", Tenant, Company, CancellationToken.None);
        Post(new(2026, 2, 10), (LedgerAccounts.Cash, 100_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 100_000m));

        var preview = await service.PreviewAsync(input with { FirstRunOn = FebruaryEnd }, Tenant, Company, CancellationToken.None);

        preview.Runs[0].Should().BeEquivalentTo(new { Amount = 20_000m, Reduces = false }, "only February's gain is above the 10,800,000 mark January set");
        preview.Warnings.Should().ContainSingle().Which.Should().Contain("measures from the mark its last posted fee set").And.Contain("2026-01-31");
    }

    [Fact]
    public async Task FundFees_PerformanceFee_KeepsTheMarkDateItWasRetainedWith()
    {
        Capitalize(20_000_000m);
        var (service, fixture) = await CreateFeesAsync(Due(JanuaryEnd));

        var retained = await RetainAsync(service, FeeInput(FundFeeScheduleService.PerformanceFee));
        await fixture.Runner.RunDueAsync(Due(JanuaryEnd));

        retained.Terms.HighWaterMarkDate.Should().Be(new DateOnly(2025, 12, 31));
        (await fixture.Drafts.ListAsync(Fund, Book)).Should().ContainSingle().Which.TotalDebits.Should().Be(2_000_000m, "20% of the 10,000,000 above the mark");
    }

    private static FundFeeScheduleInput PerformanceInput(DateOnly? firstRun = null) => FeeInput(FundFeeScheduleService.PerformanceFee, firstRun);

    private void Gain(DateOnly date, decimal amount) => Post(date, (LedgerAccounts.Cash, amount, 0m), (LedgerAccounts.RealizedGain, 0m, amount));

    private static async Task<FundFeeRunDto> RunAsync(FundFeeScheduleService service, string scheduleId, DateOnly date)
        => (await service.GetAsync(Tenant, Company, Fund, Book, true, false, CancellationToken.None)).Runs.Single(run => run.ScheduleId == scheduleId && run.EffectiveDate == date);

    private Task EndFeeAsync(FundFeeScheduleService service, FundFeeScheduleDto schedule, DateOnly? last)
        => service.EndAsync(schedule.ScheduleId, Fund, Book, 1, last, "Terms changed", "controller", Tenant, Company, CancellationToken.None);

    [Fact]
    public async Task FundFees_PerformanceFeeWithAMarkDate_PreviewsAndDraftsTheSameFee_AndReadsItsTermsBack()
    {
        // The mark was measured at 31 December; the books open a day later.
        Post(new(2026, 1, 1), (LedgerAccounts.Cash, 10_000_000m, 0m), (LedgerAccounts.InvestorCapitalFor("lp-1"), 0m, 10_000_000m));
        Gain(new(2026, 1, 20), 1_000_000m);
        var (service, fixture) = await CreateFeesAsync(Due(JanuaryEnd));
        var blocked = (await service.PreviewAsync(PerformanceInput(), Tenant, Company, CancellationToken.None)).Runs[0].Blocker;
        blocked.Should().Contain("'openingBalanceDate' as 20260101").And.NotContain("register a new schedule", "the terms are still being entered");
        var input = PerformanceInput() with { OpeningBalanceDate = new(2026, 1, 1) };

        var preview = await service.PreviewAsync(input, Tenant, Company, CancellationToken.None);
        preview.Runs[0].Should().BeEquivalentTo(new { Amount = 200_000m, Reduces = false, Certainty = "Exact", Blocker = (string?)null });
        var schedule = await service.ConfigureAsync(input, preview.Fingerprint, "controller", Tenant, Company, CancellationToken.None);
        await fixture.Runner.RunDueAsync(Due(JanuaryEnd));

        schedule.Terms.Should().BeEquivalentTo(new { RatePercent = 20m, HighWaterMark = 10_000_000m, HighWaterMarkDate = new DateOnly(2025, 12, 31), OpeningBalanceDate = new DateOnly(2026, 1, 1) });
        var january = await RunAsync(service, schedule.ScheduleId, JanuaryEnd);
        january.Amount.Should().Be(200_000m);
        january.Basis.Should().Contain(preview.Runs[0].Basis);
    }

    [Fact]
    public async Task FundFees_ChangedMarkOrOpeningDate_NeedsANewPreview()
    {
        Capitalize(10_000_000m);
        // Not due yet, so only the entered terms tell the previews apart.
        var (service, _) = await CreateFeesAsync(Registered);
        var reviewed = await service.PreviewAsync(PerformanceInput(FebruaryEnd), Tenant, Company, CancellationToken.None);

        foreach (var changed in new[]
        {
            PerformanceInput(FebruaryEnd) with { HighWaterMarkDate = new(2026, 1, 1) },
            PerformanceInput(FebruaryEnd) with { OpeningBalanceDate = new(2025, 12, 31) }
        })
            await FluentActions.Awaiting(() => service.ConfigureAsync(changed, reviewed.Fingerprint, "controller", Tenant, Company, CancellationToken.None))
                .Should().ThrowAsync<FundFeePreviewStaleException>();
    }

    [Fact]
    public async Task FundFees_PerformanceScheduleRetainedWithoutAMarkDate_StaysReadable_AndCanBeReplaced()
    {
        Capitalize(10_000_000m);
        var terms = PerformanceTerms();
        terms.Remove("highWaterMarkDate");
        await SeedAsync(PerformanceFeeAccrualCalculation.CalculationKind, terms);
        var (service, fixture) = await CreateFeesAsync(Due(JanuaryEnd));
        await fixture.Runner.RunDueAsync(Due(JanuaryEnd));

        var workbench = await service.GetAsync(Tenant, Company, Fund, Book, true, false, CancellationToken.None);

        var old = workbench.Schedules.Should().ContainSingle().Subject;
        old.Terms.Should().BeEquivalentTo(new { HighWaterMark = 10_000_000m, HighWaterMarkDate = (DateOnly?)null, OpeningBalanceDate = (DateOnly?)null });
        workbench.Runs.Should().ContainSingle().Which.Reason.Should().Contain("highWaterMarkDate");
        await EndFeeAsync(service, old, null);
        (await RetainAsync(service, PerformanceInput())).Terms.HighWaterMarkDate.Should().Be(new DateOnly(2025, 12, 31));
    }

    [Fact]
    public async Task FundFees_PreviewEqualsTheRun_WhenAnEarlierCrystallizationNeededNoJournal()
    {
        Capitalize(10_000_000m);
        Gain(new(2026, 1, 10), 1_000_000m);
        // The whole fee is already accrued, so January crystallizes without a journal: the mark becomes 10,800,000.
        Post(new(2026, 1, 20), (LedgerAccounts.PerformanceFeeExpenseFor(Fund), 200_000m, 0m), (LedgerAccounts.PerformanceFeePayableFor(Fund), 0m, 200_000m));
        var (service, fixture) = await CreateFeesAsync(Due(FebruaryEnd));
        var old = await RetainAsync(service, PerformanceInput() with { Crystallize = true, EndsOn = JanuaryEnd });
        await fixture.Runner.RunDueAsync(Due(JanuaryEnd));
        (await RunAsync(service, old.ScheduleId, JanuaryEnd)).State.Should().Be(nameof(RecurringOccurrenceState.NoDraftRequired));
        Post(new(2026, 2, 10), (LedgerAccounts.RealizedLoss, 300_000m, 0m), (LedgerAccounts.Cash, 0m, 300_000m));
        Gain(new(2026, 2, 20), 400_000m);

        // The new schedule still states the 10,000,000 mark, from which February would charge 25% of 1,100,000 less 200,000.
        var next = PerformanceInput(FebruaryEnd) with { RatePercent = 25m };
        var preview = await service.PreviewAsync(next, Tenant, Company, CancellationToken.None);
        var schedule = await service.ConfigureAsync(next, preview.Fingerprint, "controller", Tenant, Company, CancellationToken.None);
        await fixture.Runner.RunDueAsync(Due(FebruaryEnd));

        preview.Runs[0].Should().BeEquivalentTo(new { Amount = 25_000m, Certainty = "Exact" }, "25% of the 100,000 above 10,800,000");
        var february = await RunAsync(service, schedule.ScheduleId, FebruaryEnd);
        february.Amount.Should().Be(preview.Runs[0].Amount);
        february.Basis.Should().Contain(preview.Runs[0].Basis).And.Contain("high-water mark 10800000.00 at 2026-01-31");
    }

    [Fact]
    public async Task FundFees_EndedCrystallizingSchedule_NeitherBlocksAnotherSchedule_NorSetsAMarkForTheRunItDidNotKeep()
    {
        Capitalize(10_000_000m);
        Gain(new(2026, 1, 10), 1_000_000m);
        Post(new(2026, 1, 20), (LedgerAccounts.PerformanceFeeExpenseFor(Fund), 200_000m, 0m), (LedgerAccounts.PerformanceFeePayableFor(Fund), 0m, 200_000m));
        await SeedAsync(PerformanceFeeAccrualCalculation.CalculationKind, PerformanceTerms());
        // The crystallizing schedule never stated its mark date, so its January run cannot complete.
        var faulty = PerformanceTerms();
        faulty["crystallize"] = 1m;
        faulty.Remove("highWaterMarkDate");
        await RegisterScheduleAsync("annual", faulty, RecurringJournalCadence.Annually, new(2027, 1, 31));
        var (service, fixture) = await CreateFeesAsync(Due(FebruaryEnd));
        await fixture.Runner.RunDueAsync(Due(JanuaryEnd));
        Post(new(2026, 2, 10), (LedgerAccounts.RealizedLoss, 300_000m, 0m), (LedgerAccounts.Cash, 0m, 300_000m));
        Occurrence(await fixture.Runner.RunDueAsync(Due(FebruaryEnd)), ScheduleId, FebruaryEnd).Blockers.Should().ContainSingle()
            .Which.Should().Contain("'annual' crystallizes on 2026-01-31").And.Contain("end that schedule before it");

        await service.EndAsync("annual", Fund, Book, 1, null, "Entered without a mark date", "controller", Tenant, Company, CancellationToken.None);
        await fixture.Runner.RunDueAsync(Due(FebruaryEnd).AddHours(1));

        (await RunAsync(service, "annual", JanuaryEnd)).State.Should().Be(nameof(RecurringOccurrenceState.NoDraftRequired), "ending settles it without calculating it");
        var february = await RunAsync(service, ScheduleId, FebruaryEnd);
        february.Should().BeEquivalentTo(new { Amount = 60_000m, Reduces = true }, "20% of 700,000 is 140,000 and 200,000 is booked; a January mark would leave the fee standing");
        february.Basis.Should().Contain("high-water mark 10000000.00 at 2025-12-31 from the schedule terms");
    }

    [Fact]
    public async Task FundFees_CrystallizingScheduleEndedBeforeItWasEverRun_DoesNotBlockAnotherForever()
    {
        Capitalize(10_000_000m);
        await SeedAsync(PerformanceFeeAccrualCalculation.CalculationKind, PerformanceTerms());
        var annual = PerformanceTerms();
        annual["crystallize"] = 1m;
        await RegisterScheduleAsync("annual", annual, RecurringJournalCadence.Annually, new(2027, 1, 31));
        var (service, fixture) = await CreateFeesAsync(Due(FebruaryEnd));
        // No run was claimed yet, so ending the schedule leaves no record of its January date.
        await service.EndAsync("annual", Fund, Book, 1, null, "Entered twice", "controller", Tenant, Company, CancellationToken.None);
        Gain(new(2026, 2, 10), 100_000m);

        var results = await fixture.Runner.RunDueAsync(Due(FebruaryEnd));

        Occurrence(results, ScheduleId, FebruaryEnd).State.Should().Be(AutomatedJournalScheduleStateDto.DraftReady);
        (await RunAsync(service, ScheduleId, FebruaryEnd)).Amount.Should().Be(20_000m);
    }

    [Fact]
    public async Task FundFees_PerformanceFee_WaitsForAnotherSchedulesUndraftedRun_OnLaterRunsAsOnTheFirst()
    {
        Capitalize(10_000_000m);
        Gain(new(2026, 1, 10), 1_000_000m);
        await SeedAsync(PerformanceFeeAccrualCalculation.CalculationKind, PerformanceTerms());
        var fixture = await CreateFixtureAsync();
        await fixture.Runner.RunDueAsync(Due(JanuaryEnd));
        await PostFeeDraftAsync(fixture, (await fixture.Drafts.ListAsync(Fund, Book)).Single(), JanuaryEnd);
        _closedMonths.Add(1);
        await RegisterScheduleAsync("second", PerformanceTerms(), RecurringJournalCadence.Monthly, new(2026, 12, 31));
        await fixture.Runner.RunDueAsync(Due(JanuaryEnd));

        var results = await fixture.Runner.RunDueAsync(Due(FebruaryEnd));

        // January of the other schedule could still be drafted from a January ledger that misses this February fee.
        Occurrence(results, ScheduleId, FebruaryEnd).Blockers.Should().ContainSingle().Which.Should().Contain("'second' has a 2026-01-31 occurrence that is Blocked");
        Occurrence(results, "second", FebruaryEnd).Blockers.Should().ContainSingle().Which.Should().Contain("2026-01-31 occurrence is Blocked");
        _closedMonths.Clear();
        await fixture.Runner.RunDueAsync(Due(FebruaryEnd).AddHours(1));
        var released = await fixture.Runner.RunDueAsync(Due(FebruaryEnd).AddHours(2));
        released.Should().OnlyContain(static result => result.State != AutomatedJournalScheduleStateDto.Blocked, "neither schedule waits for the other forever");
    }

    [Fact]
    public async Task FundFees_RefuseTermsThatCannotBeCharged()
    {
        var (service, _) = await CreateFeesAsync(Due(JanuaryEnd));
        foreach (var (input, reason) in new[]
        {
            (FeeInput() with { RatePercent = 0m }, "above 0"),
            (FeeInput() with { RatePercent = 101m }, "at most 100"),
            (FeeInput() with { YearBasisDays = 364 }, "360, 365 or 366"),
            (FeeInput() with { Kind = FundFeeScheduleService.PerformanceFee, HighWaterMark = null }, "high-water mark"),
            (FeeInput() with { Kind = FundFeeScheduleService.PerformanceFee, HighWaterMarkDate = null }, "date the high-water mark was measured"),
            (FeeInput() with { Kind = FundFeeScheduleService.PerformanceFee, HighWaterMarkDate = JanuaryEnd }, "before the first run"),
            (FeeInput() with { Kind = FundFeeScheduleService.PerformanceFee, OpeningBalanceDate = new(2025, 12, 30) }, "opening balance date must be on or after"),
            (FeeInput() with { Kind = FundFeeScheduleService.PerformanceFee, OpeningBalanceDate = JanuaryEnd }, "opening balance date must be on or after"),
            (FeeInput() with { Kind = FundFeeScheduleService.PerformanceFee, AccrueFrom = new(2026, 1, 5) }, "cumulative"),
            (FeeInput() with { Kind = FundFeeScheduleService.FundExpense, AnnualAmount = 5m }, "Name the expense"),
            (FeeInput() with { Kind = "fx-revaluation" }, "Choose a management fee"),
            (FeeInput(firstRun: new(2026, 1, 30)), "last day of a month"),
            (FeeInput() with { EndsOn = new(2026, 2, 27) }, "month end"),
            (FeeInput() with { Cadence = RecurringJournalCadence.Quarterly, EndsOn = new(2026, 6, 30) }, "own run dates"),
            (FeeInput() with { Evidence = [] }, "evidence"),
            (FeeInput() with { LedgerBookId = Guid.NewGuid() }, "not found for this fund")
        })
        {
            (await FluentActions.Awaiting(() => service.PreviewAsync(input, Tenant, Company, CancellationToken.None))
                .Should().ThrowAsync<ArgumentException>()).Which.Message.Should().ContainEquivalentOf(reason);
        }
    }
}
