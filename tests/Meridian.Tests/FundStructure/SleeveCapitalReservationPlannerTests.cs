using FluentAssertions;
using Meridian.Application.FundStructure;
using Xunit;

namespace Meridian.Tests.FundStructure;

/// <summary>
/// Strategy sleeves sharing one parent's settled cash. Expected figures are worked by hand from
/// each fixture's budgets, transfers and cash.
/// </summary>
public sealed class SleeveCapitalReservationPlannerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 14, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TwoSleevesCannotBothReserveTheSameCash()
    {
        // Fixture E: 100,000 settled cash; A and B each ask for 60,000 within 60,000 budgets.
        var plan = Plan(100_000m,
            [new("sleeve-a", 60_000m), new("sleeve-b", 60_000m)],
            requests: [new("r-a", "sleeve-a", 60_000m, T0), new("r-b", "sleeve-b", 60_000m, T0.AddMinutes(1))]);

        plan.Decisions.Select(decision => decision.Outcome).Should().Equal(
            SleeveCapitalReservationOutcome.Granted, SleeveCapitalReservationOutcome.RefusedParentCash);
        plan.TotalReserved.Should().Be(60_000m);
        plan.UnreservedCash.Should().Be(40_000m);
        plan.Decisions[1].Reason.Should().Contain("40000");
        plan.BudgetOverCash.Should().Be(20_000m);
        plan.Diagnostics.Should().Contain(diagnostic => diagnostic.Code == "sleeve.capital.budgets-exceed-cash");
        plan.Decisions[0].Reason.Should().Contain("No cash moved and no order is authorized");
    }

    [Fact]
    public void RequestBeyondTheSleeveBudget_IsRefusedEvenWithCashAvailable()
    {
        var plan = Plan(100_000m, [new("sleeve-a", 50_000m)], requests: [new("r-a", "sleeve-a", 60_000m, T0)]);

        plan.Decisions.Single().Outcome.Should().Be(SleeveCapitalReservationOutcome.RefusedSleeveBudget);
        plan.TotalReserved.Should().Be(0m);
    }

    [Fact]
    public void InternalTransfer_MovesBudgetNotCash_AndConservesTheTotal()
    {
        // A 80,000 and B 20,000; moving 30,000 to B leaves 50,000 each, still 100,000 in total.
        var plan = Plan(100_000m,
            [new("sleeve-a", 80_000m), new("sleeve-b", 20_000m)],
            transfers: [new("t-1", "sleeve-a", "sleeve-b", 30_000m)],
            requests: [new("r-b", "sleeve-b", 45_000m, T0)]);

        var a = plan.Sleeves.Single(sleeve => sleeve.SleeveId == "sleeve-a");
        var b = plan.Sleeves.Single(sleeve => sleeve.SleeveId == "sleeve-b");
        (a.OpeningBudget, a.TransfersOut, a.Budget).Should().Be((80_000m, 30_000m, 50_000m));
        (b.OpeningBudget, b.TransfersIn, b.Budget, b.Reserved, b.Unreserved).Should().Be((20_000m, 30_000m, 50_000m, 45_000m, 5_000m));
        b.Utilization.Should().Be(0.9m);
        plan.TotalBudget.Should().Be(100_000m);
        plan.SettledCash.Should().Be(100_000m, "a transfer between sleeves is not a cash movement");
    }

    [Fact]
    public void TransferLargerThanTheSourceBudget_IsRefused()
    {
        FluentActions.Invoking(() => Plan(100_000m,
                [new("sleeve-a", 10_000m), new("sleeve-b", 10_000m)],
                transfers: [new("t-1", "sleeve-a", "sleeve-b", 10_000.01m)]))
            .Should().Throw<ArgumentException>();
    }

    [Fact]
    public void UnknownSettledCash_BlocksEveryReservation()
    {
        var plan = Plan(null, [new("sleeve-a", 50_000m)], requests: [new("r-a", "sleeve-a", 1m, T0)]);

        plan.IsBlocked.Should().BeTrue();
        plan.UnreservedCash.Should().BeNull("unknown cash is not zero");
        plan.Decisions.Single().Outcome.Should().Be(SleeveCapitalReservationOutcome.NotEvaluated);
        plan.TotalReserved.Should().Be(0m);
    }

    [Fact]
    public void ExistingReservations_CountFirst_AndARepeatedIdentifierIsCountedOnce()
    {
        // 70,000 already held by A leaves 30,000; B's 40,000 does not fit, and replaying A's id adds nothing.
        var plan = Plan(100_000m,
            [new("sleeve-a", 80_000m), new("sleeve-b", 50_000m)],
            existing: [new("r-a", "sleeve-a", 70_000m, T0)],
            requests: [new("r-a", "sleeve-a", 70_000m, T0.AddMinutes(1)), new("r-b", "sleeve-b", 40_000m, T0.AddMinutes(2))]);

        plan.Decisions.Select(decision => decision.Outcome).Should().Equal(
            SleeveCapitalReservationOutcome.RefusedDuplicate, SleeveCapitalReservationOutcome.RefusedParentCash);
        plan.TotalReserved.Should().Be(70_000m);
    }

    [Fact]
    public void RequestsAreDecidedInRequestTimeOrder_NotSubmissionOrder()
    {
        SleeveCapitalReservationRequest early = new("r-b", "sleeve-b", 60_000m, T0);
        SleeveCapitalReservationRequest late = new("r-a", "sleeve-a", 60_000m, T0.AddSeconds(1));

        var plan = Plan(100_000m, [new("sleeve-a", 60_000m), new("sleeve-b", 60_000m)], requests: [late, early]);

        plan.Decisions.Single(decision => decision.Outcome == SleeveCapitalReservationOutcome.Granted).SleeveId.Should().Be("sleeve-b");
    }

    private static SleeveCapitalReservationPlan Plan(
        decimal? cash,
        IReadOnlyList<SleeveCapitalBudget> budgets,
        IReadOnlyList<SleeveCapitalTransfer>? transfers = null,
        IReadOnlyList<SleeveCapitalReservationRequest>? existing = null,
        IReadOnlyList<SleeveCapitalReservationRequest>? requests = null) =>
        SleeveCapitalReservationPlanner.Plan(new("synthetic-portfolio", "usd", cash, budgets, transfers, existing, requests ?? []));
}
