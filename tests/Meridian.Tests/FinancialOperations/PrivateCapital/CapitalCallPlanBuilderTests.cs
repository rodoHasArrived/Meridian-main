using FluentAssertions;
using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.PrivateCapital;
using Meridian.Ledger;
using Xunit;

namespace Meridian.Tests.FinancialOperations.PrivateCapital;

public sealed class CapitalCallPlanBuilderTests
{
    private static CommitmentRollForward RollForward(string investor, decimal total, decimal called)
    {
        var commitment = new InvestorCommitment(
            $"commitment:fund-a:{investor}:1",
            "fund-a",
            null,
            $"ca:{investor}",
            investor,
            "USD",
            total,
            new DateOnly(2026, 1, 1),
            new DateOnly(2031, 1, 1),
            CommitmentStatus.Active);
        var events = called > 0m
            ? new[] { new CommitmentActivityEvent("seed", ManualJournalEntryTypeDto.CapitalCall, new DateOnly(2026, 1, 2), called) }
            : [];
        return CommitmentRollForwardCalculator.Build(commitment, events);
    }

    [Fact]
    public void ProRataByUncalled_AllocatesFullAmountAcrossLps()
    {
        var request = new CapitalCallPlanRequest(
            "call-2026Q2",
            "fund-a",
            3_000_000m,
            new DateOnly(2026, 4, 1),
            new DateOnly(2026, 4, 15),
            [RollForward("lp-1", 10_000_000m, 0m), RollForward("lp-2", 5_000_000m, 0m)]);

        var plan = CapitalCallPlanBuilder.Build(request);

        plan.IsExecutable.Should().BeTrue();
        plan.AllocatedAmount.Should().Be(3_000_000m);
        plan.Lines.Single(line => line.Commitment.InvestorId == "lp-1").CallAmount.Should().Be(2_000_000m);
        plan.Lines.Single(line => line.Commitment.InvestorId == "lp-2").CallAmount.Should().Be(1_000_000m);
    }

    [Fact]
    public void OverCapacity_IsFlaggedCriticalAndNotExecutable()
    {
        var request = new CapitalCallPlanRequest(
            "call-big",
            "fund-a",
            20_000_000m,
            new DateOnly(2026, 4, 1),
            new DateOnly(2026, 4, 15),
            [RollForward("lp-1", 10_000_000m, 0m)]);

        var plan = CapitalCallPlanBuilder.Build(request);

        plan.IsExecutable.Should().BeFalse();
        plan.ValidationIssues.Should().Contain(issue =>
            issue.Code == "private-capital.capital-call-exceeds-uncalled");
    }

    [Fact]
    public void PartiallyCalledLp_IsCappedAtRemainingUncalled()
    {
        // lp-1 has 1,000,000 uncalled; lp-2 has 5,000,000 uncalled. Call 5,000,000.
        var request = new CapitalCallPlanRequest(
            "call-2026Q3",
            "fund-a",
            5_000_000m,
            new DateOnly(2026, 7, 1),
            new DateOnly(2026, 7, 15),
            [RollForward("lp-1", 10_000_000m, 9_000_000m), RollForward("lp-2", 5_000_000m, 0m)]);

        var plan = CapitalCallPlanBuilder.Build(request);

        plan.IsExecutable.Should().BeTrue();
        plan.AllocatedAmount.Should().Be(5_000_000m);
        plan.Lines.Single(line => line.Commitment.InvestorId == "lp-1").CallAmount.Should().BeLessThanOrEqualTo(1_000_000m);
        plan.Lines.Sum(line => line.CallAmount).Should().Be(5_000_000m);
    }

    [Fact]
    public void InvalidRollForward_FailsClosed()
    {
        // An over-call leaves a Critical issue and !InvariantHolds even though uncalled stays positive.
        var commitment = new InvestorCommitment(
            "commitment:fund-a:lp-1:1", "fund-a", null, "ca:lp-1", "lp-1", "USD",
            10_000_000m, new DateOnly(2026, 1, 1), new DateOnly(2031, 1, 1), CommitmentStatus.Active);
        var overCalled = CommitmentRollForwardCalculator.Build(
            commitment,
            [new CommitmentActivityEvent("over", ManualJournalEntryTypeDto.CapitalCall, new DateOnly(2026, 1, 2), 12_000_000m)]);
        overCalled.InvariantHolds.Should().BeFalse();

        var request = new CapitalCallPlanRequest(
            "call-x", "fund-a", 1_000_000m, new DateOnly(2026, 4, 1), new DateOnly(2026, 4, 15), [overCalled]);

        var plan = CapitalCallPlanBuilder.Build(request);

        plan.IsExecutable.Should().BeFalse();
        plan.ValidationIssues.Should().Contain(issue =>
            issue.Code == "private-capital.capital-call-invariant-breach"
            && issue.Severity == AccountingConfigurationValidationSeverityDto.Critical);
    }

    [Fact]
    public void PlanLine_BuildsNoticedInstallment()
    {
        var request = new CapitalCallPlanRequest(
            "call-2026Q2",
            "fund-a",
            1_000_000m,
            new DateOnly(2026, 4, 1),
            new DateOnly(2026, 4, 15),
            [RollForward("lp-1", 10_000_000m, 0m)]);

        var line = CapitalCallPlanBuilder.Build(request).Lines.Single();
        var installment = line.BuildInstallment(request.NoticeDate, request.DueDate, sequence: 1);

        installment.Status.Should().Be(DrawdownInstallmentStatus.Noticed);
        installment.CallAmount.Should().Be(line.CallAmount);
        installment.DueDate.Should().Be(new DateOnly(2026, 4, 15));
    }

    private static CommitmentRollForward RollForwardIn(string currency, string investor, decimal total)
        => CommitmentRollForwardCalculator.Build(
            new InvestorCommitment(
                $"commitment:fund-a:{investor}:1",
                "fund-a",
                null,
                $"ca:{investor}",
                investor,
                currency,
                total,
                new DateOnly(2026, 1, 1),
                new DateOnly(2031, 1, 1),
                CommitmentStatus.Active),
            []);

    private static CapitalCallPlanRequest EqualThreeWayCall(string currency, decimal amount, decimal commitmentEach)
        => new(
            "call-three-way",
            "fund-a",
            amount,
            new DateOnly(2026, 4, 1),
            new DateOnly(2026, 4, 15),
            [
                RollForwardIn(currency, "lp-1", commitmentEach),
                RollForwardIn(currency, "lp-2", commitmentEach),
                RollForwardIn(currency, "lp-3", commitmentEach)
            ]);

    // Independent expectations: an equal three-way split of a total that does not divide evenly in
    // the currency's minor unit leaves one minor unit of residual, which the documented policy (the
    // last open investor takes the residual) assigns deterministically to lp-3.
    //   USD 100.00     -> 33.33 / 33.33 / 33.34
    //   JPY 1,000,000  -> 333,333 / 333,333 / 333,334   (whole yen; was 333,333.33 / .33 / .34)
    //   KWD 1.000      -> 0.333 / 0.333 / 0.334         (fils; was 0.33 / 0.33 / 0.34)
    [Theory]
    [InlineData("USD", "100", "33.33", "33.34")]
    [InlineData("JPY", "1000000", "333333", "333334")]
    [InlineData("jpy", "1000000", "333333", "333334")]
    [InlineData("KWD", "1.000", "0.333", "0.334")]
    public void EqualSplit_RoundsEachNoticeToTheCallCurrencyMinorUnitAndConservesTheTotal(
        string currency, string amount, string share, string lastShare)
    {
        var total = decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture);
        var plan = CapitalCallPlanBuilder.Build(EqualThreeWayCall(currency, total, 10_000_000m));

        plan.IsExecutable.Should().BeTrue();
        plan.Lines.Sum(static line => line.CallAmount).Should().Be(total, "allocation neither loses nor creates money");
        var byInvestor = plan.Lines.ToDictionary(static line => line.Commitment.InvestorId, static line => line.CallAmount);
        byInvestor["lp-1"].Should().Be(decimal.Parse(share, System.Globalization.CultureInfo.InvariantCulture));
        byInvestor["lp-2"].Should().Be(decimal.Parse(share, System.Globalization.CultureInfo.InvariantCulture));
        byInvestor["lp-3"].Should().Be(decimal.Parse(lastShare, System.Globalization.CultureInfo.InvariantCulture));
        var precision = CurrencyMinorUnits.GetPrecision(currency);
        plan.Lines.Should().OnlyContain(line => decimal.Round(line.CallAmount, precision) == line.CallAmount,
            "every notice must be payable in the currency's minor unit");
    }

    [Theory]
    [InlineData("JPY", "1000.5")]
    [InlineData("USD", "100.005")]
    [InlineData("KWD", "1.0005")]
    public void AmountFinerThanTheCurrencyMinorUnit_IsRejectedRatherThanPushedOntoTheLastInvestor(string currency, string amount)
    {
        var act = () => EqualThreeWayCall(currency, decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture), 10_000_000m);

        act.Should().Throw<ArgumentException>().WithParameterName("amountToCall");
    }
}
