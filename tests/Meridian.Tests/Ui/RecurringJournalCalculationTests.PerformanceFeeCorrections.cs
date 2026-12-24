using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.FundAdministration;
using Meridian.Ledger;
using Meridian.Ui.Shared.Services;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>Performance fees after a correction, a changed schedule version, or terms that missed a date.</summary>
public sealed partial class RecurringJournalCalculationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PerformanceFee_AccrualReversedInTheWorkbench_AfterAYearEndThatNeededNoJournal_IsChargedAgain(bool movedToTheNextMonth)
    {
        // 1,000,000 of gain, half of it accrued on 15 January and half on 31 January, so the year end posts nothing.
        Capitalize(10_000_000m);
        Gain(new(2026, 1, 10), 500_000m);
        await SeedAsync(PerformanceFeeAccrualCalculation.CalculationKind, PerformanceTerms());
        await RegistryAsync(session => session.RegisterScheduleAsync(new RecurringJournalSchedule("mid-month", TemplateId, new LedgerBookKey(Fund, "Fund"),
            RecurringJournalCadence.Monthly, new(2026, 1, 15), "controller", Registered, PerformanceTerms(), endsOn: new DateOnly(2026, 1, 15)), Scope, [Source()], "controller", 0, Registered));
        var fixture = await CreateFixtureAsync();
        await fixture.Runner.RunDueAsync(Due(new(2026, 1, 15)));
        await PostInWorkbenchAsync(fixture, (await fixture.Drafts.ListAsync(Fund, Book)).Single());
        Gain(new(2026, 1, 20), 500_000m);
        await fixture.Runner.RunDueAsync(Due(JanuaryEnd));
        var accrual = await PostInWorkbenchAsync(fixture, (await fixture.Drafts.ListAsync(Fund, Book)).Single(static draft => draft.AccountingDate == JanuaryEnd));
        accrual.TotalDebits.Should().Be(100_000m);
        var annual = PerformanceTerms();
        annual["crystallize"] = 1m;
        await RegisterScheduleAsync("annual", annual, RecurringJournalCadence.Annually, new(2027, 1, 31));
        Occurrence(await fixture.Runner.RunDueAsync(Due(JanuaryEnd).AddHours(1)), "annual", JanuaryEnd).Summary.Should().Contain("next high-water mark 10800000.00");

        var reversal = (await fixture.Workbench.ApplyLifecycleActionAsync(new(accrual.JournalEntryId, Fund, JournalEntryLifecycleActionDto.Reverse, "correction-preparer", accrual.Version,
            Notes: "The accrual was entered twice.", LedgerBookId: Book, TenantId: Tenant, CompanyId: Company,
            EvidenceLinks: [Evidence("correction", accrual.JournalEntryId)]))).GeneratedJournalEntries.Should().ContainSingle().Subject;
        if (movedToTheNextMonth)
            reversal = await fixture.Workbench.SaveDraftAsync(new(reversal with { AccountingDate = new(2026, 2, 5), PeriodId = February.ToString("D") },
                "correction-preparer", LedgerBookId: Book, TenantId: Tenant, CompanyId: Company));
        await PostInWorkbenchAsync(fixture, reversal);
        // The workbench keeps the original's effective date whichever day the reversal is posted on.
        _ledger.Journal[^1].Metadata.EffectiveDate.Should().Be(JanuaryEnd);
        _ledger.Journal[^1].Timestamp.UtcDateTime.Month.Should().Be(movedToTheNextMonth ? 2 : 1);

        await fixture.Runner.RunDueAsync(Due(FebruaryEnd));

        var february = (await fixture.Drafts.ListAsync(Fund, Book)).Single(static draft => draft.AccountingDate == FebruaryEnd);
        february.TotalDebits.Should().Be(100_000m, "200,000 is due on the 1,000,000 gain and only 100,000 is still booked");
        february.Memo.Should().Contain("high-water mark 10000000.00 at 2025-12-31 from the schedule terms");
    }

    [Fact]
    public async Task PerformanceFee_ChangedVersionOfAnUndraftedCrystallization_KeepsOthersWaiting_UntilItsScheduleEnds()
    {
        Capitalize(10_000_000m);
        Gain(new(2026, 1, 10), 1_000_000m);
        await SeedAsync(PerformanceFeeAccrualCalculation.CalculationKind, PerformanceTerms());
        var annual = PerformanceTerms();
        annual["crystallize"] = 1m;
        annual.Remove("highWaterMarkDate");
        await RegisterScheduleAsync("annual", annual, RecurringJournalCadence.Annually, new(2027, 1, 31));
        var fixture = await CreateFixtureAsync();
        await fixture.Runner.RunDueAsync(Due(JanuaryEnd));
        await PostFeeDraftAsync(fixture, (await fixture.Drafts.ListAsync(Fund, Book)).Single(), JanuaryEnd);

        // The new version leaves January claimed by the old one, so the year end is neither calculated nor given up.
        annual["highWaterMarkDate"] = 20251231m;
        await RegisterScheduleAsync("annual", annual, RecurringJournalCadence.Annually, new(2027, 1, 31), version: 1);
        var waiting = Occurrence(await fixture.Runner.RunDueAsync(Due(FebruaryEnd)), ScheduleId, FebruaryEnd);

        waiting.State.Should().Be(AutomatedJournalScheduleStateDto.Blocked);
        waiting.Blockers.Should().ContainSingle().Which.Should().Contain("'annual' crystallizes on 2026-01-31").And.Contain("restore").And.Contain("end that schedule before it");

        await RegistryAsync(session => session.StopScheduleAsync("annual", 2, null, "controller", "Entered without a mark date", Registered));
        Occurrence(await fixture.Runner.RunDueAsync(Due(FebruaryEnd).AddHours(1)), ScheduleId, FebruaryEnd).State.Should().Be(AutomatedJournalScheduleStateDto.NoDraftRequired);
    }

    [Fact]
    public async Task PerformanceFee_OpenDraftFromAChangedVersion_KeepsOthersWaiting_UntilItIsRestoredAndPosted()
    {
        Capitalize(10_000_000m);
        Gain(new(2026, 1, 10), 1_000_000m);
        await SeedAsync(PerformanceFeeAccrualCalculation.CalculationKind, PerformanceTerms());
        var fixture = await CreateFixtureAsync();
        await fixture.Runner.RunDueAsync(Due(JanuaryEnd));
        var draft = (await fixture.Drafts.ListAsync(Fund, Book)).Single();
        await RegisterEndAsync(ScheduleId, JanuaryEnd, 1);
        await RegisterScheduleAsync("second", PerformanceTerms(), RecurringJournalCadence.Monthly, FebruaryEnd);

        var waiting = Occurrence(await fixture.Runner.RunDueAsync(Due(JanuaryEnd).AddHours(1)), "second", JanuaryEnd);
        waiting.Blockers.Should().ContainSingle().Which.Should().Contain("Restore the schedule version it was drafted under");
        await FluentActions.Awaiting(() => PostInWorkbenchAsync(fixture, draft)).Should().ThrowAsync<RecurringJournalDefinitionChangedException>();

        await RestoreAsync(ScheduleId, 1);
        Occurrence(await fixture.Runner.RunDueAsync(Due(JanuaryEnd).AddHours(2)), "second", JanuaryEnd).Blockers.Should().ContainSingle()
            .Which.Should().Contain("post or reject that journal").And.NotContain("Restore");
        await PostInWorkbenchAsync(fixture, draft);
        Occurrence(await fixture.Runner.RunDueAsync(Due(JanuaryEnd).AddHours(3)), "second", JanuaryEnd).State.Should().Be(AutomatedJournalScheduleStateDto.NoDraftRequired);
    }

    [Fact]
    public async Task PerformanceFee_RestoringTheVersionOfASettledCrystallization_DoesNotCalculateItAgain()
    {
        Capitalize(10_000_000m);
        Gain(new(2026, 1, 10), 1_000_000m);
        Post(new(2026, 1, 20), (LedgerAccounts.PerformanceFeeExpenseFor(Fund), 200_000m, 0m), (LedgerAccounts.PerformanceFeePayableFor(Fund), 0m, 200_000m));
        var terms = PerformanceTerms();
        terms["crystallize"] = 1m;
        await SeedAsync(PerformanceFeeAccrualCalculation.CalculationKind, terms);
        var fixture = await CreateFixtureAsync();
        var settled = (await fixture.Runner.RunDueAsync(Due(JanuaryEnd))).Should().ContainSingle().Subject;
        terms["performanceFeeRate"] = 0.25m;
        await RegisterScheduleAsync(ScheduleId, terms, RecurringJournalCadence.Monthly, FebruaryEnd, version: 1);
        // Recorded late: calculating January again would draft another 20,000.
        Gain(new(2026, 1, 25), 100_000m);

        await RestoreAsync(ScheduleId, 1);
        var restored = (await fixture.Runner.RunDueAsync(Due(JanuaryEnd).AddHours(1))).Should().ContainSingle().Subject;

        restored.State.Should().Be(AutomatedJournalScheduleStateDto.NoDraftRequired);
        restored.Summary.Should().Be(settled.Summary).And.Contain("crystallized, next high-water mark 10800000.00");
        (await fixture.Drafts.ListAsync(Fund, Book)).Should().BeEmpty();
    }

    [Fact]
    public async Task FundFees_PostedScheduleWithoutAMarkDate_EndsAfterItsLastPostedRun_AndContinuesWithADate()
    {
        Capitalize(10_000_000m);
        Gain(new(2026, 1, 10), 1_000_000m);
        var terms = PerformanceTerms();
        terms.Remove("highWaterMarkDate");
        await SeedAsync(PerformanceFeeAccrualCalculation.CalculationKind, terms);
        var (service, fixture) = await CreateFeesAsync(Due(FebruaryEnd));
        // January posted 200,000 before the date was required. No run can draft that any more, so another fee's draft stands in for it.
        await RetainAsync(service, FeeInput() with { EndsOn = JanuaryEnd });
        await fixture.Runner.RunDueAsync(Due(JanuaryEnd));
        var shape = (await fixture.Drafts.ListAsync(Fund, Book)).Single();
        await RegistryAsync(async session =>
        {
            var january = session.Occurrences.Single(static item => item.ScheduleDefinition.ScheduleId == ScheduleId);
            await fixture.Drafts.SaveAsync(shape with { JournalEntryId = january.DraftId, Status = ManualJournalEntryStatusDto.Posted, PostedAtUtc = Registered, PostedBy = "controller" });
            await session.SetOutcomeAsync(january.OccurrenceKey, RecurringOccurrenceState.Drafted, null, january.PeriodId, null, null, Registered);
        });
        Post(JanuaryEnd, (LedgerAccounts.PerformanceFeeExpenseFor(Fund), 200_000m, 0m), (LedgerAccounts.PerformanceFeePayableFor(Fund), 0m, 200_000m));
        Gain(new(2026, 2, 10), 500_000m);
        var old = (await service.GetAsync(Tenant, Company, Fund, Book, true, false, CancellationToken.None)).Schedules.Single(static item => item.ScheduleId == ScheduleId);
        await FluentActions.Awaiting(() => EndFeeAsync(service, old, null)).Should().ThrowAsync<InvalidOperationException>().WithMessage("*already has a journal*");

        await EndFeeAsync(service, old, JanuaryEnd);
        var next = await RetainAsync(service, PerformanceInput(FebruaryEnd));
        await fixture.Runner.RunDueAsync(Due(FebruaryEnd));

        (await RunAsync(service, next.ScheduleId, FebruaryEnd)).Amount.Should().Be(100_000m, "20% of 1,500,000 less the 200,000 January booked");
    }

    [Fact]
    public async Task FundFees_OpeningBalanceDate_WarnsWhenTheBooksAlreadyHeldNetAssetsAtTheMark()
    {
        Capitalize(10_000_000m);
        // Money paid in between the two dates would be charged as if it had been there at the mark.
        Post(new(2026, 1, 5), (LedgerAccounts.Cash, 1_000_000m, 0m), (LedgerAccounts.InvestorCapitalFor("lp-2"), 0m, 1_000_000m));
        var (service, _) = await CreateFeesAsync(Due(JanuaryEnd));

        async Task<FundFeePreviewDto> Preview(DateOnly? opened)
            => await service.PreviewAsync(PerformanceInput() with { OpeningBalanceDate = opened }, Tenant, Company, CancellationToken.None);

        var stated = await Preview(new(2026, 1, 5));
        stated.Runs[0].Should().BeEquivalentTo(new { Amount = 200_000m, Blocker = (string?)null }, "it warns, it does not block");
        stated.Warnings.Should().ContainSingle().Which.Should().Contain("already holds net assets of 10000000.00").And.Contain("2025-12-31").And.Contain("2026-01-05");
        (await Preview(null)).Warnings.Should().BeEmpty();
        (await Preview(new(2025, 12, 31))).Warnings.Should().BeEmpty("the mark date itself only confirms that the books were complete");
    }

    [Fact]
    public async Task FundFees_OpeningBalanceDate_WarnsWhenTheBooksReachedTheMarkOnAnEarlierDay()
    {
        Post(new(2026, 1, 1), (LedgerAccounts.Cash, 10_000_000m, 0m), (LedgerAccounts.InvestorCapitalFor("lp-1"), 0m, 10_000_000m));
        Post(new(2026, 1, 10), (LedgerAccounts.Cash, 3_000_000m, 0m), (LedgerAccounts.InvestorCapitalFor("lp-2"), 0m, 3_000_000m));
        var (service, _) = await CreateFeesAsync(Due(JanuaryEnd));

        async Task<FundFeePreviewDto> Preview(DateOnly opened)
            => await service.PreviewAsync(PerformanceInput() with { OpeningBalanceDate = opened }, Tenant, Company, CancellationToken.None);

        (await Preview(new(2026, 1, 10))).Warnings.Should().ContainSingle().Which.Should().Contain("10000000.00 at the close of 2026-01-01").And.Contain("Enter 2026-01-01");
        (await Preview(new(2026, 1, 1))).Warnings.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PerformanceFee_UndraftedRunRestoredAfterALaterYearEnd_IsNotChargedAgain_AndIsReleasedByEndingItsSchedule(bool yearEndHasJournal)
    {
        Capitalize(10_000_000m);
        Gain(new(2026, 1, 10), 1_000_000m);
        if (!yearEndHasJournal)
            Post(new(2026, 2, 10), (LedgerAccounts.PerformanceFeeExpenseFor(Fund), 200_000m, 0m), (LedgerAccounts.PerformanceFeePayableFor(Fund), 0m, 200_000m));
        await SeedAsync(PerformanceFeeAccrualCalculation.CalculationKind, PerformanceTerms());
        var fixture = await CreateFixtureAsync();
        _closedMonths.Add(1);
        await fixture.Runner.RunDueAsync(Due(JanuaryEnd));
        await RegisterEndAsync(ScheduleId, JanuaryEnd, 1);
        await RegisterFromAsync("annual", Crystallizing(), RecurringJournalCadence.Annually, FebruaryEnd, FebruaryEnd);
        await fixture.Runner.RunDueAsync(Due(FebruaryEnd));
        foreach (var yearEnd in await fixture.Drafts.ListAsync(Fund, Book))
            await PostInWorkbenchAsync(fixture, yearEnd);
        var journals = yearEndHasJournal ? 1 : 0;
        (await fixture.Drafts.ListAsync(Fund, Book)).Should().HaveCount(journals);

        _closedMonths.Clear();
        await RestoreAsync(ScheduleId, 1);
        var restored = Occurrence(await fixture.Runner.RunDueAsync(Due(FebruaryEnd).AddHours(1)), ScheduleId, JanuaryEnd);

        restored.State.Should().Be(AutomatedJournalScheduleStateDto.Blocked);
        restored.Blockers.Should().ContainSingle().Which.Should().Contain("'annual' already crystallized").And.Contain("2026-02-28").And.Contain("End this schedule before 2026-01-31");
        (await fixture.Drafts.ListAsync(Fund, Book)).Should().HaveCount(journals, "the year end already charged the 200,000");

        // Neither the run it cannot make nor its schedule's end holds up what follows.
        await RegisterFromAsync("next", PerformanceTerms(), RecurringJournalCadence.Monthly, MarchEnd, MarchEnd);
        Gain(new(2026, 3, 10), 500_000m);
        await RegistryAsync(session => session.StopScheduleAsync(ScheduleId, 1, null, "controller", "Charged by the year end", Registered));
        await fixture.Runner.RunDueAsync(Due(MarchEnd));
        (await fixture.Drafts.ListAsync(Fund, Book)).Single(static draft => draft.AccountingDate == MarchEnd).TotalDebits.Should().Be(100_000m, "20% above the 10,800,000 mark");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FundFees_RunRestoredAfterAYearEndThatContinuesItsSchedule_CanStillBeGivenUp(bool reversedTwice)
    {
        Capitalize(10_000_000m);
        Gain(new(2026, 1, 10), 1_000_000m);
        var (service, fixture) = await CreateFeesAsync(Due(FebruaryEnd));
        var monthly = await RetainAsync(service, PerformanceInput());
        _closedMonths.Add(1);
        await fixture.Runner.RunDueAsync(Due(JanuaryEnd));
        await RegisterEndAsync(monthly.ScheduleId, JanuaryEnd, 1);
        await RetainAsync(service, PerformanceInput(FebruaryEnd) with { Cadence = RecurringJournalCadence.Annually, Crystallize = true, EndsOn = FebruaryEnd });
        await fixture.Runner.RunDueAsync(Due(FebruaryEnd));
        var yearEnd = await PostInWorkbenchAsync(fixture, (await fixture.Drafts.ListAsync(Fund, Book)).Single());
        if (reversedTwice)
            await CorrectAsync(fixture, await CorrectAsync(fixture, yearEnd));
        var journals = (await fixture.Drafts.ListAsync(Fund, Book)).Count;
        _closedMonths.Clear();
        await RestoreAsync(monthly.ScheduleId, 1);
        var next = await RetainAsync(service, PerformanceInput(MarchEnd));
        var results = await fixture.Runner.RunDueAsync(Due(MarchEnd));
        (await RunAsync(service, monthly.ScheduleId, JanuaryEnd)).State.Should().Be("Blocked");
        Occurrence(results, next.ScheduleId, MarchEnd).State.Should().Be(AutomatedJournalScheduleStateDto.NoDraftRequired, "it does not wait for a run that cannot be made");

        await EndFeeAsync(service, monthly, null);

        (await RunAsync(service, monthly.ScheduleId, JanuaryEnd)).State.Should().Be("NoDraftRequired");
        (await fixture.Drafts.ListAsync(Fund, Book)).Should().HaveCount(journals);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FundFees_ANewScheduleBeforeAPostedYearEnd_IsBlockedInItsPreview(bool reversedTwice)
    {
        Capitalize(10_000_000m);
        Gain(new(2026, 1, 10), 1_000_000m);
        await SeedAsync(PerformanceFeeAccrualCalculation.CalculationKind, PerformanceTerms());
        await RegistryAsync(session => session.StopScheduleAsync(ScheduleId, 1, null, "controller", "Not used", Registered));
        await RegisterFromAsync("annual", Crystallizing(), RecurringJournalCadence.Annually, FebruaryEnd, FebruaryEnd);
        var (service, fixture) = await CreateFeesAsync(Due(FebruaryEnd));
        await fixture.Runner.RunDueAsync(Due(FebruaryEnd));
        var yearEnd = await PostInWorkbenchAsync(fixture, (await fixture.Drafts.ListAsync(Fund, Book)).Single());
        if (reversedTwice)
            await CorrectAsync(fixture, await CorrectAsync(fixture, yearEnd));
        // The next version starts a year later and is then given up, so no schedule covers January any more.
        await RegisterFromAsync("annual", Crystallizing(), RecurringJournalCadence.Annually, new(2027, 2, 28), new(2027, 2, 28), version: 1);
        await RegistryAsync(session => session.StopScheduleAsync("annual", 2, null, "controller", "Terms changed", Registered));

        var preview = await service.PreviewAsync(PerformanceInput(), Tenant, Company, CancellationToken.None);

        preview.Runs[0].Blocker.Should().Contain("already crystallized on 2026-02-28");
    }

    [Theory]
    [InlineData(RecurringJournalCadence.Monthly, 3, 3)]
    [InlineData(RecurringJournalCadence.Quarterly, 1, 4)]
    [InlineData(RecurringJournalCadence.Monthly, 1, 1)]
    public async Task PerformanceFee_OpenDraftOffTheNewVersionsDates_KeepsEveryScheduleWaiting_UntilItIsRestoredAndPosted(RecurringJournalCadence cadence, int firstMonth, int lastMonth)
    {
        static DateOnly End(int month) => new DateOnly(2026, month, 1).AddMonths(1).AddDays(-1);
        Capitalize(10_000_000m);
        Gain(new(2026, 2, 10), 1_000_000m);
        await SeedAsync(PerformanceFeeAccrualCalculation.CalculationKind, PerformanceTerms());
        var fixture = await CreateFixtureAsync();
        await fixture.Runner.RunDueAsync(Due(FebruaryEnd));
        await fixture.Runner.RunDueAsync(Due(FebruaryEnd).AddHours(1));
        var draft = (await fixture.Drafts.ListAsync(Fund, Book)).Single();
        draft.AccountingDate.Should().Be(FebruaryEnd);
        await RegisterFromAsync(ScheduleId, PerformanceTerms(), cadence, End(firstMonth), End(lastMonth), version: 1);
        // A version that starts in March must itself wait for the February journal of the version before it.
        var waits = firstMonth == 3 ? ScheduleId : "second";
        if (waits == "second")
            await RegisterFromAsync("second", PerformanceTerms(), RecurringJournalCadence.Monthly, MarchEnd, MarchEnd);

        Occurrence(await fixture.Runner.RunDueAsync(Due(MarchEnd)), waits, MarchEnd).Blockers.Should().ContainSingle()
            .Which.Should().Contain("a journal for 2026-02-28").And.Contain("Restore the schedule version");
        (await fixture.Drafts.ListAsync(Fund, Book)).Should().ContainSingle("the 200,000 is already waiting to be posted");

        await RestoreAsync(ScheduleId, 1);
        await PostInWorkbenchAsync(fixture, draft);
        await RestoreAsync(ScheduleId, 2);
        Occurrence(await fixture.Runner.RunDueAsync(Due(MarchEnd).AddHours(1)), waits, MarchEnd).State.Should().Be(AutomatedJournalScheduleStateDto.NoDraftRequired);
    }

    [Fact]
    public async Task PerformanceFee_UndraftedRunRestoredAfterItsOwnScheduleCrystallized_IsReleasedByRestoringThatVersion()
    {
        Capitalize(10_000_000m);
        Gain(new(2026, 1, 10), 1_000_000m);
        await SeedAsync(PerformanceFeeAccrualCalculation.CalculationKind, PerformanceTerms());
        var fixture = await CreateFixtureAsync();
        _closedMonths.Add(1);
        await fixture.Runner.RunDueAsync(Due(JanuaryEnd));
        await RegisterFromAsync(ScheduleId, Crystallizing(), RecurringJournalCadence.Monthly, FebruaryEnd, MarchEnd, version: 1);
        await fixture.Runner.RunDueAsync(Due(FebruaryEnd));
        await PostInWorkbenchAsync(fixture, (await fixture.Drafts.ListAsync(Fund, Book)).Single());
        _closedMonths.Clear();

        await RestoreAsync(ScheduleId, 1);
        Occurrence(await fixture.Runner.RunDueAsync(Due(FebruaryEnd).AddHours(1)), ScheduleId, JanuaryEnd).Blockers.Should().ContainSingle()
            .Which.Should().Contain("already crystallized").And.Contain("Restore the schedule version that ran on 2026-02-28");

        await RestoreAsync(ScheduleId, 2);
        Occurrence(await fixture.Runner.RunDueAsync(Due(MarchEnd)), ScheduleId, MarchEnd).State.Should().Be(AutomatedJournalScheduleStateDto.NoDraftRequired);
        (await fixture.Drafts.ListAsync(Fund, Book)).Should().ContainSingle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PerformanceFee_UndraftedYearEndOffTheNewVersionsDates_KeepsOthersWaiting_UntilItIsCompletedOrItsScheduleEnds(bool complete)
    {
        Capitalize(10_000_000m);
        Gain(new(2026, 1, 10), 1_000_000m);
        await SeedAsync(PerformanceFeeAccrualCalculation.CalculationKind, PerformanceTerms(), endsOn: JanuaryEnd);
        await RegistryAsync(session => session.StopScheduleAsync(ScheduleId, 1, null, "controller", "Not used", Registered));
        await RegisterFromAsync("annual", Crystallizing(), RecurringJournalCadence.Annually, JanuaryEnd, new(2027, 1, 31));
        var fixture = await CreateFixtureAsync();
        _closedMonths.Add(1);
        await fixture.Runner.RunDueAsync(Due(JanuaryEnd));
        _closedMonths.Clear();
        await RegisterFromAsync("annual", Crystallizing(), RecurringJournalCadence.Annually, MarchEnd, new(2027, 3, 31), version: 1);
        await RegisterFromAsync("monthly", PerformanceTerms(), RecurringJournalCadence.Monthly, FebruaryEnd, FebruaryEnd);

        var waiting = Occurrence(await fixture.Runner.RunDueAsync(Due(FebruaryEnd)), "monthly", FebruaryEnd);

        waiting.State.Should().Be(AutomatedJournalScheduleStateDto.Blocked);
        waiting.Blockers.Should().ContainSingle().Which.Should().Contain("'annual' crystallizes on 2026-01-31").And.Contain("restore").And.Contain("or end that schedule");
        if (complete)
        {
            await RestoreAsync("annual", 1);
            await fixture.Runner.RunDueAsync(Due(FebruaryEnd).AddHours(1));
            await PostInWorkbenchAsync(fixture, (await fixture.Drafts.ListAsync(Fund, Book)).Single(static draft => draft.AccountingDate == JanuaryEnd));
            var february = Occurrence(await fixture.Runner.RunDueAsync(Due(FebruaryEnd).AddHours(2)), "monthly", FebruaryEnd);
            february.State.Should().Be(AutomatedJournalScheduleStateDto.NoDraftRequired);
            february.Summary.Should().Contain("high-water mark 10800000.00 at 2026-01-31");
            return;
        }

        // The new version has no January date to end before, so ending it at all gives the old year end up.
        await RegistryAsync(session => session.StopScheduleAsync("annual", 2, null, "controller", "No year end was agreed", Registered));
        await fixture.Runner.RunDueAsync(Due(FebruaryEnd).AddHours(1));
        (await fixture.Drafts.ListAsync(Fund, Book)).Should().ContainSingle().Which.TotalDebits.Should().Be(200_000m);
    }

    [Theory]
    [InlineData("reversed", false)]
    [InlineData("reversed twice", true)]
    [InlineData("reversed three times", false)]
    [InlineData("rebooked", true)]
    [InlineData("reversed, reversal rebooked", false)]
    public async Task PerformanceFee_RunRestoredBeforeACorrectedYearEnd_IsBlockedOnlyWhileTheYearEndIsInEffect(string correction, bool inEffect)
    {
        var fixture = await YearEndAfterABlockedJanuaryAsync();
        var last = await PostInWorkbenchAsync(fixture, (await fixture.Drafts.ListAsync(Fund, Book)).Single());
        for (var count = correction switch { "rebooked" => 0, "reversed twice" => 2, "reversed three times" => 3, _ => 1 }; count > 0; count--)
            last = await CorrectAsync(fixture, last);
        if (correction.EndsWith("rebooked", StringComparison.Ordinal))
            await CorrectAsync(fixture, last, JournalEntryLifecycleActionDto.Rebook);

        var january = await RestoreAndRunJanuaryAsync(fixture);

        january.State.Should().Be(inEffect ? AutomatedJournalScheduleStateDto.Blocked : AutomatedJournalScheduleStateDto.DraftReady);
        if (inEffect)
            january.Blockers.Should().ContainSingle().Which.Should().Contain("already crystallized").And.Contain("End this schedule before 2026-01-31").And.NotContain("in status");
    }

    [Theory]
    [InlineData(ManualJournalEntryStatusDto.Submitted, "Reject that journal if it is wrong")]
    [InlineData(ManualJournalEntryStatusDto.Approved, "post it and then reverse it")]
    [InlineData(ManualJournalEntryStatusDto.Reversed, "Post its correction first")]
    [InlineData(ManualJournalEntryStatusDto.Rebooked, "Post its correction first")]
    public async Task PerformanceFee_RunRestoredBeforeAnOpenYearEnd_NamesAStepItsStatusAllows(ManualJournalEntryStatusDto status, string step)
    {
        var fixture = await YearEndAfterABlockedJanuaryAsync();
        var draft = (await fixture.Drafts.ListAsync(Fund, Book)).Single();
        await fixture.Drafts.SaveAsync(draft with { Status = status });

        var blocker = (await RestoreAndRunJanuaryAsync(fixture)).Blockers.Should().ContainSingle().Subject;

        blocker.Should().Contain($"in status {status}").And.Contain(step);
        if (status != ManualJournalEntryStatusDto.Submitted)
            blocker.Should().NotContain("Reject");
    }

    [Fact]
    public async Task PerformanceFee_RunRestoredBeforeItsOwnLaterJournal_NamesTheVersionToRestore_BecauseItsScheduleCannotEndBeforeIt()
    {
        Capitalize(10_000_000m);
        Gain(new(2026, 1, 10), 1_000_000m);
        await SeedAsync(PerformanceFeeAccrualCalculation.CalculationKind, PerformanceTerms());
        var fixture = await CreateFixtureAsync();
        _closedMonths.Add(1);
        await fixture.Runner.RunDueAsync(Due(JanuaryEnd));
        await RegisterFromAsync(ScheduleId, PerformanceTerms(), RecurringJournalCadence.Monthly, FebruaryEnd, FebruaryEnd, version: 1);
        await fixture.Runner.RunDueAsync(Due(FebruaryEnd));
        await PostInWorkbenchAsync(fixture, (await fixture.Drafts.ListAsync(Fund, Book)).Single());
        Gain(new(2026, 3, 10), 500_000m);
        await RegisterFromAsync("annual", Crystallizing(), RecurringJournalCadence.Annually, MarchEnd, MarchEnd);
        await fixture.Runner.RunDueAsync(Due(MarchEnd));
        await PostInWorkbenchAsync(fixture, (await fixture.Drafts.ListAsync(Fund, Book)).Single(static draft => draft.AccountingDate == MarchEnd));

        var january = await RestoreAndRunJanuaryAsync(fixture);

        january.Blockers.Should().ContainSingle().Which.Should().Contain("'annual' already crystallized").And.Contain("Restore the schedule version that ran on 2026-02-28").And.NotContain("End this schedule");
        await FluentActions.Awaiting(() => RegistryAsync(session => session.StopScheduleAsync(ScheduleId, 1, null, "controller", "Try to end it", Registered)))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*already has a journal*");
        await RestoreAsync(ScheduleId, 2);
        (await fixture.Runner.RunDueAsync(Due(MarchEnd).AddHours(2))).Should().NotContain(static result => result.State == AutomatedJournalScheduleStateDto.Blocked);
    }

    /// <summary>A January accrual blocked by its closed period and given up by a new version, then an unposted 200,000 year end in February.</summary>
    private async Task<Fixture> YearEndAfterABlockedJanuaryAsync()
    {
        Capitalize(10_000_000m);
        Gain(new(2026, 1, 10), 1_000_000m);
        await SeedAsync(PerformanceFeeAccrualCalculation.CalculationKind, PerformanceTerms());
        var fixture = await CreateFixtureAsync();
        _closedMonths.Add(1);
        await fixture.Runner.RunDueAsync(Due(JanuaryEnd));
        await RegisterEndAsync(ScheduleId, JanuaryEnd, 1);
        await RegisterFromAsync("annual", Crystallizing(), RecurringJournalCadence.Annually, FebruaryEnd, FebruaryEnd);
        await fixture.Runner.RunDueAsync(Due(FebruaryEnd));
        return fixture;
    }

    private async Task<AutomatedJournalScheduledRunResult> RestoreAndRunJanuaryAsync(Fixture fixture)
    {
        _closedMonths.Clear();
        await RestoreAsync(ScheduleId, 1);
        return Occurrence(await fixture.Runner.RunDueAsync(Due(MarchEnd).AddHours(1)), ScheduleId, JanuaryEnd);
    }

    /// <summary>
    /// Reverses or rebooks a posted journal and posts the correction. The workbench opens a correction of a recurring
    /// correction but refuses to post it, so that one is retained directly.
    /// </summary>
    private async Task<ManualJournalEntryDraftDto> CorrectAsync(Fixture fixture, ManualJournalEntryDraftDto posted, JournalEntryLifecycleActionDto action = JournalEntryLifecycleActionDto.Reverse)
    {
        if (posted.ReversalOfJournalEntryId is null)
            return await PostInWorkbenchAsync(fixture, (await fixture.Workbench.ApplyLifecycleActionAsync(new(posted.JournalEntryId, Fund, action, "correction-preparer", posted.Version,
                Notes: "Corrected after review.", LedgerBookId: Book, TenantId: Tenant, CompanyId: Company,
                EvidenceLinks: [Evidence("correction", posted.JournalEntryId)]))).GeneratedJournalEntries.Should().ContainSingle().Subject);
        var reverse = action == JournalEntryLifecycleActionDto.Reverse;
        var lines = _ledger.Journal.Single(entry => entry.JournalEntryId == posted.JournalEntryId).Lines;
        var inverse = lines.Select(static line => (line.Account, line.Credit, line.Debit));
        _ledger.PostLines(At(posted.AccountingDate), "Correction",
            (reverse ? inverse : inverse.Concat(lines.Select(static line => (line.Account, line.Debit, line.Credit)))).ToArray(),
            new JournalEntryMetadata(EffectiveDate: posted.AccountingDate, Tags: new Dictionary<string, string> { ["sourceJournalEntryId"] = posted.JournalEntryId.ToString("D") }));
        await fixture.Drafts.SaveAsync(posted with { Status = reverse ? ManualJournalEntryStatusDto.Reversed : ManualJournalEntryStatusDto.Rebooked });
        var correction = posted with
        {
            JournalEntryId = _ledger.Journal[^1].JournalEntryId,
            ReversalOfJournalEntryId = reverse ? posted.JournalEntryId : null,
            RebookedFromJournalEntryId = reverse ? null : posted.JournalEntryId
        };
        await fixture.Drafts.SaveAsync(correction);
        return correction;
    }

    private static readonly DateOnly MarchEnd = new(2026, 3, 31);

    private static Dictionary<string, decimal> Crystallizing() => new(PerformanceTerms()) { ["crystallize"] = 1m };

    private Task RegisterFromAsync(string scheduleId, Dictionary<string, decimal> terms, RecurringJournalCadence cadence, DateOnly firstRun, DateOnly endsOn, int version = 0)
        => RegistryAsync(session => session.RegisterScheduleAsync(new RecurringJournalSchedule(scheduleId, TemplateId, new LedgerBookKey(Fund, "Fund"),
            cadence, firstRun, "controller", Registered, terms, endsOn: endsOn, monthEnd: true), Scope, [Source()], "controller", version, Registered));

    /// <summary>Submits, approves and posts through the workbench, then books the posted entry in the ledger the runs read.</summary>
    private async Task<ManualJournalEntryDraftDto> PostInWorkbenchAsync(Fixture fixture, ManualJournalEntryDraftDto draft)
    {
        await ReviewAndPostRetainedCalculationAsync(fixture, draft);
        _ledger.Post(fixture.Posted.Single(record => record.Entry.JournalEntryId == draft.JournalEntryId).Entry);
        return (await fixture.Drafts.GetAsync(Fund, draft.JournalEntryId, tenantId: Tenant, companyId: Company))!;
    }
}
