using FluentAssertions;
using Meridian.Ledger;
using Xunit;

namespace Meridian.Tests.Ledger;

/// <summary>
/// Investor capital statements over a dealt unit register. The fixture continues the fund
/// unitization scenario: investor-a holds 100,000 units at 10.00, investor-b subscribes 200,000 at
/// 10.00, the fund appreciates to 11.00, investor-a redeems 10,000 units for 110,000 and investor-c
/// enters at 11.00 after the appreciation. Expected figures are worked by hand.
/// </summary>
public sealed class FundInvestorUnitStatementTests
{
    private static readonly DateOnly PeriodStart = new(2026, 6, 30);
    private static readonly DateOnly PeriodEnd = new(2026, 12, 31);

    private static readonly FundUnitMovement[] Register =
    [
        new("m1", "investor-a", new(2026, 1, 2), FundDealingOrderKind.Subscription, 10m, 1_000_000m, 100_000m),
        new("m2", "investor-b", new(2026, 7, 1), FundDealingOrderKind.Subscription, 10m, 200_000m, 20_000m),
        new("m3", "investor-a", new(2026, 10, 1), FundDealingOrderKind.Redemption, 11m, 110_000m, 10_000m),
        new("m4", "investor-c", new(2026, 11, 2), FundDealingOrderKind.Subscription, 11m, 110_000m, 10_000m),
    ];

    [Fact]
    public void CapitalFlows_AreNotInvestmentResult_AndEachInvestorEarnsOnlyWhileHolding()
    {
        var statement = FundInvestorUnitStatementBuilder.Build(Request(10m, 11m));

        statement.Status.Should().Be(FundInvestorUnitStatementStatus.Complete);
        statement.OpeningUnitsOutstanding.Should().Be(100_000m);
        statement.ClosingUnitsOutstanding.Should().Be(120_000m);
        statement.ClassOpeningValue.Should().Be(1_000_000m);
        statement.ClassClosingValue.Should().Be(1_320_000m);

        // investor-a: 90,000 × 11 − 1,000,000 + 110,000 redeemed = 100,000 (100,000 units × 1.00 rise).
        var a = statement.Lines.Single(line => line.InvestorId == "investor-a");
        a.OpeningValue.Should().Be(1_000_000m);
        a.Redemptions.Should().Be(110_000m);
        a.UnitsCancelled.Should().Be(10_000m);
        a.ClosingUnits.Should().Be(90_000m);
        a.ClosingValue.Should().Be(990_000m);
        a.InvestmentResult.Should().Be(100_000m, "the redemption at NAV is cash out, not a loss");
        a.OpeningOwnership.Should().Be(1m);
        a.ClosingOwnership.Should().Be(0.75m);

        // investor-b: 220,000 − 200,000 subscribed = 20,000 (20,000 units × 1.00 rise).
        var b = statement.Lines.Single(line => line.InvestorId == "investor-b");
        b.Subscriptions.Should().Be(200_000m);
        b.ClosingValue.Should().Be(220_000m);
        b.InvestmentResult.Should().Be(20_000m, "the subscription itself is contribution, not gain");

        // investor-c entered at 11 after the rise and earned none of it.
        var c = statement.Lines.Single(line => line.InvestorId == "investor-c");
        c.InvestmentResult.Should().Be(0m);
        c.ModifiedDietzReturn.Should().Be(0m);

        statement.TotalInvestmentResult.Should().Be(120_000m, "the class result is the appreciation on the 120,000 units held through it");
        statement.TotalSubscriptions.Should().Be(310_000m);
        statement.TotalRedemptions.Should().Be(110_000m);
        statement.OpeningValuationResidual.Should().Be(0m);
        statement.ClosingValuationResidual.Should().Be(0m);
    }

    [Fact]
    public void ModifiedDietz_WeightsEachFlowByDaysRemaining()
    {
        // 184 days from 30 Jun to 31 Dec. investor-b's 200,000 on 1 Jul is weighted 183/184.
        // investor-a's 110,000 out on 1 Oct is weighted 91/184.
        var statement = FundInvestorUnitStatementBuilder.Build(Request(10m, 11m));

        statement.Lines.Single(line => line.InvestorId == "investor-b").ModifiedDietzReturn
            .Should().Be(Math.Round(20_000m * 184m / (200_000m * 183m), 10, MidpointRounding.ToEven));
        statement.Lines.Single(line => line.InvestorId == "investor-a").ModifiedDietzReturn
            .Should().Be(Math.Round(100_000m / (1_000_000m - 110_000m * 91m / 184m), 10, MidpointRounding.ToEven));
    }

    [Fact]
    public void Distribution_IsAddedBackSoItIsNeitherGainNorLoss()
    {
        // 12,000 declared on 15 Dec over 120,000 units = 0.10 per unit: a 9,000, b 2,000, c 1,000.
        // Closing NAV falls from 11.00 to 10.90. investor-a: 90,000 × 10.90 = 981,000;
        // 981,000 − 1,000,000 + 110,000 + 9,000 = 100,000, the same result as without the distribution.
        var statement = FundInvestorUnitStatementBuilder.Build(Request(10m, 10.9m) with
        {
            Distributions =
            [
                new("dist-1", "investor-a", new(2026, 12, 15), 9_000m),
                new("dist-1", "investor-b", new(2026, 12, 15), 2_000m),
                new("dist-1", "investor-c", new(2026, 12, 15), 1_000m),
            ],
        });

        var a = statement.Lines.Single(line => line.InvestorId == "investor-a");
        a.ClosingValue.Should().Be(981_000m);
        a.Distributions.Should().Be(9_000m);
        a.InvestmentResult.Should().Be(100_000m);
        statement.Lines.Single(line => line.InvestorId == "investor-c").InvestmentResult.Should().Be(0m);
        statement.TotalDistributions.Should().Be(12_000m);
        statement.TotalInvestmentResult.Should().Be(120_000m);
    }

    [Fact]
    public void MissingClosingNav_BlocksValuesButStillReportsUnitsAndFlows()
    {
        var statement = FundInvestorUnitStatementBuilder.Build(Request(10m, null));

        statement.Status.Should().Be(FundInvestorUnitStatementStatus.Blocked);
        statement.Diagnostics.Select(item => item.Code).Should().Equal("fund.statement.closing-nav-unavailable");
        statement.ClassClosingValue.Should().BeNull("a missing price is not a zero value");
        statement.TotalInvestmentResult.Should().BeNull();
        var a = statement.Lines.Single(line => line.InvestorId == "investor-a");
        a.ClosingUnits.Should().Be(90_000m);
        a.Redemptions.Should().Be(110_000m);
        a.ClosingValue.Should().BeNull();
        a.InvestmentResult.Should().BeNull();
        a.ModifiedDietzReturn.Should().BeNull();
    }

    [Fact]
    public void OpeningNav_IsNotRequiredBeforeAnyUnitsExist()
    {
        var statement = FundInvestorUnitStatementBuilder.Build(
            Request(null, 10m) with { PeriodStart = new(2025, 12, 31), PeriodEnd = new(2026, 6, 30) });

        statement.Status.Should().Be(FundInvestorUnitStatementStatus.Complete);
        statement.ClassOpeningValue.Should().Be(0m);
        statement.Lines.Single().InvestmentResult.Should().Be(0m);
    }

    [Fact]
    public void InvestorWhoLeftBeforeThePeriod_HasNoLine()
    {
        // investor-z subscribed and fully redeemed before 30 Jun, so the period has nothing to report for it.
        var statement = FundInvestorUnitStatementBuilder.Build(Request(10m, 11m) with
        {
            Movements =
            [
                .. Register,
                new("z1", "investor-z", new(2026, 2, 2), FundDealingOrderKind.Subscription, 10m, 50_000m, 5_000m),
                new("z2", "investor-z", new(2026, 3, 2), FundDealingOrderKind.Redemption, 10m, 50_000m, 5_000m),
            ],
        });

        statement.Lines.Select(line => line.InvestorId).Should().Equal("investor-a", "investor-b", "investor-c");
        statement.TotalInvestmentResult.Should().Be(120_000m);
    }

    [Fact]
    public void RoundingBetweenClassAndInvestorValues_IsReportedNotAbsorbed()
    {
        // Three holders of one unit at 10.005: each 10.005 rounds away from zero to 10.01 (30.03 in total)
        // while the class value 30.015 rounds to 30.02, leaving −0.01.
        var statement = FundInvestorUnitStatementBuilder.Build(new FundInvestorUnitStatementRequest(
            "synthetic-fund", "class-a", "USD", PeriodStart, PeriodEnd, null, 10.005m,
            [new("r1", "investor-a", new(2026, 7, 1), FundDealingOrderKind.Subscription, 10m, 10m, 1m),
             new("r2", "investor-b", new(2026, 7, 1), FundDealingOrderKind.Subscription, 10m, 10m, 1m),
             new("r3", "investor-c", new(2026, 7, 1), FundDealingOrderKind.Subscription, 10m, 10m, 1m)]));

        statement.Lines.Should().AllSatisfy(line => line.ClosingValue.Should().Be(10.01m));
        statement.ClassClosingValue.Should().Be(30.02m);
        statement.ClosingValuationResidual.Should().Be(-0.01m);
    }

    [Fact]
    public void DistributionToANonHolder_OrCountedTwice_IsRefused()
    {
        var nonHolder = () => FundInvestorUnitStatementBuilder.Build(Request(10m, 11m) with
        {
            Distributions = [new("dist-1", "investor-c", new(2026, 10, 15), 100m)],
        });
        nonHolder.Should().Throw<ArgumentException>().WithMessage("*not a holder of record*");

        var twice = () => FundInvestorUnitStatementBuilder.Build(Request(10m, 11m) with
        {
            Distributions = [new("dist-1", "investor-a", new(2026, 12, 15), 100m), new("dist-1", "investor-a", new(2026, 12, 15), 100m)],
        });
        twice.Should().Throw<ArgumentException>().WithMessage("*more than once*");

        var twoRecordDates = () => FundInvestorUnitStatementBuilder.Build(Request(10m, 11m) with
        {
            Distributions = [new("dist-1", "investor-a", new(2026, 12, 15), 100m), new("dist-1", "investor-b", new(2027, 1, 15), 100m)],
        });
        twoRecordDates.Should().Throw<ArgumentException>().WithMessage("*more than one record date*");
    }

    [Fact]
    public void CorrectedClosingNav_LeavesTheRetainedStatementIntactAndNamesEveryAffectedInvestor()
    {
        var retained = FundInvestorUnitStatementBuilder.Build(Request(10m, 11m));
        var retainedDigest = retained.InputDigest;

        // Closing NAV is corrected from 11.00 to 10.95: a 90,000 × −0.05 = −4,500, b 20,000 × −0.05 = −1,000,
        // c 10,000 × −0.05 = −500.
        var corrected = FundInvestorUnitStatementBuilder.Build(Request(10m, 10.95m));
        var restatement = FundInvestorUnitStatementRestatementComparer.Compare(retained, corrected);

        restatement.InputsChanged.Should().BeTrue();
        restatement.OriginalInputDigest.Should().Be(retainedDigest);
        restatement.Changes.Select(change => (change.InvestorId, change.ClosingValueChange, change.InvestmentResultChange, change.FlowsChanged))
            .Should().Equal(("investor-a", -4_500m, -4_500m, false), ("investor-b", -1_000m, -1_000m, false), ("investor-c", -500m, -500m, false));
        restatement.UnchangedInvestorIds.Should().BeEmpty();

        retained.Lines.Single(line => line.InvestorId == "investor-a").ClosingValue.Should().Be(990_000m, "the retained statement is not rewritten");
        FundInvestorUnitStatementBuilder.Build(Request(10m, 11m)).InputDigest.Should().Be(retainedDigest, "the retained inputs reproduce the retained digest");
    }

    [Fact]
    public void RetimingSubscription_ReportsChangedReturnEvenWhenTotalsAreUnchanged()
    {
        var request = Request(10m, 11m);
        var original = FundInvestorUnitStatementBuilder.Build(request);
        var corrected = FundInvestorUnitStatementBuilder.Build(request with
        {
            Movements = Register.Select(m => m.MovementId == "m2" ? m with { DealingDate = new(2026, 8, 1) } : m).ToArray()
        });
        var change = FundInvestorUnitStatementRestatementComparer.Compare(original, corrected).Changes.Single();
        change.InvestorId.Should().Be("investor-b");
        change.ClosingValueChange.Should().Be(0m);
        change.OriginalModifiedDietzReturn.Should().NotBeNull();
        change.CorrectedModifiedDietzReturn.Should().NotBe(change.OriginalModifiedDietzReturn);
    }

    [Fact]
    public void LateDealingCorrection_ChangesOnlyTheInvestorItBelongsTo()
    {
        var retained = FundInvestorUnitStatementBuilder.Build(Request(10m, 11m));
        var corrected = FundInvestorUnitStatementBuilder.Build(Request(10m, 11m) with
        {
            Movements = [.. Register, new("m5", "investor-d", new(2026, 12, 1), FundDealingOrderKind.Subscription, 11m, 55_000m, 5_000m)],
        });

        var restatement = FundInvestorUnitStatementRestatementComparer.Compare(retained, corrected);

        restatement.Changes.Should().ContainSingle().Which.Should().Match<FundInvestorUnitStatementChange>(change =>
            change.InvestorId == "investor-d" && change.FlowsChanged && change.CorrectedClosingUnits == 5_000m && change.OriginalClosingValue == null);
        restatement.UnchangedInvestorIds.Should().Equal("investor-a", "investor-b", "investor-c");

        var otherPeriod = FundInvestorUnitStatementBuilder.Build(Request(10m, 11m) with { PeriodEnd = new(2026, 12, 30) });
        var mismatched = () => FundInvestorUnitStatementRestatementComparer.Compare(retained, otherPeriod);
        mismatched.Should().Throw<ArgumentException>().WithMessage("*same fund, class, currency and period*");
    }

    [Fact]
    public void DistributionExhaustingNav_HasKnownZeroClosingValue()
    {
        var allocation = FundUnitDistributionCalculator.Allocate(new FundUnitDistributionRequest(
            "synthetic-fund", "class-a", "dist-all", "USD", new(2026, 12, 15), new(2026, 12, 22), 1_320_000m,
            Register, NetAssetsAtRecordDate: 1_320_000m));
        allocation.NavPerUnitAfter.Should().Be(0m);

        var statement = FundInvestorUnitStatementBuilder.Build(Request(10m, allocation.NavPerUnitAfter) with
        {
            Distributions = allocation.Lines.Select(line => new FundInvestorDistributionEntitlement(
                allocation.DistributionId, line.InvestorId, allocation.RecordDate, line.Amount)).ToArray(),
        });

        statement.Status.Should().Be(FundInvestorUnitStatementStatus.Complete);
        statement.ClassClosingValue.Should().Be(0m);
        // Full payout less opening capital and net subscriptions: 1,320,000 − 1,000,000 − 310,000 + 110,000.
        statement.Lines.Sum(line => line.InvestmentResult).Should().Be(120_000m);
        var negative = () => FundInvestorUnitStatementBuilder.Build(Request(10m, -1m));
        negative.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void DistributionAllocation_FeedsTheStatementEndToEnd()
    {
        // The record-date allocation produces the entitlements the statement adds back.
        var allocation = FundUnitDistributionCalculator.Allocate(new FundUnitDistributionRequest(
            "synthetic-fund", "class-a", "dist-1", "USD", new(2026, 12, 15), new(2026, 12, 22), 12_000m, Register,
            NetAssetsAtRecordDate: 1_320_000m));
        allocation.NavPerUnitAfter.Should().Be(10.9m);

        var statement = FundInvestorUnitStatementBuilder.Build(Request(10m, allocation.NavPerUnitAfter) with
        {
            Distributions = allocation.Lines.Select(line => new FundInvestorDistributionEntitlement(
                allocation.DistributionId, line.InvestorId, allocation.RecordDate, line.Amount)).ToArray(),
        });

        statement.Lines.Select(line => (line.InvestorId, line.Distributions, line.InvestmentResult))
            .Should().Equal(("investor-a", 9_000m, 100_000m), ("investor-b", 2_000m, 20_000m), ("investor-c", 1_000m, 0m));
        statement.ClassClosingValue.Should().Be(1_308_000m, "1,320,000 less the 12,000 payable");
        statement.ClosingValuationResidual.Should().Be(0m);
    }

    private static FundInvestorUnitStatementRequest Request(decimal? openingNav, decimal? closingNav) =>
        new("synthetic-fund", "class-a", "USD", PeriodStart, PeriodEnd, openingNav, closingNav, Register);
}
