using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.CashFlow;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Microsoft.Extensions.Time.Testing;
using static Meridian.Tests.SecurityMaster.PrincipalFactorScenario;

namespace Meridian.Tests.SecurityMaster;

public sealed class SecurityPrincipalFactorConsistencyDeclaredBondTests
{
    private const StructuredCashFlowScenario Base = StructuredCashFlowScenario.Base;

    [Theory]
    [InlineData(6, 1_000_000, 50_000, 89_000)]
    [InlineData(9, 1_000_000, 50_000, 89_000)]
    [InlineData(10, 950_000, 0, 89_000)]
    [InlineData(11, 861_000, 0, 0)]
    [InlineData(12, 861_000, 0, 0)]
    public async Task DeclaredBond_OnlyFiltersPaymentsAfterReconcilingFromIssue(
        int month, int total, int september, int october)
    {
        var date = AsOf.AddMonths(month - 6);
        var receipts = new InMemoryReceipts();
        var bond = DeclaredBond(89_000);
        var service = Service(Restated(), receipts, new FakeTimeProvider(KnownNovember5),
            updated: KnownNovember1.AddDays(-1), pool: bond);
        var live = await service.GetProjectionAsOfAsync(BondId, Base, date);
        var captured = await service.CaptureProjectionAsync(BondId, Base, new(date, KnownAt: KnownNovember5));
        var replayed = await Service(null, receipts).ReplayProjectionAsync(captured!.ContentSha256);

        foreach (var result in new[] { live!, captured.Projection, replayed! })
        {
            result.BlockedReason.Should().BeNull();
            result.AsOf.Should().Be(date);
            result.Schedule.Should().OnlyContain(row => row.PeriodDate >= date);
            result.Schedule.Sum(row => row.PrincipalAmount).Should().Be(total);
            var septemberRow = result.Schedule.SingleOrDefault(row => row.PeriodDate == KnownNovember1.AddMonths(-2));
            var octoberRow = result.Schedule.SingleOrDefault(row => row.PeriodDate == KnownNovember1.AddMonths(-1));
            (septemberRow?.PrincipalAmount ?? 0m).Should().Be(september);
            (octoberRow?.PrincipalAmount ?? 0m).Should().Be(october);
            if (october != 0)
                octoberRow!.InterestAmount.Should().Be(4_750m);
            result.Schedule.Where(row => row.PeriodDate >= KnownNovember1)
                .Should().OnlyContain(row => row.InterestAmount == 4_305m);
            result.Schedule.Last().PrincipalAmount.Should().Be(861_000m);
        }
        captured.ModelVersion.Should().Be(SecurityMasterCashFlowService.DeclaredFactorContextCalculationVersion);
        captured.Projection.InputManifest!.Single(input => input.Kind == "CalculationModel").Key.Should().Be(captured.ModelVersion);
    }

    [Theory]
    [InlineData(null, 6)]
    [InlineData(0, 6)]
    [InlineData(76_000, 6)]
    [InlineData(null, 12)]
    [InlineData(76_000, 12)]
    public async Task DeclaredBond_RefusesUnexplainedBalanceEvenAfterThatCouponHasBeenFiltered(
        int? principal, int month)
    {
        var date = AsOf.AddMonths(month - 6);
        var bond = DeclaredBond(principal);
        var service = Service(Restated(), clock: new FakeTimeProvider(KnownNovember5),
            updated: KnownNovember1.AddDays(-1), pool: bond);
        var live = await service.GetProjectionAsOfAsync(BondId, Base, date);
        var captured = await service.CaptureProjectionAsync(BondId, Base, new(date, KnownAt: KnownNovember5));
        foreach (var result in new[] { live!, captured!.Projection })
        {
            result.Schedule.Should().BeEmpty("a declared bond must explain each factor change with dated principal");
            result.BlockedReason.Should().Contain("factor");
            StructuredCashFlowLedgerGate.IsPostable(result).Should().BeFalse();
        }
    }

    [Theory]
    [InlineData(950_000, false)]
    [InlineData(1_000_000, true)]
    public async Task DeclaredPayoff_CannotHideAnExcessInstallmentByCappingIt(int amount, bool excess)
    {
        var payoff = (await Restated().ListAsync(BondId)).Last() with { Factor = 0m };
        var service = Service(new FixedObservations([payoff]), clock: new FakeTimeProvider(KnownNovember5),
            updated: KnownNovember1.AddDays(-1), pool: DeclaredBond(amount));
        var live = await service.GetProjectionAsOfAsync(BondId, Base, AsOf);
        var captured = await service.CaptureProjectionAsync(BondId, Base, new(AsOf, KnownAt: KnownNovember5));
        foreach (var result in new[] { live!, captured!.Projection })
        {
            if (excess)
            {
                result.BlockedReason.Should().Contain("exceed");
                result.Schedule.Should().BeEmpty();
                continue;
            }
            result.BlockedReason.Should().BeNull();
            result.Schedule.Sum(row => row.PrincipalAmount).Should().Be(1_000_000m);
            result.Schedule.Single(row => row.PeriodDate == KnownNovember1.AddMonths(-1)).PrincipalAmount.Should().Be(950_000m);
            result.Schedule.Where(row => row.PeriodDate >= KnownNovember1).Sum(row => row.InterestAmount).Should().Be(0m);
        }
    }

    [Theory]
    [InlineData(true, "issue date")]
    [InlineData(false, "scalar")]
    public async Task DeclaredBond_RefusesAmbiguousOpeningOrContradictoryScalar(bool issueDay, string reason)
    {
        var bond = DeclaredBond(89_000);
        var terms = bond.AssetSpecificTerms.Deserialize<Dictionary<string, JsonElement>>()!;
        if (issueDay)
        {
            var issue = new DateOnly(2026, 1, 1);
            terms["factorScheduleEntries"] = JsonSerializer.SerializeToElement(new[] { new StructuredFactorScheduleEntry(issue, 0.95m) });
            terms["principalSchedule"] = JsonSerializer.SerializeToElement(new[]
            {
                new StructuredPrincipalScheduleEntry(issue, 50_000m), new(October, 89_000m)
            });
        }
        else
        {
            terms["currentFactor"] = JsonSerializer.SerializeToElement(0.874m);
            terms["factorDate"] = JsonSerializer.SerializeToElement(October);
        }
        bond = bond with { AssetSpecificTerms = JsonSerializer.SerializeToElement(terms) };
        var service = Service(Restated(), clock: new FakeTimeProvider(KnownNovember5), pool: bond);

        var result = await service.GetProjectionAsOfAsync(BondId, Base, AsOf);
        result!.BlockedReason.Should().Contain(reason);
        result.Schedule.Should().BeEmpty();
    }

    [Theory]
    [InlineData(1000, false)]
    [InlineData(900, true)]
    public async Task DeclaredBullet_DatedScalarMustReconcileEvenAfterAnEarlierScheduledFactor(int thousandths, bool blocked)
    {
        var bond = DeclaredBond(null);
        var terms = bond.AssetSpecificTerms.Deserialize<Dictionary<string, JsonElement>>()!;
        terms["factorScheduleEntries"] = JsonSerializer.SerializeToElement(new[]
        {
            new StructuredFactorScheduleEntry(new DateOnly(2026, 1, 1), 1m)
        });
        terms["currentFactor"] = JsonSerializer.SerializeToElement(thousandths / 1_000m);
        terms["factorDate"] = JsonSerializer.SerializeToElement(October);
        bond = bond with { AssetSpecificTerms = JsonSerializer.SerializeToElement(terms) };
        var service = Service(null, clock: new FakeTimeProvider(KnownNovember5), pool: bond);

        var result = await service.GetProjectionAsOfAsync(BondId, Base, AsOf);
        if (blocked)
        {
            result!.BlockedReason.Should().Contain("factor");
            result.Schedule.Should().BeEmpty();
            return;
        }
        result!.BlockedReason.Should().BeNull();
        result.Schedule.Last().PrincipalAmount.Should().Be(1_000_000m);
    }

    [Fact]
    public async Task DeclaredBond_V8ReplaysItsRetainedBulletButANewCaptureRefusesIt()
    {
        // Captured with the pre-v11 kernel. The reported .861 factor did not have dated payments.
        var path = Path.Combine(AppContext.BaseDirectory, "fixtures", "security-master", "factor-receipts", "declared-bond-v8.json");
        var historical = JsonSerializer.Deserialize(await File.ReadAllTextAsync(path),
            SecurityCashFlowReceiptJsonContext.Default.SecurityCashFlowCalculationReceipt)!;
        var receipts = new InMemoryReceipts();
        await receipts.RetainAsync(historical);
        var service = Service(Restated(), receipts, new FakeTimeProvider(KnownNovember5), pool: historical.Security);

        var replay = await service.ReplayProjectionAsync(historical.ContentSha256);
        replay!.BlockedReason.Should().BeNull();
        replay.ScheduleEvidence.Should().NotBeNull();
        replay.Schedule.Sum(row => row.PrincipalAmount).Should().Be(1_000_000m);
        replay.Schedule.Last().PrincipalAmount.Should().Be(1_000_000m);
        var current = await service.CaptureProjectionAsync(BondId, Base, historical.Context);
        current!.ContentSha256.Should().NotBe(historical.ContentSha256);
        current.Projection.Schedule.Should().BeEmpty();
        current.Projection.BlockedReason.Should().Contain("factor");
        receipts.Count.Should().Be(2);
    }

    private static SecurityDetailDto DeclaredBond(int? principal)
    {
        var terms = JsonSerializer.SerializeToElement(new
        {
            termsFormat = SecurityTermsFormats.Flat,
            assetClassTermsVersion = 2,
            issueDate = "2026-01-01",
            maturity = "2027-01-01",
            par = 1_000_000m,
            couponType = "Fixed",
            couponRate = 6m,
            paymentFrequency = "Monthly",
            dayCount = "30/360",
            scheduleConventions = new { accrualAdjusted = false, couponRateUnit = "Percent" },
            factorScheduleEntries = Bond().AssetSpecificTerms.GetProperty("factorScheduleEntries")
        }).Deserialize<Dictionary<string, JsonElement>>()!;
        if (principal is { } payment)
            terms["principalSchedule"] = JsonSerializer.SerializeToElement(payment == 0
                ? Array.Empty<StructuredPrincipalScheduleEntry>()
                : [new(October.AddMonths(-1), 50_000m), new(October, payment)]);
        return Bond() with { AssetClass = "Bond", AssetSpecificTerms = JsonSerializer.SerializeToElement(terms) };
    }
}
