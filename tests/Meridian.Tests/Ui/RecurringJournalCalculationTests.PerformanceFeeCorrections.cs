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

    /// <summary>Submits, approves and posts through the workbench, then books the posted entry in the ledger the runs read.</summary>
    private async Task<ManualJournalEntryDraftDto> PostInWorkbenchAsync(Fixture fixture, ManualJournalEntryDraftDto draft)
    {
        await ReviewAndPostRetainedCalculationAsync(fixture, draft);
        _ledger.Post(fixture.Posted.Single(record => record.Entry.JournalEntryId == draft.JournalEntryId).Entry);
        return (await fixture.Drafts.GetAsync(Fund, draft.JournalEntryId, tenantId: Tenant, companyId: Company))!;
    }
}
