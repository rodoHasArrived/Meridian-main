using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.FundAdministration;
using Meridian.Ledger;
using Meridian.Ui.Shared.Services;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// The performance fee through the real runner when capital moves after the high-water mark:
/// only performance is charged, and the draft says how the base was measured.
/// </summary>
public sealed partial class RecurringJournalCalculationTests
{
    private static Dictionary<string, decimal> PerformanceTerms() => new()
    {
        ["performanceFeeRate"] = 0.20m,
        ["highWaterMark"] = 10_000_000m,
        ["highWaterMarkDate"] = 20251231m,
        ["hurdleAmount"] = 0m,
        ["crystallize"] = 0m
    };

    [Fact]
    public async Task PerformanceFee_SubscriptionAfterTheMark_IsNotChargedAsGain()
    {
        Capitalize(10_000_000m);
        Post(new(2026, 1, 10), (LedgerAccounts.Cash, 500_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 500_000m));
        Post(new(2026, 1, 15), (LedgerAccounts.Cash, 1_000_000m, 0m), (LedgerAccounts.InvestorCapitalFor("lp-2"), 0m, 1_000_000m));
        await SeedAsync(PerformanceFeeAccrualCalculation.CalculationKind, PerformanceTerms(), endsOn: JanuaryEnd);
        var fixture = await CreateFixtureAsync();

        await fixture.Runner.RunDueAsync(Due(JanuaryEnd));

        var january = (await fixture.Drafts.ListAsync(Fund, Book)).Should().ContainSingle().Subject;
        january.TotalDebits.Should().Be(100_000m, "20% of the 500,000 gain; the 1,000,000 subscription is capital");
        january.Memo.Should().Contain("capital movement 1000000.00 excluded").And.Contain("high-water mark 10000000.00 at 2025-12-31");
    }

    [Fact]
    public async Task PerformanceFee_RedemptionAfterAGain_KeepsTheFee()
    {
        Capitalize(10_000_000m);
        Post(new(2026, 1, 10), (LedgerAccounts.Cash, 1_000_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 1_000_000m));
        Post(new(2026, 1, 20), (LedgerAccounts.InvestorCapitalFor("lp-1"), 2_000_000m, 0m), (LedgerAccounts.Cash, 0m, 2_000_000m));
        await SeedAsync(PerformanceFeeAccrualCalculation.CalculationKind, PerformanceTerms(), endsOn: JanuaryEnd);
        var fixture = await CreateFixtureAsync();

        await fixture.Runner.RunDueAsync(Due(JanuaryEnd));

        (await fixture.Drafts.ListAsync(Fund, Book)).Should().ContainSingle().Which.TotalDebits.Should().Be(200_000m);
    }

    [Fact]
    public async Task PerformanceFee_WithoutTheMarkDate_BlocksInsteadOfGuessing()
    {
        Capitalize(10_000_000m);
        var terms = PerformanceTerms();
        terms.Remove("highWaterMarkDate");
        await SeedAsync(PerformanceFeeAccrualCalculation.CalculationKind, terms, endsOn: JanuaryEnd);
        var fixture = await CreateFixtureAsync();

        var result = (await fixture.Runner.RunDueAsync(Due(JanuaryEnd))).Should().ContainSingle().Subject;

        result.State.Should().Be(AutomatedJournalScheduleStateDto.Blocked);
        result.Blockers.Should().ContainSingle().Which.Should().Contain("highWaterMarkDate");
        (await fixture.Drafts.ListAsync(Fund, Book)).Should().BeEmpty();
    }

    [Fact]
    public async Task PerformanceFee_AfterATaggedCrystallization_MeasuresFromTheNewMark()
    {
        Capitalize(10_000_000m);
        Post(new(2026, 1, 10), (LedgerAccounts.Cash, 1_000_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 1_000_000m));
        // A crystallization posted on 20 January leaves net assets of 10,800,000: the new mark.
        _ledger.PostLines(At(new(2026, 1, 20)), "Crystallized performance fee",
            [(LedgerAccounts.PerformanceFeeExpenseFor(Fund), 200_000m, 0m), (LedgerAccounts.PerformanceFeePayableFor(Fund), 0m, 200_000m)],
            new JournalEntryMetadata(Tags: PerformanceFeeBasis.CrystallizationTags(Fund)));
        Post(new(2026, 1, 25), (LedgerAccounts.Cash, 100_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 100_000m));
        await SeedAsync(PerformanceFeeAccrualCalculation.CalculationKind, PerformanceTerms(), endsOn: JanuaryEnd);
        var fixture = await CreateFixtureAsync();

        await fixture.Runner.RunDueAsync(Due(JanuaryEnd));

        var january = (await fixture.Drafts.ListAsync(Fund, Book)).Should().ContainSingle().Subject;
        january.TotalDebits.Should().Be(20_000m, "20% of the 100,000 earned above the 10,800,000 mark");
        january.Memo.Should().Contain("high-water mark 10800000.00 at 2026-01-20 set by journal");
    }

    [Fact]
    public async Task PerformanceFee_PostedCrystallization_IsRecognisedFromItsRecurringProvenance_AndALaterLossDoesNotReverseIt()
    {
        Capitalize(10_000_000m);
        Post(new(2026, 1, 10), (LedgerAccounts.Cash, 1_000_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 1_000_000m));
        var terms = PerformanceTerms();
        terms["crystallize"] = 1m;
        await SeedAsync(PerformanceFeeAccrualCalculation.CalculationKind, terms);
        var fixture = await CreateFixtureAsync();
        await fixture.Runner.RunDueAsync(Due(JanuaryEnd));
        var january = (await fixture.Drafts.ListAsync(Fund, Book)).Should().ContainSingle().Subject;
        january.TotalDebits.Should().Be(200_000m);
        january.Memo.Should().Contain("crystallized, next high-water mark 10800000.00 at 2026-01-31");

        // Posting keeps the draft's recurring provenance on the journal, as the workbench does.
        _ledger.PostLines(At(JanuaryEnd), "Crystallized performance fee",
            [(LedgerAccounts.PerformanceFeeExpenseFor(Fund), 200_000m, 0m), (LedgerAccounts.PerformanceFeePayableFor(Fund), 0m, 200_000m)],
            new JournalEntryMetadata(EffectiveDate: JanuaryEnd, Tags: new Dictionary<string, string>
            {
                [RecurringJournalEvidenceGuard.EvidenceTag] = january.RecurringJournalEvidenceJson!,
                [RecurringJournalEvidenceGuard.DigestTag] = january.RecurringJournalEvidenceDigest!
            }));
        await fixture.Drafts.SaveAsync(january with { Status = ManualJournalEntryStatusDto.Posted, PostedAtUtc = Registered, PostedBy = "controller" });
        // February loses 300,000: below the new 10,800,000 mark, so nothing accrues and the crystallized fee stands.
        Post(new(2026, 2, 10), (LedgerAccounts.RealizedLoss, 300_000m, 0m), (LedgerAccounts.Cash, 0m, 300_000m));

        var results = await (await CreateFixtureAsync()).Runner.RunDueAsync(Due(FebruaryEnd));

        results.Single(result => result.RunKey == RecurringJournalIdentity.OccurrenceKey(ScheduleId, FebruaryEnd))
            .State.Should().Be(AutomatedJournalScheduleStateDto.NoDraftRequired);
        (await fixture.Drafts.ListAsync(Fund, Book)).Should().ContainSingle("a reversal of the crystallized fee would be a second draft");
        var queue = await fixture.Runner.GetQueueAsync(Fund, Book, Entity, tenantId: Tenant, companyId: Company);
        queue.Occurrences.Single(row => row.EffectiveDate == FebruaryEnd).Blockers.Should().ContainSingle()
            .Which.Should().Contain("high-water mark 10800000.00 at 2026-01-31 set by journal");
    }

    [Fact]
    public async Task PerformanceFee_CrystallizingOccurrenceThatOnlyReversesAccruals_DoesNotLowerTheMark()
    {
        // 200,000 accrued on 20 January at 11,000,000; January closes at 9,000,000.
        Capitalize(10_000_000m);
        Post(new(2026, 1, 10), (LedgerAccounts.Cash, 1_000_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 1_000_000m));
        Post(new(2026, 1, 20), (LedgerAccounts.PerformanceFeeExpenseFor(Fund), 200_000m, 0m), (LedgerAccounts.PerformanceFeePayableFor(Fund), 0m, 200_000m));
        Post(new(2026, 1, 25), (LedgerAccounts.RealizedLoss, 2_000_000m, 0m), (LedgerAccounts.Cash, 0m, 2_000_000m));
        var terms = PerformanceTerms();
        terms["crystallize"] = 1m;
        await SeedAsync(PerformanceFeeAccrualCalculation.CalculationKind, terms);
        var fixture = await CreateFixtureAsync();
        await fixture.Runner.RunDueAsync(Due(JanuaryEnd));
        var january = (await fixture.Drafts.ListAsync(Fund, Book)).Should().ContainSingle().Subject;
        january.TotalDebits.Should().Be(200_000m);
        january.Memo.Should().Contain("reversal").And.NotContain("next high-water mark");

        _ledger.PostLines(At(JanuaryEnd), "Performance fee accrual reversal",
            [(LedgerAccounts.PerformanceFeePayableFor(Fund), 200_000m, 0m), (LedgerAccounts.PerformanceFeeExpenseFor(Fund), 0m, 200_000m)],
            new JournalEntryMetadata(EffectiveDate: JanuaryEnd, Tags: new Dictionary<string, string>
            {
                [RecurringJournalEvidenceGuard.EvidenceTag] = january.RecurringJournalEvidenceJson!,
                [RecurringJournalEvidenceGuard.DigestTag] = january.RecurringJournalEvidenceDigest!
            }));
        await fixture.Drafts.SaveAsync(january with { Status = ManualJournalEntryStatusDto.Posted, PostedAtUtc = Registered, PostedBy = "controller" });
        Post(new(2026, 2, 10), (LedgerAccounts.Cash, 1_000_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 1_000_000m));

        await (await CreateFixtureAsync()).Runner.RunDueAsync(Due(FebruaryEnd));

        (await fixture.Drafts.ListAsync(Fund, Book)).Should().ContainSingle("recovering to 10,000,000 earns no fee; a mark of 9,000,000 would charge 200,000");
        var queue = await fixture.Runner.GetQueueAsync(Fund, Book, Entity, tenantId: Tenant, companyId: Company);
        queue.Occurrences.Single(row => row.EffectiveDate == FebruaryEnd).Blockers.Should().ContainSingle()
            .Which.Should().Contain("high-water mark 10000000.00 at 2025-12-31 from the schedule terms");
    }

    [Fact]
    public async Task PerformanceFee_YearEndScheduleFindingItsFeeAccrued_Completes_AndTheNextYearStartsFromItsMark()
    {
        // The monthly schedule books the whole 200,000 on 31 January, the day the annual one crystallizes.
        Capitalize(10_000_000m);
        Post(new(2026, 1, 10), (LedgerAccounts.Cash, 1_000_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 1_000_000m));
        await SeedAsync(PerformanceFeeAccrualCalculation.CalculationKind, PerformanceTerms());
        var annualTerms = PerformanceTerms();
        annualTerms["crystallize"] = 1m;
        await RegisterScheduleAsync("annual", annualTerms, RecurringJournalCadence.Annually, new(2027, 1, 31));
        var fixture = await CreateFixtureAsync();

        var first = await fixture.Runner.RunDueAsync(Due(JanuaryEnd));

        var accrual = (await fixture.Drafts.ListAsync(Fund, Book)).Should().ContainSingle("both schedules owe the same 200,000").Subject;
        accrual.TotalDebits.Should().Be(200_000m);
        Occurrence(first, "annual", JanuaryEnd).Blockers.Should().ContainSingle().Which.Should().Contain("post or reject that journal");

        await PostFeeDraftAsync(fixture, accrual, JanuaryEnd);
        Post(new(2026, 2, 10), (LedgerAccounts.RealizedLoss, 300_000m, 0m), (LedgerAccounts.Cash, 0m, 300_000m));
        var second = await fixture.Runner.RunDueAsync(Due(FebruaryEnd));

        // February would be measured from the old mark if it did not wait for the crystallization.
        Occurrence(second, ScheduleId, FebruaryEnd).Blockers.Should().ContainSingle().Which.Should().Contain("'annual' crystallizes on 2026-01-31");
        var third = await fixture.Runner.RunDueAsync(Due(FebruaryEnd).AddHours(1));
        Occurrence(third, "annual", JanuaryEnd).State.Should().Be(AutomatedJournalScheduleStateDto.NoDraftRequired);
        Occurrence(third, ScheduleId, FebruaryEnd).State.Should().Be(AutomatedJournalScheduleStateDto.NoDraftRequired, "the loss does not take the crystallized fee back");
        Occurrence(third, ScheduleId, FebruaryEnd).Summary.Should().Contain("high-water mark 10800000.00 at 2026-01-31 set by the crystallizing occurrence of that date");

        // 10,800,000 less 300,000 plus 800,000 is 500,000 above the mark a year later.
        Post(new(2026, 3, 10), (LedgerAccounts.Cash, 800_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 800_000m));
        await fixture.Runner.RunDueAsync(Due(new(2027, 1, 31)));
        var nextYear = (await fixture.Drafts.ListAsync(Fund, Book)).Single(item => item.AccountingDate == new DateOnly(2027, 1, 31));
        nextYear.TotalDebits.Should().Be(100_000m);
        nextYear.Memo.Should().Contain("crystallized, next high-water mark 11200000.00 at 2027-01-31");
    }

    [Fact]
    public async Task PerformanceFee_SingleCrystallizingSchedule_SettlesAnAccruedFee_AndKeepsTheMarkUnderANewVersion()
    {
        Capitalize(10_000_000m);
        Post(new(2026, 1, 10), (LedgerAccounts.Cash, 1_000_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 1_000_000m));
        Post(new(2026, 1, 20), (LedgerAccounts.PerformanceFeeExpenseFor(Fund), 200_000m, 0m), (LedgerAccounts.PerformanceFeePayableFor(Fund), 0m, 200_000m));
        var terms = PerformanceTerms();
        terms["crystallize"] = 1m;
        await SeedAsync(PerformanceFeeAccrualCalculation.CalculationKind, terms);
        var fixture = await CreateFixtureAsync();

        var january = (await fixture.Runner.RunDueAsync(Due(JanuaryEnd))).Should().ContainSingle().Subject;

        january.State.Should().Be(AutomatedJournalScheduleStateDto.NoDraftRequired);
        january.Summary.Should().Contain("crystallized, next high-water mark 10800000.00 at 2026-01-31");

        // The rate changes to 25% from February. The new version relabels January, which stays settled.
        terms["performanceFeeRate"] = 0.25m;
        await RegisterScheduleAsync(ScheduleId, terms, RecurringJournalCadence.Monthly, FebruaryEnd, version: 1);
        Post(new(2026, 2, 10), (LedgerAccounts.Cash, 100_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 100_000m));
        await fixture.Runner.RunDueAsync(Due(FebruaryEnd));

        var february = (await fixture.Drafts.ListAsync(Fund, Book)).Should().ContainSingle().Subject;
        february.TotalDebits.Should().Be(25_000m, "25% of the 100,000 above 10,800,000");
    }

    [Fact]
    public async Task PerformanceFee_MarkDatedBeforeTheBooksOpen_Blocks_AndTheNamedRemedyDraftsTheFee()
    {
        Post(new(2026, 1, 1), (LedgerAccounts.Cash, 10_000_000m, 0m), (LedgerAccounts.InvestorCapitalFor("lp-1"), 0m, 10_000_000m));
        Post(new(2026, 1, 20), (LedgerAccounts.Cash, 1_000_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 1_000_000m));
        var terms = PerformanceTerms();
        terms["crystallize"] = 1m;
        await SeedAsync(PerformanceFeeAccrualCalculation.CalculationKind, terms);
        var fixture = await CreateFixtureAsync();

        var held = (await fixture.Runner.RunDueAsync(Due(JanuaryEnd))).Should().ContainSingle().Subject;

        held.State.Should().Be(AutomatedJournalScheduleStateDto.Blocked, "a missed fee is never recorded as nothing due");
        held.Blockers.Should().ContainSingle().Which.Should().Contain("'openingBalanceDate' as 20260101").And.Contain("register a new schedule");

        // As the message says: end this schedule and register the corrected terms as a new one.
        await RegistryAsync(session => session.StopScheduleAsync(ScheduleId, 1, null, "controller", "Entered without the opening balance date", Registered));
        var corrected = new Dictionary<string, decimal>(terms) { ["openingBalanceDate"] = 20260101m };
        await RegisterScheduleAsync("corrected", corrected, RecurringJournalCadence.Monthly, FebruaryEnd);
        await fixture.Runner.RunDueAsync(Due(JanuaryEnd).AddHours(1));

        var january = (await fixture.Drafts.ListAsync(Fund, Book)).Should().ContainSingle().Subject;
        january.TotalDebits.Should().Be(200_000m);
        january.Memo.Should().Contain("net assets 10000000.00 at the opening balance of 2026-01-01");

        await PostFeeDraftAsync(fixture, january, JanuaryEnd);
        var february = Occurrence(await fixture.Runner.RunDueAsync(Due(FebruaryEnd)), "corrected", FebruaryEnd);
        february.State.Should().Be(AutomatedJournalScheduleStateDto.NoDraftRequired, "the ended schedule no longer holds this one up");
        february.Summary.Should().Contain("high-water mark 10800000.00 at 2026-01-31 set by journal");
    }

    private static AutomatedJournalScheduledRunResult Occurrence(IReadOnlyList<AutomatedJournalScheduledRunResult> results, string scheduleId, DateOnly date)
        => results.Single(result => result.RunKey == RecurringJournalIdentity.OccurrenceKey(scheduleId, date));

    private async Task RegisterScheduleAsync(string scheduleId, Dictionary<string, decimal> terms, RecurringJournalCadence cadence, DateOnly endsOn, int version = 0)
    {
        await using var session = await new FileRecurringJournalStore(Path.Combine(_root, "recurring")).OpenSessionAsync();
        await session.RegisterScheduleAsync(new RecurringJournalSchedule(scheduleId, TemplateId, new LedgerBookKey(Fund, "Fund"),
            cadence, JanuaryEnd, "controller", Registered, new Dictionary<string, decimal>(terms), endsOn: endsOn), Scope, [Source()], "controller", version, Registered);
    }

    // Posting keeps the draft's recurring provenance on the journal, as the workbench does.
    private async Task PostFeeDraftAsync(Fixture fixture, ManualJournalEntryDraftDto draft, DateOnly date)
    {
        _ledger.PostLines(At(date), draft.Memo ?? "Performance fee",
            [(LedgerAccounts.PerformanceFeeExpenseFor(Fund), draft.TotalDebits, 0m), (LedgerAccounts.PerformanceFeePayableFor(Fund), 0m, draft.TotalDebits)],
            new JournalEntryMetadata(EffectiveDate: date, Tags: new Dictionary<string, string>
            {
                [RecurringJournalEvidenceGuard.EvidenceTag] = draft.RecurringJournalEvidenceJson!,
                [RecurringJournalEvidenceGuard.DigestTag] = draft.RecurringJournalEvidenceDigest!
            }));
        await fixture.Drafts.SaveAsync(draft with { Status = ManualJournalEntryStatusDto.Posted, PostedAtUtc = Registered, PostedBy = "controller" });
    }
}
