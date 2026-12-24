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
}
