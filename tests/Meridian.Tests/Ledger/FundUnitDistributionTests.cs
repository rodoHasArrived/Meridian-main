using FluentAssertions;
using Meridian.Ledger;
using Xunit;

namespace Meridian.Tests.Ledger;

/// <summary>
/// Record-date distribution allocation over a dealt unit register. Expected figures are worked by
/// hand from the fixture (declared amount × units ÷ units outstanding, then largest remainder),
/// never by calling the calculator under test.
/// </summary>
public sealed class FundUnitDistributionTests
{
    private static readonly DateOnly RecordDate = new(2026, 12, 15);
    private static readonly DateOnly PaymentDate = new(2026, 12, 22);

    [Fact]
    public void SixtyFortyHolders_SplitTheDeclaredAmountByUnitsAndLowerNavPerUnitByTheSameAmount()
    {
        // 60,000 and 40,000 units hold 60% and 40%; 10,000 declared splits 6,000 / 4,000.
        // Net assets 1,000,000 over 100,000 units = 10.00 before, 990,000 / 100,000 = 9.90 after.
        var result = FundUnitDistributionCalculator.Allocate(Request(10_000m,
            [Sub("m1", "investor-a", new(2026, 1, 2), 600_000m, 10m, 60_000m),
             Sub("m2", "investor-b", new(2026, 1, 2), 400_000m, 10m, 40_000m)],
            netAssets: 1_000_000m));

        result.Status.Should().Be(FundUnitDistributionStatus.Allocated);
        result.EligibleUnits.Should().Be(100_000m);
        result.DistributionPerUnit.Should().Be(0.1m);
        result.Lines.Select(line => (line.InvestorId, line.Amount)).Should().Equal(("investor-a", 6_000m), ("investor-b", 4_000m));
        result.Lines.Select(line => line.Ownership).Should().Equal(0.6m, 0.4m);
        result.AllocatedTotal.Should().Be(10_000m);
        result.NavPerUnitBefore.Should().Be(10m);
        result.NetAssetsAfter.Should().Be(990_000m);
        result.NavPerUnitAfter.Should().Be(9.9m, "the unit price gives up exactly what each unit receives in cash");
        result.Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void EqualHolders_LeaveTheIndivisibleCentWithOneNamedHolder()
    {
        // 100.00 over three equal holders is 33.333…; the truncated 33.33 × 3 = 99.99 leaves one cent.
        // Equal remainders go to the ordinal-smallest investor, so investor-a receives 33.34.
        var movements = new[]
        {
            Sub("m1", "investor-c", new(2026, 1, 2), 10m, 10m, 1m),
            Sub("m2", "investor-a", new(2026, 1, 2), 10m, 10m, 1m),
            Sub("m3", "investor-b", new(2026, 1, 2), 10m, 10m, 1m),
        };

        var result = FundUnitDistributionCalculator.Allocate(Request(100m, movements));

        result.Lines.Select(line => (line.InvestorId, line.Amount, line.ResidualUnits))
            .Should().Equal(("investor-a", 33.34m, 1), ("investor-b", 33.33m, 0), ("investor-c", 33.33m, 0));
        result.AllocatedTotal.Should().Be(100m);
        result.ResidualUnitsDistributed.Should().Be(1);

        var cent = FundUnitDistributionCalculator.Allocate(Request(0.01m, movements) with { DistributionId = "dist-cent" });
        cent.Lines.Sum(line => line.Amount).Should().Be(0.01m, "a cent too small to share still goes to exactly one holder");
        cent.Lines.Single(line => line.Amount != 0m).InvestorId.Should().Be("investor-a");
    }

    [Fact]
    public void Eligibility_IsTheRegisterAtTheRecordDateClose()
    {
        // investor-a 30,000 units from inception; investor-b subscribes 10,000 units ON the record date
        // and is a holder of record; investor-c subscribes the day after and is not; investor-a redeems
        // everything before payment and keeps the entitlement. 4,000 over 40,000 units = 0.10 per unit.
        var result = FundUnitDistributionCalculator.Allocate(Request(4_000m,
            [Sub("m1", "investor-a", new(2026, 1, 2), 300_000m, 10m, 30_000m),
             Sub("m2", "investor-b", RecordDate, 110_000m, 11m, 10_000m),
             Sub("m3", "investor-c", RecordDate.AddDays(1), 110_000m, 11m, 10_000m),
             Red("m4", "investor-a", RecordDate.AddDays(2), 30_000m, 11m, 330_000m)]));

        result.EligibleUnits.Should().Be(40_000m);
        result.Lines.Select(line => line.InvestorId).Should().Equal("investor-a", "investor-b");
        result.Lines.Single(line => line.InvestorId == "investor-a").Amount.Should().Be(3_000m);
        result.Lines.Single(line => line.InvestorId == "investor-a").UnitsAtPaymentDate.Should().Be(0m,
            "a redemption after the record date does not cancel the entitlement");
        result.Lines.Single(line => line.InvestorId == "investor-b").Amount.Should().Be(1_000m);
    }

    [Fact]
    public void AlreadyDeclaredDistribution_IsBlockedWithoutASecondPayable()
    {
        var result = FundUnitDistributionCalculator.Allocate(Request(1_000m,
            [Sub("m1", "investor-a", new(2026, 1, 2), 100_000m, 10m, 10_000m)]) with
        { PreviouslyDeclaredDistributionIds = [" dist-1 "] });

        result.Status.Should().Be(FundUnitDistributionStatus.Blocked);
        result.Lines.Should().BeEmpty();
        result.AllocatedTotal.Should().BeNull();
        result.Diagnostics.Select(item => item.Code).Should().Equal("fund.distribution.already-declared");
    }

    [Fact]
    public void NoHoldersOfRecord_AndDeclarationAboveNetAssets_AreBlocked()
    {
        var empty = FundUnitDistributionCalculator.Allocate(Request(1_000m,
            [Sub("m1", "investor-a", RecordDate.AddDays(1), 100_000m, 10m, 10_000m)]));
        empty.Status.Should().Be(FundUnitDistributionStatus.Blocked);
        empty.Diagnostics.Select(item => item.Code).Should().Contain("fund.distribution.no-holders-of-record");

        var excessive = FundUnitDistributionCalculator.Allocate(Request(150_000m,
            [Sub("m1", "investor-a", new(2026, 1, 2), 100_000m, 10m, 10_000m)], netAssets: 100_000m));
        excessive.Status.Should().Be(FundUnitDistributionStatus.Blocked);
        excessive.Diagnostics.Select(item => item.Code).Should().Equal("fund.distribution.exceeds-net-assets");
        excessive.NavPerUnitAfter.Should().BeNull();
    }

    [Fact]
    public void UnknownNetAssets_AllocateButDoNotStateANavEffect()
    {
        var result = FundUnitDistributionCalculator.Allocate(Request(1_000m,
            [Sub("m1", "investor-a", new(2026, 1, 2), 100_000m, 10m, 10_000m)]));

        result.Status.Should().Be(FundUnitDistributionStatus.Allocated);
        result.NetAssetsBefore.Should().BeNull("unknown is not zero");
        result.NavPerUnitBefore.Should().BeNull();
        result.NavPerUnitAfter.Should().BeNull();
        result.Diagnostics.Select(item => item.Code).Should().Equal("fund.distribution.net-assets-not-supplied");
    }

    [Fact]
    public void InconsistentRegister_IsRefused()
    {
        var duplicate = () => FundUnitDistributionCalculator.Allocate(Request(1_000m,
            [Sub("m1", "investor-a", new(2026, 1, 2), 100_000m, 10m, 10_000m),
             Sub("m1", "investor-b", new(2026, 1, 2), 100_000m, 10m, 10_000m)]));
        duplicate.Should().Throw<ArgumentException>().WithMessage("*'m1' appears more than once*");

        var overRedeemed = () => FundUnitDistributionCalculator.Allocate(Request(1_000m,
            [Sub("m1", "investor-a", new(2026, 1, 2), 100_000m, 10m, 10_000m),
             Red("m2", "investor-a", new(2026, 2, 2), 10_001m, 10m, 100_010m)]));
        overRedeemed.Should().Throw<ArgumentException>().WithMessage("*'investor-a' redeems more units than held*");

        // 100,000 at 10 issues 10,000 units, not 10,500.
        var mispriced = () => FundUnitDistributionCalculator.Allocate(Request(1_000m,
            [Sub("m1", "investor-a", new(2026, 1, 2), 100_000m, 10m, 10_500m)]));
        mispriced.Should().Throw<ArgumentException>().WithMessage("*does not agree with its own dealing price*");

        var early = () => FundUnitDistributionCalculator.Allocate(Request(1_000m, []) with { PaymentDate = RecordDate.AddDays(-1) });
        early.Should().Throw<ArgumentException>().WithMessage("*payable before its record date*");
    }

    [Fact]
    public void SameDaySubscriptionAndRedemption_DoNotDependOnSubmissionOrder()
    {
        // investor-a subscribes and redeems on the same day; "a-red" sorts before "z-sub" but the day nets.
        FundUnitMovement[] movements =
        [
            Sub("z-sub", "investor-a", new(2026, 3, 2), 100_000m, 10m, 10_000m),
            Red("a-red", "investor-a", new(2026, 3, 2), 4_000m, 10m, 40_000m),
        ];

        var forward = FundUnitDistributionCalculator.Allocate(Request(600m, movements));
        var reversed = FundUnitDistributionCalculator.Allocate(Request(600m, movements.Reverse().ToArray()));

        forward.EligibleUnits.Should().Be(6_000m);
        forward.InputDigest.Should().Be(reversed.InputDigest, "the digest depends on content, not submission order");
        forward.Lines.Should().BeEquivalentTo(reversed.Lines);
    }

    [Fact]
    public void UndefinedMovementKind_IsRefusedRatherThanTreatedAsARedemption()
    {
        var undefined = () => FundUnitDistributionCalculator.Allocate(Request(100m,
            [Sub("m1", "investor-a", new(2026, 1, 2), 1_000m, 10m, 100m),
             new("m2", "investor-a", new(2026, 2, 2), (FundDealingOrderKind)2, 10m, 1_000m, 100m)]));
        undefined.Should().Throw<ArgumentException>().WithMessage("*neither a subscription nor a redemption*");
    }

    [Fact]
    public void DustRedemptionWithZeroProceeds_IsAcceptedAsTheStrikeDealtIt()
    {
        // 0.004 units at 1.00 pays 0.004, which rounds to 0.00 USD; the strike deals it, so the register accepts it.
        var result = FundUnitDistributionCalculator.Allocate(Request(100m,
            [Sub("m1", "investor-a", new(2026, 1, 2), 1_000m, 1m, 1_000m),
             Red("m2", "investor-a", new(2026, 2, 2), 0.004m, 1m, 0m)]));

        result.EligibleUnits.Should().Be(999.996m);
        result.Lines.Single().Amount.Should().Be(100m);
    }

    [Fact]
    public void Digest_DoesNotConfuseIdentifiersThatContainDelimiters()
    {
        var one = FundUnitDistributionCalculator.Allocate(Request(100m,
            [Sub("a:b", "c", new(2026, 1, 2), 1_000m, 10m, 100m)]));
        var two = FundUnitDistributionCalculator.Allocate(Request(100m,
            [Sub("a", "b:c", new(2026, 1, 2), 1_000m, 10m, 100m)]));
        one.InputDigest.Should().NotBe(two.InputDigest);

        var declaredOne = FundUnitDistributionCalculator.Allocate(Request(100m,
            [Sub("m1", "c", new(2026, 1, 2), 1_000m, 10m, 100m)]) with
        { PreviouslyDeclaredDistributionIds = ["x|d:y"] });
        var declaredTwo = FundUnitDistributionCalculator.Allocate(Request(100m,
            [Sub("m1", "c", new(2026, 1, 2), 1_000m, 10m, 100m)]) with
        { PreviouslyDeclaredDistributionIds = ["x", "y"] });
        declaredOne.InputDigest.Should().NotBe(declaredTwo.InputDigest);
    }

    private static FundUnitDistributionRequest Request(decimal amount, IReadOnlyList<FundUnitMovement> movements, decimal? netAssets = null) =>
        new("synthetic-fund", "class-a", "dist-1", "USD", RecordDate, PaymentDate, amount, movements, netAssets);

    private static FundUnitMovement Sub(string id, string investor, DateOnly date, decimal cash, decimal nav, decimal units) =>
        new(id, investor, date, FundDealingOrderKind.Subscription, nav, cash, units);

    private static FundUnitMovement Red(string id, string investor, DateOnly date, decimal units, decimal nav, decimal cash) =>
        new(id, investor, date, FundDealingOrderKind.Redemption, nav, cash, units);
}
