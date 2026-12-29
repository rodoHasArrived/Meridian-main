using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Meridian.Instruments.FixedIncome;
using Meridian.Instruments.FixedIncome.Verification;
using NSubstitute;

namespace Meridian.Tests.FixedIncome;

public sealed partial class BondAnalyticsServiceTests
{
    [Fact]
    public async Task IndependentCheck_IsOmittedUnlessRequested_SoRetainedOutputIsUnchanged()
    {
        var result = (await Service(Bond(), new QlNetBondPricingCheck()).CalculateAsync(Request(yield: 0.05m)))!;
        result.IndependentCheck.Should().BeNull();
        JsonSerializer.Serialize(result).Should().NotContain("IndependentCheck");
        JsonSerializer.Serialize(Request(yield: 0.05m)).Should().NotContain("IncludeIndependentCheck");
    }

    [Fact]
    public async Task IndependentCheck_QlNetAgreesWithPublishedExcelYieldExample()
    {
        var bond = Bond(coupon: 5.75m);
        var payload = JsonSerializer.Deserialize<Dictionary<string, object?>>(bond.AssetSpecificTerms.GetRawText())!;
        payload["issueDate"] = "2007-11-15";
        payload["maturity"] = "2016-11-15";
        bond = bond with
        {
            EffectiveFrom = new DateTimeOffset(2007, 11, 15, 0, 0, 0, TimeSpan.Zero),
            AssetSpecificTerms = JsonSerializer.SerializeToElement(payload)
        };
        var context = new BondCalculationContext(new DateTimeOffset(2008, 2, 15, 0, 0, 0, TimeSpan.Zero));
        var plain = (await Service(bond).CalculateAsync(new(SecurityId, context, CleanPrice: 95.04287m)))!;
        var checkedResult = (await Service(bond, new QlNetBondPricingCheck()).CalculateAsync(
            new(SecurityId, context, CleanPrice: 95.04287m) { IncludeIndependentCheck = true }))!;

        checkedResult.IndependentCheck!.Status.Should().Be(BondPricingIndependentCheckStatus.Agreed, checkedResult.IndependentCheck.Reason);
        checkedResult.IndependentCheck.Comparisons.Single(static c => c.Measure == "YieldFromDirtyPrice")
            .Independent.Should().BeApproximately(0.065m, 0.0000001m);
        // The check is additive: every Meridian figure is identical with and without it.
        (checkedResult with { IndependentCheck = null, IndependentScheduleCheck = null }).Should().BeEquivalentTo(plain);
    }

    [Fact]
    public async Task IndependentCheck_WithoutRegisteredEngine_IsUnavailableAndDoesNotBlock()
    {
        var result = (await Service(Bond()).CalculateAsync(Request(yield: 0.05m) with { IncludeIndependentCheck = true }))!;
        result.Blockers.Should().BeEmpty();
        result.DirtyPrice.Should().BeApproximately(100m, 0.00000001m);
        result.IndependentCheck!.Status.Should().Be(BondPricingIndependentCheckStatus.Unavailable);
        result.IndependentCheck.Reason.Should().Contain("No independent pricing engine");
    }

    [Fact]
    public async Task IndependentCheck_EngineFailure_IsReportedWithoutAlteringMeridianFigures()
    {
        var failing = Substitute.For<IBondPricingIndependentCheck>();
        failing.Check(Arg.Any<BondPricingIndependentCheckInput>(), Arg.Any<CancellationToken>())
            .Returns(_ => throw new InvalidOperationException("worker crashed"));
        var plain = (await Service(Bond()).CalculateAsync(Request(yield: 0.05m)))!;
        var result = (await Service(Bond(), failing).CalculateAsync(Request(yield: 0.05m) with { IncludeIndependentCheck = true }))!;

        result.IndependentCheck!.Status.Should().Be(BondPricingIndependentCheckStatus.Unavailable);
        result.IndependentCheck.Reason.Should().Contain("worker crashed");
        (result with { IndependentCheck = null, IndependentScheduleCheck = null }).Should().BeEquivalentTo(plain);
    }

    [Fact]
    public async Task IndependentCheck_IsNotRunOnBlockedResults()
    {
        var engine = Substitute.For<IBondPricingIndependentCheck>();
        var blocked = (await Service(Bond("ZeroCoupon", coupon: null, frequency: "AtMaturity"), engine)
            .CalculateAsync(Request(yield: 0.05m) with { IncludeIndependentCheck = true }))!;
        blocked.IsBlocked.Should().BeTrue();
        blocked.IndependentCheck.Should().BeNull();
        engine.DidNotReceiveWithAnyArgs().Check(default!, default);
    }

    private static BondAnalyticsService Service(SecurityDetailDto security, IBondPricingIndependentCheck? check)
    {
        var query = Substitute.For<ISecurityMasterQueryService>();
        query.GetByIdAsync(SecurityId, Arg.Any<CancellationToken>()).Returns(security);
        return new(query, new StaticBusinessDayCalendarSource([BusinessDayCalendars.WeekendsOnly]), independentCheck: check);
    }
}
