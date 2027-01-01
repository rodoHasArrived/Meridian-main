using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.CashFlow;
using Meridian.Application.SecurityMaster.Valuation;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using static Meridian.Tests.SecurityMaster.PrincipalFactorScenario;

namespace Meridian.Tests.SecurityMaster;

public sealed class SecurityPrincipalFactorConsistencyReconciliationTests
{
    private const StructuredCashFlowScenario Base = StructuredCashFlowScenario.Base;
    private static readonly DateOnly Issue = new(2026, 1, 1);
    private static readonly DateOnly Maturity = Issue.AddYears(1);
    private static readonly DateTimeOffset October15 = KnownNovember1.AddDays(-17);

    [Theory]
    [InlineData("factorDate", 0)]
    [InlineData("currentFactorDate", -1)]
    public async Task DatedZeroScalarCannotEraseTheRedemptionDueToday(string field, int days)
    {
        var bond = WithTerms(DeclaredBond(), ("factorScheduleEntries", null), ("currentFactor", 0m),
            (field, Maturity.AddDays(days)));
        var result = await ProjectAndReplay(bond, KnownNovember1.AddMonths(2));
        if (days < 0)
        {
            result.BlockedReason.Should().Contain("factor");
            result.Schedule.Should().BeEmpty();
            return;
        }

        result.BlockedReason.Should().BeNull();
        var redemption = result.Schedule.Should().ContainSingle().Which;
        redemption.PrincipalAmount.Should().Be(1_000_000m);
        redemption.InterestAmount.Should().Be(5_000m);
        redemption.Factor.Should().Be(0m);
    }

    [Fact]
    public async Task BulletAccruesEachCouponOnExactFaceBeforeCashRounding()
    {
        var bond = WithTerms(DeclaredBond(), ("par", 100m),
            ("scheduleConventions", new { accrualAdjusted = false, couponRateUnit = "Percent", couponCashBasis = "Level" }),
            ("factorScheduleEntries", new[] { new StructuredFactorScheduleEntry(Issue, 0.9898996m) }));
        var result = await ProjectAndReplay(bond, AsOf);
        result.BlockedReason.Should().BeNull();
        // 98.98996 × 6% / 12 = 0.4949498. Rounding to 98.99 first would pay 0.4950.
        result.Schedule.Should().NotBeEmpty().And.OnlyContain(row => row.InterestAmount == 0.4949m);
        result.Schedule.Sum(row => row.PrincipalAmount).Should().Be(98.99m);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FinalZeroIncludesImplicitRedemptionOnceAfterTheLastCoupon(bool installment, bool explicitRedemption)
    {
        var factors = new List<StructuredFactorScheduleEntry> { new(Issue, 1m) };
        var payments = new List<StructuredPrincipalScheduleEntry>();
        if (installment)
        {
            factors.Add(new(October, 0.95m));
            payments.Add(new(October, 50_000m));
        }
        factors.Add(new(Maturity, 0m));
        var remaining = installment ? 950_000m : 1_000_000m;
        if (explicitRedemption)
            payments.Add(new(Maturity, remaining));
        var bond = WithTerms(DeclaredBond(), ("factorScheduleEntries", factors),
            ("principalSchedule", payments.Count == 0 ? null : payments));
        foreach (var date in new[] { AsOf, KnownNovember1.AddMonths(2) })
        {
            var result = await ProjectAndReplay(bond, date);
            result.BlockedReason.Should().BeNull();
            result.Schedule.Sum(row => row.PrincipalAmount).Should().Be(date == AsOf ? 1_000_000m : remaining);
            var last = result.Schedule.Should().ContainSingle(row => row.PeriodDate == KnownNovember1.AddMonths(2)).Which;
            last.PrincipalAmount.Should().Be(remaining);
            last.InterestAmount.Should().Be(remaining * 0.005m);
            last.Factor.Should().Be(0m);
        }
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0, 500)]
    public async Task ImplicitRedemptionCannotExplainAnEarlyPayoffOrAResidualAtMaturity(int days, int thousandths)
    {
        var bond = WithTerms(DeclaredBond(), ("factorScheduleEntries", new[]
        {
            new StructuredFactorScheduleEntry(Issue, 1m), new(Maturity.AddDays(days), thousandths / 1_000m)
        }));
        var result = await ProjectAndReplay(bond, AsOf);
        result.BlockedReason.Should().Contain("factor");
        result.Schedule.Should().BeEmpty();
    }

    [Theory]
    [InlineData(900, false)]
    [InlineData(950, false)]
    [InlineData(900, true)]
    [InlineData(950, true)]
    public async Task UndatedCurrentBalanceCannotBecomeIssueFaceAndPaySeptemberTwice(int thousandths, bool published)
    {
        var point = new StructuredFactorScheduleEntry(October.AddMonths(1), thousandths / 1_000m);
        var bond = Undated(published ? null : point);
        var observed = (await Restated().ListAsync(BondId)).Last() with { EffectiveDate = point.AsOfDate, Factor = point.Factor };
        var observations = published ? new FixedObservations([observed]) : null;
        var quote = await QuotedPriceValuationModelTests.QuoteAtPar(bond, October15, 1_000_000m, observations, KnownNovember5);
        quote.MarketValue.Should().Be(950_000m);
        var result = await ProjectAndReplay(bond, October15, observations);

        var curve = ValuationTestSecurities.DiscountDefinition();
        var version = ValuationTestSecurities.Version(curve, October, (October, 1m), (October.AddYears(1), 1m));
        var dcf = new DiscountedCashFlowValuationModel(Calculator(bond, observations),
            DiscountedCashFlowValuationModelTests.Curves(curve, version), NullLogger<DiscountedCashFlowValuationModel>.Instance);
        var price = await dcf.ValueAsync(new(BondId, October15, Quantity: 1_000_000m, KnownAt: KnownNovember5), bond, default);
        if (thousandths == 900)
        {
            result.BlockedReason.Should().Contain("factor");
            result.Schedule.Should().BeEmpty();
            price.Blockers.Should().ContainSingle(blocker => blocker.Code == "ProjectionBlocked");
            price.PresentValue.Should().BeNull();
            return;
        }

        result.BlockedReason.Should().BeNull();
        result.Schedule.Sum(row => row.PrincipalAmount).Should().Be(950_000m);
        result.Schedule.Select(row => row.InterestAmount).Should().Equal(4_750m, 4_750m, 4_750m);
        price.PresentValue.Should().Be(964_250m);
    }

    [Fact]
    public async Task UndatedScalarNeedsAnExplanationWhenNoDatedOpeningExists()
    {
        var bond = WithTerms(Undated(new(October.AddMonths(1), 0.95m)), ("currentFactor", 0.80m));
        var result = await ProjectAndReplay(bond, October15);
        result.BlockedReason.Should().Contain("undated");
        result.Schedule.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task HighPrecisionPayoffReconcilesRoundedBalancesBeforeFiltering(bool roundsUp, bool dated)
    {
        var amounts = roundsUp ? new[] { 33.33335m, 33.33335m, 33.33330m } : [25.00004m, 25.00004m, 49.99992m];
        var bond = SmallBond(amounts, dated);
        var result = await ProjectAndReplay(bond, AsOf);
        result.BlockedReason.Should().BeNull();
        result.Schedule.Sum(row => row.PrincipalAmount).Should().Be(100m);
        result.Schedule.Where(row => row.PrincipalAmount != 0m).Select(row => row.PrincipalAmount).Should()
            .Equal(roundsUp ? new[] { 33.3333m, 33.3334m, 33.3333m } : [25m, 25.0001m, 49.9999m]);
        var onFirst = await ProjectAndReplay(bond, AsOf.AddMonths(1));
        var afterFirst = await ProjectAndReplay(bond, AsOf.AddMonths(1).AddDays(1));
        onFirst.Schedule.Sum(row => row.PrincipalAmount).Should().Be(100m);
        afterFirst.Schedule.Sum(row => row.PrincipalAmount).Should().Be(roundsUp ? 66.6667m : 75m);
        afterFirst.Schedule.Should().Equal(onFirst.Schedule.Skip(1));

        var after = await ProjectAndReplay(bond, October15);
        after.BlockedReason.Should().BeNull();
        after.Schedule.Should().NotBeEmpty().And.OnlyContain(row =>
            row.Factor == 0m && row.PrincipalAmount == 0m && row.InterestAmount == 0m);
    }

    [Fact]
    public async Task SubTickExcessCannotBeHiddenByFourPlaceCashRounding()
    {
        var result = await ProjectAndReplay(SmallBond([25m, 25m, 50.00001m], true), AsOf);
        result.BlockedReason.Should().Contain("exceed");
        result.Schedule.Should().BeEmpty();
    }

    [Fact]
    public async Task V11RetainsTheOriginalUndatedCalculationWhileNewCapturesRefuseIt()
    {
        // Immutable operands and digest from the pre-fix v11 writer (affc96e9).
        const string model = "bond-cash-flow-context-v11";
        var factor = new StructuredFactorScheduleEntry(October.AddMonths(1), 0.90m);
        var bond = Undated(factor);
        var source = Source() with { LastUpdatedUtc = KnownNovember1.AddDays(-1) };
        var terms = new StructuredCashFlowTerms(Maturity, Issue, 1_000_000m, 0.95m, 6m, "Monthly", "30/360", [factor],
            PrincipalSchedule: [new(October.AddMonths(-1), 50_000m)]);
        var projection = new StructuredCashFlowProjectionDto(BondId, source.SourceKind, Base, October15,
            [
                new(KnownNovember1, 0m, 4_500.0000m, 0.90m) { RowVersion = 2 },
                new(KnownNovember1.AddMonths(1), 0m, 4_500.0000m, 0.90m) { RowVersion = 2 },
                new(KnownNovember1.AddMonths(2), 900_000.00m, 4_500.0000m, 0.00m) { RowVersion = 2 }
            ], StructuredCashFlowStaleness.Fresh, source.LastUpdatedUtc, [factor], terms)
        {
            ScheduleEvidence = new("contractual-schedule-kernel-v1", "security-master-declared-schedule-v1", [], []),
            InputManifest =
            [
                new("SecurityTerms", "1", 1, "68ea5147ca96d915d08ba4a8183685a350c5e1a40e5255e939b9d0b9a575770c", BondId),
                new("CashFlowSource", "CalculatedBullet", ContentSha256: "3d7f6484bd0d69dea536d24ab9ec341aefb0447ea79b7844bb98e0704f677d24", RecordedAt: source.LastUpdatedUtc),
                new("CalculationModel", model),
                new("ContractualEconomics", "bond-contractual-economics-v1"),
                new("ScheduleKernel", "contractual-schedule-kernel-v1"),
                new("ScheduleMapping", "security-master-declared-schedule-v1")
            ]
        };
        var historical = new SecurityCashFlowCalculationReceipt(model, bond, source, Base,
            new(October15, KnownAt: KnownNovember5, SecurityVersion: 1), [], projection,
            "14794fcb986a4af557d81c9388b6a31f1a8e37ad17fc5a21c617cc7cb9bac58f");
        var receipts = new InMemoryReceipts();
        await receipts.RetainAsync(historical);
        var service = Calculator(bond, null, receipts);
        var replay = await service.ReplayProjectionAsync(historical.ContentSha256);
        replay!.BlockedReason.Should().BeNull();
        JsonSerializer.Serialize(replay).Should().Be(JsonSerializer.Serialize(projection));
        var fresh = await service.CaptureProjectionAsync(BondId, Base, historical.Context);
        fresh!.ModelVersion.Should().Be(SecurityMasterCashFlowService.ReconciledPrincipalContextCalculationVersion);
        fresh.ContentSha256.Should().NotBe(historical.ContentSha256);
        fresh.Projection.BlockedReason.Should().Contain("factor");
        receipts.Count.Should().Be(2);
        await receipts.RetainAsync(fresh with { Scenario = (StructuredCashFlowScenario)42 });
        var tampered = await service.ReplayProjectionAsync(fresh.ContentSha256);
        tampered!.BlockedReason.Should().Contain("digest");
        tampered.Schedule.Should().BeEmpty();
    }

    private static SecurityDetailDto Undated(StructuredFactorScheduleEntry? point) =>
        WithTerms(DeclaredBond(), ("factorScheduleEntries", point is null ? null : new[] { point }),
            ("currentFactor", 0.95m), ("principalSchedule", new[] { new StructuredPrincipalScheduleEntry(October.AddMonths(-1), 50_000m) }));

    private static SecurityDetailDto SmallBond(decimal[] amounts, bool dated) =>
        WithTerms(DeclaredBond(), ("par", 100m),
            ("factorScheduleEntries", dated ? new[] { new StructuredFactorScheduleEntry(Issue, 1m) } : null),
            ("principalSchedule", amounts.Select((amount, index) => new StructuredPrincipalScheduleEntry(Issue.AddMonths(6 + index), amount))));

    private static SecurityMasterCashFlowService Calculator(SecurityDetailDto bond, ISecurityFactorObservationStore? store,
        InMemoryReceipts? receipts = null) =>
        Service(store, receipts, new FakeTimeProvider(KnownNovember5), updated: KnownNovember1.AddDays(-1), pool: bond);

    private static async Task<StructuredCashFlowProjectionDto> ProjectAndReplay(SecurityDetailDto bond,
        DateTimeOffset date, ISecurityFactorObservationStore? store = null)
    {
        var receipts = new InMemoryReceipts();
        var service = Calculator(bond, store, receipts);
        var live = await service.GetProjectionAsOfAsync(BondId, Base, date);
        var captured = await service.CaptureProjectionAsync(BondId, Base, new(date, KnownAt: KnownNovember5));
        var replay = await Service(null, receipts).ReplayProjectionAsync(captured!.ContentSha256);
        live!.BlockedReason.Should().Be(captured.Projection.BlockedReason);
        live.Schedule.Should().Equal(captured.Projection.Schedule);
        JsonSerializer.Serialize(replay).Should().Be(JsonSerializer.Serialize(captured.Projection));
        return live;
    }
}
