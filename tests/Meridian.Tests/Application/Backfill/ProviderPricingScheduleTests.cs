using Meridian.Application.Backfill;
using Meridian.Core.Config;
using Meridian.Ui.Shared.Services;
using Xunit;

namespace Meridian.Tests.Application.Backfill;

public sealed class ProviderPricingScheduleTests : Meridian.Tests.Infrastructure.TempDirectoryTestBase
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 17, 0, 0, TimeSpan.Zero);
    private static readonly ProviderPricingPlanConfig Plan = new("Sample", FixedFeePerPeriod: 10,
        IncludedUnitsPerPeriod: 10, OverageUnitPrice: 2, UnitsUsedThisPeriod: 9, UsageAsOf: Now,
        EffectiveFrom: new(2026, 12, 1), EffectiveTo: new(2026, 12, 31));

    private static PricingDraft Draft(AppConfig config) => new(ProviderPricingSchedule.Read(config, "sample").Revision,
        null, Plan, 3, new(2026, 12, 7));

    [Fact]
    public async Task SavesThroughConfigurationLockAndPreservesReceiptTerms()
    {
        var store = new ConfigStore(Path.Combine(TestDataRoot, "appsettings.json"));
        var draft = Draft(store.Load());
        var sample = ProviderPricingSchedule.Evaluate(store.Load(), "sample", draft, Now, false);
        Assert.Null(sample.Config.Backfill?.PricingPlans);
        Assert.Equal(4m, sample.Result.Proposed.IncrementalCharge);
        var first = await store.UpdateAsync(c => ProviderPricingSchedule.Evaluate(c, "sample", draft, Now, true));
        var edit = Draft(store.Load()) with { EditIndex = 0, Terms = Plan with { OverageUnitPrice = 3 } };
        await store.UpdateAsync(c => ProviderPricingSchedule.Evaluate(c, "SAMPLE", edit, Now, true));
        var saved = new ConfigStore(store.ConfigPath).Load().Backfill!.PricingPlans!["sample"];
        var current = AcquisitionCostModel.SelectPlan(saved, draft.SampleDate, out _)!;
        Assert.Equal(6m, AcquisitionCostModel.Estimate("sample", current, 3, Now).IncrementalCharge);
        Assert.Equal(4m, AcquisitionCostModel.Reprice(first.Proposed, 3).IncrementalCharge);
        Assert.Equal(2m, first.Proposed.OverageUnitPrice);
        await Assert.ThrowsAsync<PricingConflictException>(() =>
            store.UpdateAsync(c => ProviderPricingSchedule.Evaluate(c, "sample", edit, Now, true)));
    }

    [Fact]
    public void RejectsInclusiveOverlapAndInvalidUnits()
    {
        var config = new AppConfig();
        var saved = ProviderPricingSchedule.Evaluate(config, "sample", Draft(config), Now, true).Config;
        var draft = Draft(saved);
        Assert.Throws<ArgumentException>(() => ProviderPricingSchedule.Evaluate(saved, "sample", draft, Now, true));
        foreach (var invalid in new[] { Plan with { UnitsPerHistoricalRequest = 2 },
            Plan with { EffectiveTo = new DateOnly(2026, 11, 30) }, Plan with { UnitsUsedThisPeriod = -1 } })
            Assert.Throws<ArgumentException>(() => ProviderPricingSchedule.Evaluate(saved, "sample",
                draft with { EditIndex = 0, Terms = invalid }, Now, true));
    }

    [Fact]
    public void IncompleteTermsRemainPreviewableButCannotBeSaved()
    {
        var config = new AppConfig();
        foreach (var terms in new[] { Plan with { UnitsUsedThisPeriod = null }, Plan with { UsageAsOf = null },
            Plan with { OverageUnitPrice = null, IncludedUnitsPerPeriod = 100 } })
        {
            var draft = Draft(config) with { Terms = terms };
            var sample = ProviderPricingSchedule.Evaluate(config, "sample", draft, Now, false);
            Assert.False(sample.Result.Proposed.IsComplete);
            Assert.NotNull(sample.Result.IncompleteReason);
            Assert.Throws<ArgumentException>(() => ProviderPricingSchedule.Evaluate(config, "sample", draft, Now, true));
        }
    }
}
