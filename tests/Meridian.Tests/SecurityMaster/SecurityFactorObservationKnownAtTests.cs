using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.Valuation;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using static Meridian.Tests.SecurityMaster.PrincipalFactorScenario;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// Security Master review Priority 5 (B1): recorded factor observations are read as known at a time,
/// and the cash-flow engine applies the observations known at the run's knowledge cutoff over the
/// contractual factor schedule. The review's acceptance: October's factor is restated from 0.874 to
/// 0.861, recorded on November 3; a run known at November 1 uses 0.874, one known at November 5 uses
/// 0.861, and the receipt diff shows changes only from October onwards.
/// </summary>
public sealed class SecurityFactorObservationKnownAtTests
{
    [Fact]
    public async Task Store_ReadsTheFactorKnownAtTheCutoff()
    {
        ISecurityFactorObservationStore store = Restated();

        (await store.ListEffectiveAsync(BondId, KnownNovember1)).Should().ContainSingle().Which.Factor.Should().Be(0.874m);
        (await store.ListEffectiveAsync(BondId, KnownNovember5)).Should().ContainSingle().Which.Factor.Should().Be(0.861m);
        (await store.ListEffectiveAsync(BondId)).Should().ContainSingle().Which.Factor.Should().Be(0.861m,
            "without a cutoff every recording is known");
        (await store.ListEffectiveAsync(BondId, new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero))).Should().BeEmpty();
    }

    [Fact]
    public async Task Engine_UsesTheFactorKnownAtTheCutoff_AndTheDiffStartsInOctober()
    {
        var service = Service(Restated());

        var before = await EvaluateAsync(service, KnownNovember1);
        var after = await EvaluateAsync(service, KnownNovember5);

        before.Projection.BlockedReason.Should().BeNull();
        after.Projection.BlockedReason.Should().BeNull();
        before.FactorObservations.Should().ContainSingle().Which.Should().Be(new StructuredFactorScheduleEntry(October, 0.874m));
        after.FactorObservations.Should().ContainSingle().Which.Should().Be(new StructuredFactorScheduleEntry(October, 0.861m));
        before.Projection.FactorSchedule.Should().Contain(new StructuredFactorScheduleEntry(October, 0.874m));
        after.Projection.FactorSchedule.Should().Contain(new StructuredFactorScheduleEntry(October, 0.861m));
        after.Projection.InputManifest.Should().Contain(input => input.Kind == "FactorObservations");

        var diff = SecurityCashFlowReceiptDiffCalculator.Compare(SecurityCashFlowReceiptDiffTests.Receipt(before, after));

        diff.Status.Should().Be(SecurityCashFlowDiffStatus.Available);
        diff.Timing!.AssetClass.Should().Be("StructuredCredit");
        diff.Timing.BeforeKnownAt.Should().Be(KnownNovember1);
        diff.Timing.AfterKnownAt.Should().Be(KnownNovember5);
        diff.Timing.FactorChanges.Should().ContainSingle().Which.Should().Be(new SecurityFactorInputChange(October, 0.874m, 0.861m));
        diff.Timing.PeakPrincipalDelta.Should().Be(13_000m);
        diff.Timing.PeakDate.Should().Be(October);
        diff.Periods.Where(period => period.PaymentDate < October)
            .Should().NotBeEmpty().And.OnlyContain(period => period.Change == SecurityCashFlowPeriodChange.Unchanged,
                "factors before October are the same in both runs");
        diff.Periods.Where(period => period.Change != SecurityCashFlowPeriodChange.Unchanged)
            .Should().NotBeEmpty().And.OnlyContain(period => period.PaymentDate >= October);
        // A larger October paydown (0.874 -> 0.861) pays 13,000 more principal on 1,000,000 face,
        // and the smaller balance earns less interest from November.
        diff.TotalPrincipalDelta.Should().Be(0m, "the principal only moves earlier; the total repaid is unchanged");
        diff.TotalInterestDelta.Should().Be(-195m);
        // Independent monthly 30/360 check. October brings 13,000 forward from maturity.
        // The three subsequent coupons each lose 13,000 × 6% / 12 = 65.
        var changed = diff.Periods.Where(p => p.Change != SecurityCashFlowPeriodChange.Unchanged).ToArray();
        changed.Select(p => p.PaymentDate).Should().Equal(October, October.AddMonths(1), October.AddMonths(2), October.AddMonths(3));
        changed.Select(p => p.ExactPrincipalDelta).Should().Equal(13_000m, 0m, 0m, -13_000m);
        changed.Select(p => p.ExactInterestDelta).Should().Equal(0m, -65m, -65m, -65m);
        diff.Periods.Single(period => period.PaymentDate == October).PrincipalDelta.Should().Be(13_000m);
    }

    [Fact]
    public async Task AReceiptCarryingObservations_Replays()
    {
        var receiptStore = new InMemoryReceipts();
        var service = Service(Restated(), receiptStore);

        var captured = await service.CaptureProjectionAsync(BondId, StructuredCashFlowScenario.Base,
            new BondCalculationContext(AsOf, KnownAt: KnownNovember1));

        captured.Should().NotBeNull();
        captured!.FactorObservations.Should().NotBeNull();
        var replay = await service.ReplayProjectionAsync(captured.ContentSha256);
        replay!.BlockedReason.Should().BeNull();
        JsonSerializer.Serialize(replay.Schedule).Should().Be(JsonSerializer.Serialize(captured.Projection.Schedule));
    }

    [Fact]
    public async Task WithoutObservations_TheReceiptOmitsTheFieldAndMatchesTheEngineWithoutAStore()
    {
        var withEmptyStore = await EvaluateAsync(Service(new FixedObservations([])), KnownNovember1);
        var withoutStore = await EvaluateAsync(Service(null), KnownNovember1);

        withEmptyStore.FactorObservations.Should().BeNull();
        withEmptyStore.ContentSha256.Should().Be(withoutStore.ContentSha256);
        JsonSerializer.Serialize(withEmptyStore).Should().NotContain("factorObservations").And.NotContain("FactorObservations");
    }

    private static Task<SecurityCashFlowCalculationReceipt> EvaluateAsync(SecurityMasterCashFlowService service, DateTimeOffset knownAt)
        => service.EvaluateProjectionAsync(Bond(), Source(), StructuredCashFlowScenario.Base, new BondCalculationContext(AsOf, KnownAt: knownAt));

    [Fact]
    public async Task PoolQuoteUsesTheRetainedCurrencyAndOnlyCorrectionsKnownAtTheCutoff()
    {
        var pool = Bond();
        var factors = Restated();
        Task<SecurityValuationResult> Quote(DateTimeOffset knownAt, string currency)
            => QuotedPriceValuationModelTests.QuoteAtPar(pool, KnownNovember1, 1_000_000m, factors, knownAt, currency);

        var original = await Quote(KnownNovember1, "USD");
        var corrected = await Quote(KnownNovember5, "USD");
        var mismatch = await Quote(KnownNovember5, "EUR");

        original.MarketValue.Should().Be(874_000m);
        corrected.ModelVersion.Should().Be("v4");
        corrected.MarketValue.Should().Be(861_000m);
        corrected.Inputs.Should().ContainSingle(input => input.Kind == "OpeningPrincipal");
        mismatch.MarketValue.Should().BeNull();
        mismatch.Blockers.Should().ContainSingle(blocker => blocker.Code == SecurityPriceCurrency.MismatchCode);
    }

    [Fact]
    public async Task RevisedPoolFactorSuppliesQuoteProjectionAndClosingDiscountedValue()
    {
        var pool = Bond();
        var factors = Restated();
        var date = KnownNovember1.AddDays(1);
        var service = Service(factors);
        var quote = await QuotedPriceValuationModelTests.QuoteAtPar(pool, date, 1_000_000m, factors, KnownNovember5);
        quote.MarketValue.Should().Be(861_000m);
        var projection = await service.GetProjectionAsync(pool, StructuredCashFlowScenario.Base,
            new BondCalculationContext(date, KnownAt: KnownNovember5, SecurityVersion: pool.Version), default);
        projection!.BlockedReason.Should().BeNull();
        projection.Schedule.Sum(row => row.PrincipalAmount).Should().Be(861_000m);
        var definition = ValuationTestSecurities.DiscountDefinition();
        var version = ValuationTestSecurities.Version(definition, October, (October, 1m), (October.AddYears(1), 1m));
        var dcf = new DiscountedCashFlowValuationModel(service,
            DiscountedCashFlowValuationModelTests.Curves(definition, version), NullLogger<DiscountedCashFlowValuationModel>.Instance);
        var value = await dcf.ValueAsync(new(pool.SecurityId, date, Quantity: 1_000_000m, KnownAt: KnownNovember5), pool, default);
        value.IsBlocked.Should().BeFalse(string.Join(", ", value.Blockers.Select(b => b.Reason)));
        (value.MarketValue - projection.Schedule.Sum(row => row.InterestAmount)).Should().BeApproximately(861_000m, 0.01m);
    }

    [Fact]
    public async Task FixedToFloatingCannotProjectALevelCouponBeyondAnUnknownReset()
    {
        var bond = Bond() with
        {
            AssetClass = "Bond",
            AssetSpecificTerms = JsonSerializer.SerializeToElement(new
            {
                termsFormat = "flat",
                subclass = "FixedToFloat",
                couponType = "Fixed",
                couponRate = 0.065m,
                issueDate = "2026-01-01",
                maturity = "2030-01-01",
                par = 100m,
                paymentFrequency = "SemiAnnual",
                dayCount = "30/360",
                assetClassTermsVersion = 2,
                scheduleConventions = new { couponRateUnit = "Fraction", accrualAdjusted = false }
            })
        };
        var projection = await Service(null).GetProjectionAsync(bond, StructuredCashFlowScenario.Base,
            new BondCalculationContext(AsOf, SecurityVersion: bond.Version), default);
        projection!.Blocker!.Code.Should().Be("BondResetTermsRequired");
        projection.Schedule.Should().BeEmpty();
    }

    [Fact]
    public async Task DeclaredPoolWithDatedPaydownsRefusesInsteadOfInventingABullet()
    {
        var pool = Bond();
        var terms = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(pool.AssetSpecificTerms)!;
        terms["assetClassTermsVersion"] = JsonSerializer.SerializeToElement(7);
        terms["maturity"] = terms["maturityDate"];
        terms["dayCount"] = terms["dayCountConvention"];
        terms["originalFace"] = terms["par"];
        terms["couponOrIndex"] = JsonSerializer.SerializeToElement("6");
        terms["scheduleConventions"] = JsonSerializer.SerializeToElement(new { accrualAdjusted = false, couponRateUnit = "Percent" });
        pool = pool with { AssetSpecificTerms = JsonSerializer.SerializeToElement(terms) };
        var projection = await Service(null).GetProjectionAsync(pool, StructuredCashFlowScenario.Base,
            new BondCalculationContext(AsOf, SecurityVersion: pool.Version), default);
        projection!.BlockedReason.Should().Contain("paydowns");
        projection.Schedule.Should().BeEmpty();
    }
}
