using FluentAssertions;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Services;
using Meridian.Tests.AssetOperations;
using Microsoft.Extensions.Time.Testing;
using static Meridian.Tests.SecurityMaster.PrincipalFactorScenario;

namespace Meridian.Tests.SecurityMaster;

public sealed class SecurityPrincipalFactorConsistencyAccountingTests
{
    [Theory]
    [InlineData(1, 874, 76_000, 4_370, "GAAP")]
    [InlineData(5, 861, 89_000, 4_305, "GAAP")]
    [InlineData(1, 874, 76_000, 4_370, "Tax")]
    [InlineData(5, 861, 89_000, 4_305, "Tax")]
    public async Task IndependentlyEvidencedPayment_TiesToOriginalFaceAcrossPositionsAndLots(
        int day, int thousandths, int principal, int interest, string basis)
    {
        var cutoff = KnownNovember1.AddDays(day - 1);
        var projection = await Service(Restated(), clock: new FakeTimeProvider(cutoff), updated: KnownNovember1.AddDays(-1))
            .GetProjectionAsOfAsync(BondId, StructuredCashFlowScenario.Base, AsOf);

        // Two alternative accounting inputs, each independently evidenced. No calculation
        // receipt or restatement case serves as a payment instruction.
        var factor = thousandths / 1_000m;
        var terms = new SecurityFixedIncomeTerms(6m, "Fixed", "30/360", 12, new DateOnly(2026, 1, 1),
            MaturityDate: new DateOnly(2027, 1, 1), CurrentFactor: factor, OriginalFace: 1_000_000m,
            CurrentFace: 1_000_000m * factor, RequiresFactorSchedule: true)
        { CouponRateUnit = RateUnit.Percent };
        var security = new SecurityMasterAccountingSecurity(BondId, "POOL", "MortgageBackedSecurity", "USD",
            terms, new SecurityAccountingRule("AvailableForSale", basis));
        var evidence = $"evidence://trustee/october/{thousandths}";
        var payment = new SecurityFactorObservation(BondId, October, 0.95m, factor, "trustee", evidence,
            Sha256Digest.ComputeUtf8(evidence));
        var first = Guid.Parse("af088cd4-1da4-42b3-8717-a30100740001");
        var second = Guid.Parse("af088cd4-1da4-42b3-8717-a30100740002");
        SecurityMasterAccountingPosition Position(Guid id, decimal par)
            => new("POOL", BondId, id.ToString("D"), par * factor, PositionId: id) { OriginalFaceAmount = par };
        var request = new SecurityMasterAccountingEventRequest("pool-close", October, October.AddMonths(1),
            [security], [Position(first, 800_000m), Position(second, 200_000m)], [payment]);
        var accounting = new SecurityMasterAccountingEventService();
        var result = accounting.Generate(request);
        var events = result.ExpectedEvents.Where(item => item.EventKind == ExpectedAccountingEventKindDto.RecognizePrincipalPaydown)
            .OrderBy(item => item.AccountId, StringComparer.Ordinal).ToArray();

        events.Select(item => item.PrincipalAmount).Should().Equal(principal * 0.8m, principal * 0.2m);
        events.Should().OnlyContain(item => item.EventDate == October && item.EvidenceLinks.Contains(evidence));
        events.Select(item => item.EconomicEvent!.BookPositionId).Should().Equal(first, second);
        var repeated = accounting.Generate(request);
        repeated.ExpectedEvents.Select(item => item.IdempotencyKey).Should().Equal(result.ExpectedEvents.Select(item => item.IdempotencyKey));
        result.AccrualCalculations.Sum(row => row.AccruedAmount).Should().Be(interest);
        projection!.Schedule.Single(row => row.PeriodDate == KnownNovember1.AddMonths(-1)).PrincipalAmount
            .Should().Be(events.Sum(item => item.PrincipalAmount));
        projection.Schedule.Single(row => row.PeriodDate == KnownNovember1).InterestAmount.Should().Be(interest);

        // Different retained carrying bases must leave the same principal entitlement in each book.
        var (book, price) = basis == "GAAP"
            ? (Guid.Parse("c4f5f3d5-15bc-4efe-adab-1a4700060001"), 100m)
            : (Guid.Parse("c4f5f3d5-15bc-4efe-adab-1a4700060002"), 101.5m);
        OpenLotDto Lot(Guid position, decimal par, string id) => FactorPaydownTestData.PremiumLot(BondId, position, book,
            pricePercentOfPar: price, originalFace: par * 0.95m, bookedFactor: 0.95m, lotId: id, acquired: October.AddDays(-5));
        var a = OpenLotFactorPaydown.Allocate([Lot(first, 500_000m, "A"), Lot(first, 300_000m, "B")],
            0.95m, factor, events[0].PrincipalAmount, "USD");
        var b = OpenLotFactorPaydown.Allocate([Lot(second, 200_000m, "C")], 0.95m, factor, events[1].PrincipalAmount, "USD");
        var allocated = a.Concat(b).ToArray();
        allocated.Select(lot => lot.Principal).Should().Equal(principal * 0.5m, principal * 0.3m, principal * 0.2m);
        allocated.Sum(lot => lot.FunctionalBasisAfter).Should().Be(1_000_000m * factor * price / 100m);
    }

    [Fact]
    public void AlreadyPaidLot_RejectsASecondFullPaydownFromThePreCorrectionBalance()
    {
        var paid = FactorPaydownTestData.PremiumLot(BondId, pricePercentOfPar: 100m, acquired: October.AddDays(-5))
            with
        { CurrentFactor = 0.874m, OpenTransactionCostBasis = 874_000m, OpenFunctionalCostBasis = 874_000m };
        var duplicate = () => OpenLotFactorPaydown.Allocate([paid], 0.95m, 0.861m, 89_000m, "USD");

        duplicate.Should().Throw<ArgumentException>().WithMessage("*prior factor*");
        paid.CurrentFactor.Should().Be(0.874m);
    }
}
