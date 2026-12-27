using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.FundAdministration;
using Meridian.Ledger;
using Meridian.Ui.Shared.Services;
using Meridian.Contracts.FundStructure;
using Meridian.Storage.Ledger;
using NSubstitute;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// Each asset month is charged exactly once: late registration, overlapping schedules, blocked
/// periods and interrupted runs neither lose a month nor repeat one.
/// </summary>
public sealed partial class RecurringJournalCalculationTests
{
    private FileFixedAssetRegister AssetRegister() => new(Path.Combine(_root, "registers"));

    [Fact]
    public async Task Depreciation_AssetRegisteredAfterARun_BlocksUntilItsEarlierMonthsAreDecided_ThenCatchesUp()
    {
        var register = AssetRegister();
        await register.UpsertAsync(Asset(Guid.NewGuid(), "Server", 36_000m, 36, new(2026, 1, 1)));
        await SeedAsync(FixedAssetDepreciationCalculation.CalculationKind, new());
        var fixture = await CreateFixtureAsync(assets: register);
        await fixture.Runner.RunDueAsync(Due(JanuaryEnd));
        // January is already drafted without this asset, so its January charge belongs to no run.
        var late = Asset(Guid.NewGuid(), "Late invoice", 12_000m, 24, new(2026, 1, 10));
        await register.UpsertAsync(late);

        var blocked = await fixture.Runner.RunDueAsync(Due(FebruaryEnd));

        blocked[^1].State.Should().Be(AutomatedJournalScheduleStateDto.Blocked);
        blocked[^1].Blockers.Should().ContainSingle().Which.Should().Contain("Late invoice").And.Contain("2026-01-31").And.Contain("already depreciated through");

        // Nothing recorded yet: January joins the February run instead of disappearing.
        await register.UpsertAsync(late with { DepreciatedThrough = new DateOnly(2025, 12, 31) });
        await fixture.Runner.RunDueAsync(Due(FebruaryEnd).AddHours(1));

        var february = (await fixture.Drafts.ListAsync(Fund, Book)).Single(draft => draft.AccountingDate == FebruaryEnd);
        february.TotalDebits.Should().Be(1_000m + 500m + 500m);
        february.Memo.Should().Contain("including 500.00 for earlier periods not charged before");
    }

    [Theory]
    [InlineData(ManualJournalEntryStatusDto.NeedsFix, 0, 1_000, 0)]
    [InlineData(ManualJournalEntryStatusDto.Posted, 1_000, 0, 0)]
    [InlineData(ManualJournalEntryStatusDto.Rejected, 0, 0, 1_000)]
    [InlineData(ManualJournalEntryStatusDto.Reversed, 0, 0, 1_000)]
    public async Task Depreciation_WorkbenchCountsAChargeByItsJournal_AndClearsTheRetirementWarningOnceReversed(
        ManualJournalEntryStatusDto status, int posted, int awaiting, int withdrawn)
    {
        var register = AssetRegister();
        var asset = Asset(Guid.NewGuid(), "Server", 36_000m, 36, new(2026, 1, 1)) with { DepreciatedThrough = new DateOnly(2025, 12, 31) };
        await register.UpsertAsync(asset);
        await SeedAsync(FixedAssetDepreciationCalculation.CalculationKind, new());
        var fixture = await CreateFixtureAsync(assets: register);
        await fixture.Runner.RunDueAsync(Due(JanuaryEnd));
        var draft = (await fixture.Drafts.ListAsync(Fund, Book)).Should().ContainSingle().Subject;
        await fixture.Drafts.SaveAsync(draft with
        {
            Status = status,
            ValidationIssues = [new("missing", AccountingConfigurationValidationSeverityDto.Critical, "GL account was not found.")]
        });
        // Retired before the month that was already drafted.
        await register.UpsertAsync(asset with { RetiredOn = new DateOnly(2026, 1, 15), EvidenceUri = "evidence://sale" });
        var ledger = Substitute.For<ILedgerJournalStore>();
        ledger.GetLedgerBookAsync(Book, Arg.Any<CancellationToken>()).Returns(new LedgerBookRecord(Book, Fund, Guid.NewGuid(),
            FundStructureNodeKindDto.Fund, "Fund book", "USD", Registered, Registered));
        var service = new FixedAssetDepreciationService(register, new FileRecurringJournalStore(Path.Combine(_root, "recurring")),
            new Periods(_closedMonths), fixture.Drafts, ledger);

        var workbench = await service.GetAsync(asset.TenantId, asset.CompanyId, Fund, Book, true, false, CancellationToken.None);

        workbench.Assets.Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            Posted = (decimal)posted,
            AwaitingPosting = (decimal)awaiting,
            Withdrawn = (decimal)withdrawn,
            NetBookValue = 36_000m - posted,
            ChargedAfterRetirement = withdrawn > 0 ? 0m : 1_000m
        });
        var run = workbench.Runs.Should().ContainSingle().Subject;
        run.PeriodId.Should().Be(draft.PeriodId, "the journal link needs the exact period");
        run.JournalStatus.Should().Be(status.ToString());
        (run.Reason == "GL account was not found.").Should().Be(status == ManualJournalEntryStatusDto.NeedsFix);
    }

    [Fact]
    public async Task Depreciation_RecordedMonthsAreNotChargedAgain()
    {
        var register = AssetRegister();
        // In service for a year; the ledger already holds depreciation through December.
        await register.UpsertAsync(Asset(Guid.NewGuid(), "Server", 36_000m, 36, new(2025, 1, 1)) with { DepreciatedThrough = new DateOnly(2025, 12, 31) });
        await SeedAsync(FixedAssetDepreciationCalculation.CalculationKind, new());
        var fixture = await CreateFixtureAsync(assets: register);

        await fixture.Runner.RunDueAsync(Due(FebruaryEnd));

        (await fixture.Drafts.ListAsync(Fund, Book)).Select(static draft => draft.TotalDebits).Should().Equal(1_000m, 1_000m);
    }

    [Fact]
    public async Task Depreciation_ClosedPeriodKeepsItsOwnCharge_AndIsDraftedWhenReopened()
    {
        var register = AssetRegister();
        await register.UpsertAsync(Asset(Guid.NewGuid(), "Server", 36_000m, 36, new(2026, 1, 1)) with { DepreciatedThrough = new DateOnly(2025, 12, 31) });
        await SeedAsync(FixedAssetDepreciationCalculation.CalculationKind, new());
        _closedMonths.Add(1);
        var fixture = await CreateFixtureAsync(assets: register);

        await fixture.Runner.RunDueAsync(Due(FebruaryEnd));
        // January's charge is not pushed into February behind the operator's back.
        (await fixture.Drafts.ListAsync(Fund, Book)).Should().ContainSingle().Which.TotalDebits.Should().Be(1_000m);

        _closedMonths.Clear();
        await fixture.Runner.RunDueAsync(Due(FebruaryEnd).AddHours(1));

        (await fixture.Drafts.ListAsync(Fund, Book)).Select(static draft => (draft.AccountingDate, draft.TotalDebits))
            .Should().BeEquivalentTo([(JanuaryEnd, 1_000m), (FebruaryEnd, 1_000m)]);
    }

    [Fact]
    public async Task Depreciation_SecondScheduleForTheSameBook_ChargesNothingTwice()
    {
        var register = AssetRegister();
        await register.UpsertAsync(Asset(Guid.NewGuid(), "Server", 36_000m, 36, new(2026, 1, 1)));
        await SeedAsync(FixedAssetDepreciationCalculation.CalculationKind, new(), endsOn: JanuaryEnd);
        await using (var session = await new FileRecurringJournalStore(Path.Combine(_root, "recurring")).OpenSessionAsync())
        {
            var first = session.CurrentSchedules.Single();
            var template = new JournalTemplate("duplicate-template", "Duplicate", "Same assets again", [], calculation: new(FixedAssetDepreciationCalculation.CalculationKind));
            await session.ConfigureAsync(new RecurringJournalSchedule("duplicate", template.TemplateId, first.Schedule.LedgerKey,
                RecurringJournalCadence.Monthly, JanuaryEnd, "controller", Registered, endsOn: JanuaryEnd), template, first.Scope, first.Evidence,
                "controller", 0, 0, Registered);
        }
        var fixture = await CreateFixtureAsync(assets: register);

        var results = await fixture.Runner.RunDueAsync(Due(JanuaryEnd));

        results.Select(static result => result.State).Should().BeEquivalentTo(
            [AutomatedJournalScheduleStateDto.DraftReady, AutomatedJournalScheduleStateDto.NoDraftRequired]);
        (await fixture.Drafts.ListAsync(Fund, Book)).Should().ContainSingle().Which.TotalDebits.Should().Be(1_000m);
    }

    [Fact]
    public void Depreciation_InterruptedOccurrenceChargesExactlyWhatItPinned()
    {
        var scope = new RecurringJournalScope(Fund, Book, "entity", "USD", Tenant, Company);
        var first = Asset(Guid.NewGuid(), "Server", 36_000m, 36, new(2026, 1, 1));
        var pinned = FixedAssetDepreciationPlanner.Plan(scope, [first], new(2026, 1, 1), JanuaryEnd, FixedAssetDepreciationHistory.Empty)
            .Single().ObligationKeys.ToHashSet();

        // The asset was retired and another registered before the interrupted run resumed.
        var resumed = FixedAssetDepreciationPlanner.Plan(scope,
            [first with { RetiredOn = new DateOnly(2026, 1, 15) }, Asset(Guid.NewGuid(), "New", 12_000m, 24, new(2026, 1, 1))],
            new(2026, 1, 1), JanuaryEnd, FixedAssetDepreciationHistory.Empty with { OwnKeys = pinned });

        resumed.Should().ContainSingle().Which.ObligationKeys.Should().BeEquivalentTo(pinned);
    }

    [Fact]
    public void Depreciation_UnsupportedAssetBlocksTheBookUntilItIsRetired()
    {
        var scope = new RecurringJournalScope(Fund, Book, "entity", "USD", Tenant, Company);
        var units = Asset(Guid.NewGuid(), "Press", 36_000m, 36, new(2026, 1, 1));
        units = units with { Asset = units.Asset with { Method = DepreciationMethod.UnitsOfProduction, TotalUnits = 100 } };
        var server = Asset(Guid.NewGuid(), "Server", 36_000m, 36, new(2026, 2, 1));
        IReadOnlyList<FixedAssetDepreciationCharge> Plan(FixedAssetRegisterEntry press) => FixedAssetDepreciationPlanner.Plan(
            scope, [press, server], new(2026, 2, 1), FebruaryEnd, FixedAssetDepreciationHistory.Empty);

        FluentActions.Invoking(() => Plan(units)).Should().Throw<InvalidOperationException>().WithMessage("*Press*units of production*");
        Plan(units with { RetiredOn = JanuaryEnd }).Should().ContainSingle().Which.Amount.Should().Be(1_000m);
    }

    [Theory]
    [InlineData(RecurringJournalCadence.Monthly, "2026-12-31", "2027-01-31", "2027-02-28")]
    [InlineData(RecurringJournalCadence.Quarterly, "2027-02-28", "2027-05-31", "2027-08-31")]
    public void MonthEndSchedule_StaysOnMonthEnds(RecurringJournalCadence cadence, string second, string third, string fourth)
    {
        RecurringJournalSchedule Schedule(bool monthEnd) => new("s", "t", new(Fund, Book.ToString("D")), cadence, new(2026, 11, 30), "a", Registered, monthEnd: monthEnd);

        Enumerable.Range(1, 3).Select(Schedule(true).EffectiveDateFor).Should().Equal(DateOnly.Parse(second), DateOnly.Parse(third), DateOnly.Parse(fourth));
        // Existing schedules keep the dates their retained occurrences are identified by.
        Schedule(false).EffectiveDateFor(1).Day.Should().Be(cadence == RecurringJournalCadence.Monthly ? 30 : 28);
        RecurringJournalScheduleSnapshot.Capture(Schedule(true)).ToSchedule().MonthEnd.Should().BeTrue();
        FluentActions.Invoking(() => new RecurringJournalSchedule("s", "t", new(Fund, "b"), RecurringJournalCadence.Monthly, new(2026, 11, 29), "a", Registered, monthEnd: true))
            .Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task FixedAssetRegister_KeepsEarlierEntries_AndFixesTheRecordedDate()
    {
        var register = AssetRegister();
        var asset = Asset(Guid.NewGuid(), "Server", 36_000m, 36, new(2025, 1, 1));
        await register.UpsertAsync(asset);
        await register.UpsertAsync(asset with { RegisteredBy = "retry", RegisteredAtUtc = Registered.AddDays(1) });
        await register.UpsertAsync(asset with { DepreciatedThrough = new DateOnly(2025, 12, 31) });
        await register.UpsertAsync(asset with { RetiredOn = FebruaryEnd, RegisteredBy = "disposer", EvidenceUri = "evidence://sale" });

        var saved = (await AssetRegister().ListAsync(Tenant, Company, Fund, Book)).Should().ContainSingle().Subject;

        saved.RegisteredBy.Should().Be("disposer");
        saved.DepreciatedThrough.Should().Be(new DateOnly(2025, 12, 31), "retiring an asset does not forget what was recorded");
        saved.Revisions.Should().HaveCount(2, "an identical retry adds nothing");
        saved.Revisions[0].Should().Be(new FixedAssetRegisterRevision("controller", Registered, "evidence://fixed-asset-invoice", null, null));
        await FluentActions.Awaiting(() => register.UpsertAsync(asset with { DepreciatedThrough = new DateOnly(2025, 6, 30) }))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*cannot be changed*");
        await FluentActions.Awaiting(() => register.UpsertAsync(Asset(Guid.NewGuid(), "Desk", 100m, 10, new(2025, 1, 1)) with { DepreciatedThrough = new DateOnly(2025, 6, 15) }))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*month-end*");
    }

    [Fact]
    public async Task FixedAssetRegister_NewYenAssetChargesWholeYen_AndAnEarlierOneKeepsItsSchedule()
    {
        var scope = new RecurringJournalScope(Fund, Book, "entity", "JPY", Tenant, Company);
        var register = AssetRegister();
        var asset = Asset(Guid.NewGuid(), "Press", 100_000m, 36, new(2026, 1, 1));
        asset = asset with { Asset = asset.Asset with { Currency = "JPY" } };

        var saved = await register.UpsertAsync(asset with { ChargeDecimals = 7 });

        saved.ChargeDecimals.Should().Be(0, "the register decides the precision, not the caller");
        var charges = FixedAssetDepreciationPlanner.Periods(scope, saved);
        charges[0].Amount.Should().Be(2_778m);
        charges.Should().OnlyContain(charge => charge.Amount == decimal.Truncate(charge.Amount));
        charges.Sum(static charge => charge.Amount).Should().Be(100_000m);

        // The file an earlier build wrote: it has no precision, and its charges were posted at 2 decimals.
        var path = Path.Combine(_root, "registers", "fixed-asset-register.json");
        var json = await File.ReadAllTextAsync(path);
        var earlierJson = System.Text.RegularExpressions.Regex.Replace(json, "\\s*\"chargeDecimals\":\\s*0,", "");
        earlierJson.Should().NotBe(json).And.NotContain("chargeDecimals");
        await File.WriteAllTextAsync(path, earlierJson);

        var retired = await AssetRegister().UpsertAsync(asset with { RetiredOn = new DateOnly(2026, 6, 30), EvidenceUri = "evidence://sale" });

        retired.ChargeDecimals.Should().BeNull("a later save must not move the asset to the new rule");
        FixedAssetDepreciationPlanner.Periods(scope, retired)[0].Amount.Should().Be(2_777.78m);
    }
}
