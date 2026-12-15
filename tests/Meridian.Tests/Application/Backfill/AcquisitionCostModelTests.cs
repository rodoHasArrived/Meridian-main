using FluentAssertions;
using Meridian.Application.Backfill;
using Meridian.Contracts.Backfill;
using Meridian.Core.Config;
using Xunit;

namespace Meridian.Tests.Application.Backfill;

/// <summary>
/// Synthetic pricing fixtures for <see cref="AcquisitionCostModel"/>. Every expected amount is worked by
/// hand in the test comments; none is derived by calling the model.
/// </summary>
public sealed class AcquisitionCostModelTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 17, 0, 0, TimeSpan.Zero);

    private static ProviderPricingPlanConfig MeteredPlan(long? used = 8_000, DateTimeOffset? usageAsOf = null) => new(
        PlanName: "Synthetic Standard",
        FixedFeePerPeriod: 100m,
        IncludedUnitsPerPeriod: 10_000,
        OverageUnitPrice: 0.01m,
        UnitsUsedThisPeriod: used,
        UsageAsOf: usageAsOf ?? Now.AddDays(-1));

    [Fact]
    public void IncrementalChargeCoversOnlyUnitsBeyondTheRemainingAllowance()
    {
        // 10,000 included − 8,000 used = 2,000 remaining; 5,000 proposed − 2,000 = 3,000 beyond.
        // 3,000 × $0.01 = $30 incremental; period total = $100 fixed + $30 = $130.
        var cost = AcquisitionCostModel.Estimate("synthetic", MeteredPlan(), 5_000, Now);

        cost.ProposedUnits.Should().Be(5_000);
        cost.IncludedUnitsRemaining.Should().Be(2_000);
        cost.UnitsBeyondAllowanceMinimum.Should().Be(3_000);
        cost.UnitsBeyondAllowanceMaximum.Should().Be(3_000);
        cost.IncrementalCharge.Should().Be(30m);
        cost.ModeledPeriodTotal.Should().Be(130m);
        cost.IsComplete.Should().BeTrue();
        cost.UsageSource.Should().Be(AcquisitionCostModel.UsageOperatorEntered);
        cost.IncrementalCharge.Should().NotBe(130m, "the fixed subscription fee is not a marginal acquisition cost");
    }

    [Fact]
    public void UsageWithinTheIncludedAllowanceIsNotBilledAgain()
    {
        // 2,000 remaining and 1,500 proposed: nothing beyond the allowance; period total stays at the $100 fee.
        var cost = AcquisitionCostModel.Estimate("synthetic", MeteredPlan(), 1_500, Now);

        cost.IncrementalCharge.Should().Be(0m);
        cost.ModeledPeriodTotal.Should().Be(100m);
        cost.ExceedsPlanAllowance.Should().BeFalse();
    }

    [Fact]
    public void CreditsAreCountedPerRequestWeightNotPerRequest()
    {
        // 150 historical requests × 5 credits = 750 credits against 1,000 remaining (1,000 included, 0 used).
        var plan = new ProviderPricingPlanConfig("Synthetic Credits", UsageUnit: "credits", FixedFeePerPeriod: 0m,
            IncludedUnitsPerPeriod: 1_000, OverageUnitPrice: 0.002m, UnitsPerHistoricalRequest: 5,
            UnitsUsedThisPeriod: 0, UsageAsOf: Now);

        var cost = AcquisitionCostModel.Estimate("synthetic", plan, 150, Now);

        cost.ProposedRequests.Should().Be(150);
        cost.ProposedUnits.Should().Be(750);
        cost.IncludedUnitsRemaining.Should().Be(1_000);
        cost.UnitsBeyondAllowanceMaximum.Should().Be(0);
        cost.IncrementalCharge.Should().Be(0m);

        // 250 requests × 5 = 1,250 credits: 250 credits beyond × $0.002 = $0.50, not 250 requests' worth.
        var larger = AcquisitionCostModel.Estimate("synthetic", plan, 250, Now);
        larger.ProposedUnits.Should().Be(1_250);
        larger.UnitsBeyondAllowanceMinimum.Should().Be(250);
        larger.IncrementalCharge.Should().Be(0.50m);
    }

    [Fact]
    public void UnknownOveragePriceIsReportedAsUnpricedNotFree()
    {
        // Fixed $100 known; 3,000 units beyond the allowance have no declared price.
        var plan = MeteredPlan() with { OverageUnitPrice = null };

        var cost = AcquisitionCostModel.Estimate("synthetic", plan, 5_000, Now);

        cost.IncrementalCharge.Should().BeNull();
        cost.IncrementalChargeLowerBound.Should().Be(0m);
        cost.IncrementalChargeUpperBound.Should().BeNull();
        cost.UnpricedUnits.Should().Be(3_000);
        cost.ModeledPeriodTotal.Should().BeNull();
        cost.ModeledPeriodTotalKnownPortion.Should().Be(100m);
        cost.IsComplete.Should().BeFalse();
        cost.Assumptions.Should().Contain(text => text.Contains("unpriced, not free"));
    }

    [Fact]
    public void UnknownUsageProducesABoundedRangeInsteadOfAnExactCharge()
    {
        // Usage unknown: 5,000 proposed against 10,000 included could be entirely within (0 beyond)
        // or entirely beyond (5,000 beyond × $0.01 = $50).
        var cost = AcquisitionCostModel.Estimate("synthetic", MeteredPlan(used: null), 5_000, Now);

        cost.UnitsUsedBeforeAcquisition.Should().BeNull();
        cost.UsageSource.Should().Be(AcquisitionCostModel.UsageUnknown);
        cost.IncrementalCharge.Should().BeNull();
        cost.IncrementalChargeLowerBound.Should().Be(0m);
        cost.IncrementalChargeUpperBound.Should().Be(50m);
        cost.ModeledPeriodTotal.Should().BeNull();
        cost.ModeledPeriodTotalKnownPortion.Should().Be(100m);
        cost.MayExceedPlanAllowance.Should().BeTrue();
        cost.ExceedsPlanAllowance.Should().BeFalse();
    }

    [Fact]
    public void UsageReadInAnEarlierBillingPeriodIsIgnored()
    {
        // November usage says nothing about December's allowance position.
        var stale = MeteredPlan(usageAsOf: new DateTimeOffset(2026, 11, 30, 23, 0, 0, TimeSpan.Zero));

        var cost = AcquisitionCostModel.Estimate("synthetic", stale, 5_000, Now);

        cost.UnitsUsedBeforeAcquisition.Should().BeNull();
        cost.IncrementalCharge.Should().BeNull();
        cost.Assumptions.Should().Contain(text => text.Contains("outside the current billing period"));
    }

    [Fact]
    public void HostObservedUsageIsUsedOnlyWhenNoOperatorUsageIsCurrent()
    {
        // Daily plan, 100 included, $1 per unit beyond; host observed 90 used today; 25 proposed → 15 beyond → $15.
        var plan = new ProviderPricingPlanConfig("Synthetic Daily", BillingPeriod: "daily", FixedFeePerPeriod: 0m,
            IncludedUnitsPerPeriod: 100, OverageUnitPrice: 1m);

        var cost = AcquisitionCostModel.Estimate("synthetic", plan, 25, Now, observedUnitsThisPeriod: 90);

        cost.UsageSource.Should().Be(AcquisitionCostModel.UsageHostObserved);
        cost.IncrementalCharge.Should().Be(15m);
        cost.Assumptions.Should().Contain(text => text.Contains("other clients sharing the account"));
    }

    [Fact]
    public void APlanThatRefusesOverageFlagsTheBreachWithoutBillingIt()
    {
        var plan = MeteredPlan() with { OverageAllowed = false, OverageUnitPrice = null };

        var cost = AcquisitionCostModel.Estimate("synthetic", plan, 5_000, Now);

        cost.ExceedsPlanAllowance.Should().BeTrue();
        cost.UnitsBeyondAllowanceMinimum.Should().Be(3_000);
        cost.IncrementalCharge.Should().Be(0m);
        cost.ModeledPeriodTotal.Should().Be(100m);
        cost.Assumptions.Should().Contain(text => text.Contains("refuses usage beyond its allowance"));
    }

    [Fact]
    public void RepricingUsesTheRetainedTermsNotTodaysPlan()
    {
        // Retained at submission: 2,000 remaining at $0.01. Observed 6,000 requests → 4,000 beyond → $40.
        var submitted = AcquisitionCostModel.Estimate("synthetic", MeteredPlan(), 5_000, Now);

        var observed = AcquisitionCostModel.Reprice(submitted, 6_000);

        observed.OverageUnitPrice.Should().Be(0.01m);
        observed.UnitsBeyondAllowanceMinimum.Should().Be(4_000);
        observed.IncrementalCharge.Should().Be(40m);
        observed.ModeledPeriodTotal.Should().Be(140m);
        observed.Assumptions.Should().Contain(text => text.StartsWith("Repriced"));
        AcquisitionCostModel.Reprice(observed, 6_000).Assumptions.Count(text => text.StartsWith("Repriced")).Should().Be(1);
    }

    [Fact]
    public void PlanRevisionsAreSelectedByEffectiveDate()
    {
        var old = MeteredPlan() with { PlanName = "2026 H1", EffectiveTo = new DateOnly(2026, 6, 30) };
        var current = MeteredPlan() with { PlanName = "2026 H2", EffectiveFrom = new DateOnly(2026, 7, 1), OverageUnitPrice = 0.02m };

        AcquisitionCostModel.SelectPlan([old, current], new DateOnly(2026, 3, 1), out _)!.PlanName.Should().Be("2026 H1");
        AcquisitionCostModel.SelectPlan([old, current], new DateOnly(2026, 12, 7), out _)!.PlanName.Should().Be("2026 H2");

        AcquisitionCostModel.SelectPlan([MeteredPlan(), current], new DateOnly(2026, 12, 7), out var overlap).Should().BeNull();
        overlap.Should().Contain("overlap");
        AcquisitionCostModel.SelectPlan([old], new DateOnly(2026, 12, 7), out var expired).Should().BeNull();
        expired.Should().Contain("No declared pricing plan is effective");
    }

    [Theory]
    [InlineData("usd", "currency")]
    [InlineData("USD", "units per historical request")]
    public void InvalidPlansAreRejectedWithAReason(string currency, string expected)
    {
        var plan = MeteredPlan() with { Currency = currency, UnitsPerHistoricalRequest = currency == "USD" ? 0 : 1 };

        AcquisitionCostModel.SelectPlan([plan], new DateOnly(2026, 12, 7), out var reason).Should().BeNull();
        reason.Should().Contain(expected);
        var estimate = () => AcquisitionCostModel.Estimate("synthetic", plan, 1, Now);
        estimate.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void QuotaEstimateCarriesTheModeledCostOnlyForADeclaredProvider()
    {
        var baseline = new BackfillQuotaEstimate(10, null, null, null, null, null, null, null, 0, null, null, false, "test");
        var config = new BackfillConfig(PricingPlans: new() { ["Synthetic"] = [MeteredPlan()] });
        var counted = 0;

        var priced = BackfillQuotaPlanner.WithModeledCost(baseline, config, "synthetic", Now, () => { counted++; return 5_000; }, null, null);
        var unpriced = BackfillQuotaPlanner.WithModeledCost(baseline, config, "other", Now, () => { counted++; return 5_000; }, null, null);

        priced.ModeledCost!.IncrementalCharge.Should().Be(30m);
        unpriced.Should().BeSameAs(baseline);
        counted.Should().Be(1, "requests are counted only when a plan will price them");
    }

    [Fact]
    public void WholePeriodOverageUsesTheAllowanceBeforeAddingLargeUnitCounts()
    {
        var plan = MeteredPlan(long.MaxValue) with { IncludedUnitsPerPeriod = long.MaxValue };

        var cost = AcquisitionCostModel.Estimate("synthetic", plan, 1, Now);

        cost.IncrementalCharge.Should().Be(0.01m);
        cost.ModeledPeriodTotal.Should().Be(100.01m);
    }

    [Fact]
    public void OverRangePricingDoesNotDiscardTheQuotaEstimate()
    {
        var baseline = new BackfillQuotaEstimate(10, null, null, null, null, null, null, null, 0, null, null, false, "test");
        var plan = MeteredPlan(10_000) with { OverageUnitPrice = decimal.MaxValue };
        var config = new BackfillConfig(PricingPlans: new() { ["synthetic"] = [plan] });

        var estimate = BackfillQuotaPlanner.WithModeledCost(baseline, config, "synthetic", Now, () => 10, null, null);

        estimate.Should().Be(baseline with { ModeledCostUnavailableReason = "The modeled cost exceeds the supported numerical range." });
    }
}
