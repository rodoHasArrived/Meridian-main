using FluentAssertions;

namespace Meridian.Tests.SyntheticFinance.Treasury;

/// <summary>
/// Which control catches which treasury fault, pinned per world. The pinned map records observed
/// behaviour: if production starts preventing or flagging a fault it used to miss, the pin moves
/// on purpose. A fault must never become <see cref="SyntheticFaultOutcome.Undetected"/> silently.
/// </summary>
[Trait("Category", "Unit")]
public sealed class SyntheticTreasuryFaultCoverageTests
{
    // Observed 2026-12-07. The contractual cash-flow engine accepts a 6.0 (600%) fixed rate and sums
    // a repeated same-date principal entry without a blocker, so those faults reach only the
    // independent expectation. The ALM ladder flags unknown amounts and duplicate opening rows
    // itself, and its profile validation refuses a repeated obligation id.
    public static TheoryData<string, SyntheticTreasuryFault, SyntheticFaultOutcome> PinnedCoverage => new()
    {
        { "world-b-fixed-income-cashflow", SyntheticTreasuryFault.CouponRateEnteredAsPercent, SyntheticFaultOutcome.DetectedByIndependentExpectation },
        { "world-b-fixed-income-cashflow", SyntheticTreasuryFault.DuplicatePrincipalRepayment, SyntheticFaultOutcome.DetectedByIndependentExpectation },
        { "world-b-fixed-income-cashflow", SyntheticTreasuryFault.DroppedFirstCouponReceipt, SyntheticFaultOutcome.DetectedByIndependentExpectation },
        { "world-b-fixed-income-cashflow", SyntheticTreasuryFault.UnavailableObligationAmount, SyntheticFaultOutcome.NotApplicable },
        { "world-b-fixed-income-cashflow", SyntheticTreasuryFault.OpeningCashDoubleCounted, SyntheticFaultOutcome.DetectedByProductionControl },
        { "world-d-multi-currency-funding", SyntheticTreasuryFault.UnavailableObligationAmount, SyntheticFaultOutcome.DetectedByProductionControl },
        { "world-d-multi-currency-funding", SyntheticTreasuryFault.DuplicateObligationDelivery, SyntheticFaultOutcome.Prevented },
        { "world-d-multi-currency-funding", SyntheticTreasuryFault.ObligationCurrencyMislabelled, SyntheticFaultOutcome.DetectedByIndependentExpectation },
        { "world-d-multi-currency-funding", SyntheticTreasuryFault.OpeningCashDoubleCounted, SyntheticFaultOutcome.DetectedByProductionControl },
        { "world-d-multi-currency-funding", SyntheticTreasuryFault.CouponRateEnteredAsPercent, SyntheticFaultOutcome.NotApplicable },
        { "world-h-resource-contention", SyntheticTreasuryFault.UnavailableObligationAmount, SyntheticFaultOutcome.DetectedByProductionControl },
        { "world-h-resource-contention", SyntheticTreasuryFault.DuplicateObligationDelivery, SyntheticFaultOutcome.Prevented },
        { "world-h-resource-contention", SyntheticTreasuryFault.OpeningCashDoubleCounted, SyntheticFaultOutcome.DetectedByProductionControl },
        { "world-bh-funded-obligations", SyntheticTreasuryFault.CouponRateEnteredAsPercent, SyntheticFaultOutcome.DetectedByIndependentExpectation },
        { "world-bh-funded-obligations", SyntheticTreasuryFault.DuplicatePrincipalRepayment, SyntheticFaultOutcome.DetectedByIndependentExpectation },
        { "world-bh-funded-obligations", SyntheticTreasuryFault.DroppedFirstCouponReceipt, SyntheticFaultOutcome.DetectedByIndependentExpectation },
        { "world-bh-funded-obligations", SyntheticTreasuryFault.UnavailableObligationAmount, SyntheticFaultOutcome.DetectedByProductionControl },
        { "world-bh-funded-obligations", SyntheticTreasuryFault.DuplicateObligationDelivery, SyntheticFaultOutcome.Prevented },
        { "world-bh-funded-obligations", SyntheticTreasuryFault.OpeningCashDoubleCounted, SyntheticFaultOutcome.DetectedByProductionControl },
    };

    [Theory]
    [MemberData(nameof(PinnedCoverage))]
    public void Fault_IsCaughtWhereThePinSays(string worldName, SyntheticTreasuryFault fault, SyntheticFaultOutcome expected)
    {
        var world = SyntheticTreasuryWorlds.Catalog.Single(w => w.Name == worldName);
        var (outcome, evidence) = SyntheticTreasuryFaults.Classify(world, fault);

        outcome.Should().Be(expected, $"{fault} violates \"{SyntheticTreasuryFaults.Violates(fault)}\"; evidence:\n{string.Join("\n", evidence)}");
    }

    [Fact]
    public void EveryApplicableFault_IsCaughtSomewhere()
    {
        foreach (var world in SyntheticTreasuryWorlds.Catalog)
            foreach (var fault in Enum.GetValues<SyntheticTreasuryFault>())
            {
                var (outcome, _) = SyntheticTreasuryFaults.Classify(world, fault);
                outcome.Should().NotBe(SyntheticFaultOutcome.Undetected, $"{fault} in {world.Name}");
            }
    }

    [Fact]
    public void Faults_ChangeOnlyTheirTarget_AndLeaveTheCleanWorldUntouched()
    {
        var world = SyntheticTreasuryWorlds.FundedObligations;
        var digest = world.ContentDigest();
        foreach (var fault in Enum.GetValues<SyntheticTreasuryFault>().Where(f => SyntheticTreasuryFaults.AppliesTo(world, f)))
        {
            var faulted = SyntheticTreasuryFaults.Apply(world, fault);
            faulted.Origin.Should().EndWith("+fault:" + fault);
        }
        world.ContentDigest().Should().Be(digest);
    }
}
