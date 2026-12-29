using FluentAssertions;
using Meridian.Ledger;
using Xunit;

namespace Meridian.Tests.Ledger;

/// <summary>
/// Single-class forward-pricing dealing. Expected figures are worked by hand from the fixture
/// (NAV ÷ units, cash ÷ price, units × price), never by calling the calculator under test.
/// </summary>
public sealed class FundDealingStrikeTests
{
    private static readonly DateOnly DealingDate = new(2026, 11, 30);

    [Fact]
    public void Subscription_AtExistingNav_IssuesUnitsWithoutChangingUnitValue()
    {
        // Fixture A: NAV 1,000,000 over 100,000 units = 10.00. 200,000 buys 20,000 units.
        var result = FundDealingStrikeCalculator.Strike(Request(
            [Asset("investments", 1_000_000m)],
            [new("investor-a", 100_000m)],
            [Subscribe("sub-1", "investor-b", 200_000m)]));

        result.Status.Should().Be(FundDealingStrikeStatus.Struck);
        result.NetAssetsBefore.Should().Be(1_000_000m);
        result.NavPerUnit.Should().Be(10m);
        result.UnitsIssued.Should().Be(20_000m);
        result.UnitsAfter.Should().Be(120_000m);
        result.NetAssetsAfter.Should().Be(1_200_000m);
        result.NavPerUnitAfter.Should().Be(10m, "a subscription at NAV is not performance");
        result.RoundingResidual.Should().Be(0m);

        var a = result.Positions.Single(position => position.InvestorId == "investor-a");
        a.ValueAfter.Should().Be(1_000_000m, "the existing holder is not diluted");
        a.OwnershipAfter.Should().Be(0.8333333333m);
        result.Positions.Single(position => position.InvestorId == "investor-b").OwnershipAfter.Should().Be(0.1666666667m);
    }

    [Fact]
    public void Redemption_AfterAppreciation_PaysAtStruckNavAndLeavesUnitValueUnchanged()
    {
        // Fixture B: 1,200,000 + 120,000 appreciation = 1,320,000 over 120,000 units = 11.00.
        // Redeeming 10,000 units pays 110,000, leaving 1,210,000 over 110,000 units = 11.00.
        var result = FundDealingStrikeCalculator.Strike(Request(
            [Asset("investments", 1_350_000m), Liability("accrued-expenses", 30_000m)],
            [new("investor-a", 100_000m), new("investor-b", 20_000m)],
            [Redeem("red-1", "investor-a", 10_000m)]));

        result.GrossAssets.Should().Be(1_350_000m);
        result.Liabilities.Should().Be(30_000m);
        result.NetAssetsBefore.Should().Be(1_320_000m, "NAV is net of liabilities, not gross assets");
        result.NavPerUnit.Should().Be(11m);
        result.RedemptionsPayable.Should().Be(110_000m);
        result.UnitsCancelled.Should().Be(10_000m);
        result.NetAssetsAfter.Should().Be(1_210_000m);
        result.UnitsAfter.Should().Be(110_000m);
        result.NavPerUnitAfter.Should().Be(11m, "a redemption at NAV is not a loss");
        result.Orders.Single().Reason.Should().Contain("payable, not yet paid");
        result.Positions.Single(position => position.InvestorId == "investor-b").ValueAfter.Should().Be(220_000m);
    }

    [Fact]
    public void MissingValuationLine_BlocksTheStrike_AndIsNotTreatedAsZero()
    {
        // Fixture G: the private holding has no mark. Treating it as zero would price units at 6.00.
        var result = FundDealingStrikeCalculator.Strike(Request(
            [Asset("listed", 600_000m), Asset("private-holding", null)],
            [new("investor-a", 100_000m)],
            [Subscribe("sub-1", "investor-b", 60_000m), Redeem("red-1", "investor-a", 1_000m)]));

        result.Status.Should().Be(FundDealingStrikeStatus.Blocked);
        result.NetAssetsBefore.Should().BeNull();
        result.NavPerUnit.Should().BeNull();
        result.NetAssetsAfter.Should().BeNull();
        result.MissingValuationLineIds.Should().Equal("private-holding");
        result.Orders.Should().OnlyContain(order => order.Outcome == FundDealingOrderOutcome.NotPriced && order.UnitsIssued == 0m && order.UnitsCancelled == 0m);
        result.UnitsAfter.Should().Be(100_000m);
        result.Diagnostics.Should().ContainSingle(diagnostic => diagnostic.Code == "fund.dealing.valuation-incomplete");
    }

    [Fact]
    public void NonPositiveNav_WithUnitsOutstanding_BlocksTheStrike()
    {
        var result = FundDealingStrikeCalculator.Strike(Request(
            [Asset("investments", 50_000m), Liability("loan", 50_000m)],
            [new("investor-a", 1_000m)],
            [Subscribe("sub-1", "investor-b", 10_000m)]));

        result.Status.Should().Be(FundDealingStrikeStatus.Blocked);
        result.NetAssetsBefore.Should().Be(0m);
        result.Diagnostics.Should().ContainSingle(diagnostic => diagnostic.Code == "fund.dealing.non-positive-nav");
    }

    [Fact]
    public void UnconfirmedCash_StaysPending_AndIssuesNoUnits()
    {
        var result = FundDealingStrikeCalculator.Strike(Request(
            [Asset("investments", 1_000_000m)],
            [new("investor-a", 100_000m)],
            [Subscribe("sub-1", "investor-b", 200_000m, FundSubscriptionCashStatus.NotConfirmed)]));

        result.Status.Should().Be(FundDealingStrikeStatus.Struck);
        result.Orders.Single().Outcome.Should().Be(FundDealingOrderOutcome.PendingCash);
        result.UnitsIssued.Should().Be(0m);
        result.SubscriptionsReceived.Should().Be(0m);
        result.NetAssetsAfter.Should().Be(1_000_000m);
        result.Positions.Should().NotContain(position => position.InvestorId == "investor-b" && position.UnitsAfter > 0m);
    }

    [Fact]
    public void DuplicateOrders_InBatchOrAlreadyDealt_DoNotIssueUnitsTwice()
    {
        var result = FundDealingStrikeCalculator.Strike(Request(
            [Asset("investments", 1_000_000m)],
            [new("investor-a", 100_000m)],
            [Subscribe("sub-1", "investor-b", 50_000m), Subscribe("sub-1", "investor-b", 50_000m), Subscribe("sub-0", "investor-c", 10_000m)],
            previouslyDealt: ["sub-0"]));

        result.UnitsIssued.Should().Be(5_000m, "only the first sub-1 deals: 50,000 / 10.00");
        result.Orders.Where(order => order.Outcome == FundDealingOrderOutcome.Rejected).Should().HaveCount(2);
        result.Orders.Single(order => order.OrderId == "sub-0").Reason.Should().Contain("already dealt");
        result.NetAssetsAfter.Should().Be(1_050_000m);
    }

    [Fact]
    public void Redemption_ExceedingHolding_IsRejectedWholly()
    {
        var result = FundDealingStrikeCalculator.Strike(Request(
            [Asset("investments", 1_000_000m)],
            [new("investor-a", 100_000m)],
            [Redeem("red-1", "investor-a", 100_000.000001m)]));

        result.Orders.Single().Outcome.Should().Be(FundDealingOrderOutcome.Rejected);
        result.UnitsCancelled.Should().Be(0m);
        result.UnitsAfter.Should().Be(100_000m);
    }

    [Fact]
    public void FirstDealing_UsesInceptionPrice()
    {
        var result = FundDealingStrikeCalculator.Strike(Request(
            [Asset("cash", 0m)], [], [Subscribe("sub-1", "investor-a", 50_000m)]));

        result.NavPerUnit.Should().Be(10m);
        result.UnitsIssued.Should().Be(5_000m);
        result.Positions.Single().OwnershipAfter.Should().Be(1m);
    }

    [Fact]
    public void NetAssetsWithNoUnits_BlocksTheStrike_RatherThanGiftingThemToSubscribers()
    {
        // 5,000 of seed cash with no units: dealing at 10.00 would give the first subscriber that 5,000.
        var result = FundDealingStrikeCalculator.Strike(Request(
            [Asset("cash", 5_000m)], [], [Subscribe("sub-1", "investor-a", 50_000m)]));

        result.Status.Should().Be(FundDealingStrikeStatus.Blocked);
        result.Diagnostics.Should().ContainSingle(diagnostic => diagnostic.Code == "fund.dealing.unowned-net-assets");
        result.UnitsIssued.Should().Be(0m);
    }

    [Fact]
    public void FullRedemption_LeavesNoNavPerUnit_AndSaysSo()
    {
        var result = FundDealingStrikeCalculator.Strike(Request(
            [Asset("investments", 500_000m)], [new("investor-a", 50_000m)], [Redeem("red-1", "investor-a", 50_000m)]));

        result.RedemptionsPayable.Should().Be(500_000m);
        result.UnitsAfter.Should().Be(0m);
        result.NavPerUnitAfter.Should().BeNull();
        result.Diagnostics.Should().ContainSingle(diagnostic => diagnostic.Code == "fund.dealing.no-units-after");
    }

    [Fact]
    public void RoundingResidual_IsTheDealingsOwnRounding()
    {
        // 1,000,000 / 300,000 = 3.333333 (6 dp). 100 / 3.333333 = 30.0000030000003 -> 30.000003 units.
        // 30.000003 x 3.333333 = 99.999999999999, so the dealing leaves 0.000000000001 with the class.
        var result = FundDealingStrikeCalculator.Strike(Request(
            [Asset("investments", 1_000_000m)], [new("investor-a", 300_000m)], [Subscribe("sub-1", "investor-b", 100m)]));

        result.NavPerUnit.Should().Be(3.333333m);
        result.UnitsIssued.Should().Be(30.000003m);
        result.RoundingResidual.Should().Be(0.000000000001m);
    }

    [Fact]
    public void OrderOfSubmission_DoesNotChangeTheStrikeOrItsDigest()
    {
        FundDealingOrder[] orders =
        [
            Redeem("red-1", "investor-a", 60_000m),
            Redeem("red-2", "investor-a", 60_000m),
            Subscribe("sub-1", "investor-b", 10_000m),
        ];
        var forward = FundDealingStrikeCalculator.Strike(Request([Asset("investments", 1_000_000m)], [new("investor-a", 100_000m)], orders));
        var reversed = FundDealingStrikeCalculator.Strike(Request([Asset("investments", 1_000_000m)], [new("investor-a", 100_000m)], orders.Reverse().ToArray()));

        reversed.InputDigest.Should().Be(forward.InputDigest);
        reversed.Orders.Should().BeEquivalentTo(forward.Orders, options => options.WithStrictOrdering());
        forward.Orders.Single(order => order.OrderId == "red-2").Outcome.Should().Be(FundDealingOrderOutcome.Rejected,
            "red-1 deals first by identifier and leaves 40,000 units");
    }

    [Fact]
    public void ValuationDatedAfterDealing_IsRefused()
    {
        var request = Request([Asset("investments", 1_000_000m)], [new("investor-a", 100_000m)], []) with
        {
            ValuationDate = DealingDate.AddDays(1),
        };

        FluentActions.Invoking(() => FundDealingStrikeCalculator.Strike(request)).Should().Throw<ArgumentException>();
    }

    private static FundDealingStrikeRequest Request(
        IReadOnlyList<FundValuationLine> valuation,
        IReadOnlyList<FundUnitHolding> holdings,
        IReadOnlyList<FundDealingOrder> orders,
        IReadOnlyList<string>? previouslyDealt = null) =>
        new("synthetic-fund", "class-a", "USD", DealingDate, DealingDate, 10m, valuation, holdings, orders, previouslyDealt);

    private static FundValuationLine Asset(string id, decimal? amount) => new(id, FundValuationLineKind.Asset, amount, "synthetic");

    private static FundValuationLine Liability(string id, decimal amount) => new(id, FundValuationLineKind.Liability, amount, "synthetic");

    private static FundDealingOrder Subscribe(string id, string investor, decimal cash,
        FundSubscriptionCashStatus status = FundSubscriptionCashStatus.Confirmed) =>
        new(id, investor, FundDealingOrderKind.Subscription, cash, null, status);

    private static FundDealingOrder Redeem(string id, string investor, decimal units) =>
        new(id, investor, FundDealingOrderKind.Redemption, null, units);
}
