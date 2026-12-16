using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Risk.Scenarios;
using Xunit;

namespace Meridian.Tests.Risk;

/// <summary>
/// Minimum-cure reverse stress and hypothetical proposal previews. Every expected figure is worked
/// by hand in the comment beside it from the stated inputs; none is produced by calling the model.
/// </summary>
public sealed class MarginStressCureAndProposalTests
{
    // 150,000 of XYZ financed by a 50,000 margin loan; equity 100,000; Reg T 25% long maintenance.
    private static MarginStressBaselineDto Leveraged(decimal? loan = 50_000m) => Baseline(
        "RegulationT", equity: 100_000m, cash: -50_000m, loan: loan, Linear("XYZ", 1_000m, 150_000m));

    [Fact]
    public void Cure_SixtyPercentFallWithoutFinancing_SolvesDepositAndProRataSaleExactly()
    {
        var result = LinearAccountStressModel.Evaluate(Leveraged(), Scenario("Equity -60%", -60m));

        // XYZ 60,000; equity 10,000; maintenance 15,000; headroom -5,000.
        result.StressedModeledHeadroom.Should().Be(-5_000m);
        var cure = result.Cure!;
        cure.Basis.Should().Be("BeforeFinancing", "no financing rate was assumed");
        cure.HeadroomDeficit.Should().Be(5_000m);
        // Cash has no maintenance, so a 5,000 deposit restores zero headroom.
        cure.CashDepositToRestoreHeadroom.Should().Be(5_000m);
        // Each sold dollar of XYZ avoids its 0.60 loss and 0.40 x 25% = 0.10 maintenance: G = -105,000.
        // k = 5,000 / 105,000 = 4.761905%; 150,000 x k = 7,142.86.
        cure.LongReductionStatus.Should().Be("Solved");
        cure.ProRataLongReductionPercent.Should().Be(4.761905m);
        cure.LongValueToSell.Should().Be(7_142.86m);
    }

    [Fact]
    public void Cure_SixtyPercentFallWithTenPercentFinancingForAYear_IncludesTheLoanReductionInBothCures()
    {
        var scenario = Scenario("Equity -60%, 10% financing", -60m) with
        {
            BaseFinancingRatePercent = 5m,
            StressedFinancingRatePercent = 10m,
            HorizonDays = 365,
            DayCountBasis = 365
        };

        var result = LinearAccountStressModel.Evaluate(Leveraged(), scenario);

        // Interest 50,000 x 10% = 5,000; headroom after financing -5,000 - 5,000 = -10,000.
        result.StressedHeadroomAfterFinancing.Should().Be(-10_000m);
        var cure = result.Cure!;
        cure.Basis.Should().Be("AfterFinancing");
        cure.HeadroomDeficit.Should().Be(10_000m);
        // Deposit D repays the loan: -5,000 + D - (50,000 - D) x 0.1 = 0 -> D = 10,000 / 1.1 = 9,090.91.
        cure.CashDepositToRestoreHeadroom.Should().Be(9_090.91m);
        // Sale k: -5,000 + 105,000k - (50,000 - 150,000k) x 0.1 = 0 -> k = 10,000 / 120,000 = 8.3333...%,
        // reported rounded up to 8.333334% so applying it cures; 150,000 x 8.333334% = 12,500.001 -> 12,500.01.
        cure.ProRataLongReductionPercent.Should().Be(8.333334m);
        cure.LongValueToSell.Should().Be(12_500.01m);
    }

    [Fact]
    public void Cure_DepositLargerThanTheLoan_SwitchesToTheNoFinancingPiece()
    {
        var scenario = Scenario("Equity -60%, 10% financing", -60m) with
        {
            StressedFinancingRatePercent = 10m,
            HorizonDays = 365,
            DayCountBasis = 365
        };

        // Only reported equity and the loan are read: a 2,000 loan costs 200 over the year.
        var cure = LinearAccountStressModel.Evaluate(Leveraged(loan: 2_000m), scenario).Cure!;

        cure.HeadroomDeficit.Should().Be(5_200m);
        // On the loan piece D = (200 + 5,000) / 1.1 = 4,727.27 > 2,000, so the loan is fully repaid and D = 5,000.
        cure.CashDepositToRestoreHeadroom.Should().Be(5_000m);
        // Loan piece k = 5,200 / 120,000 sells 6,500 > 2,000; beyond it k = 5,000 / 105,000 = 4.761905%.
        cure.ProRataLongReductionPercent.Should().Be(4.761905m);
    }

    [Fact]
    public void Cure_FinancingFactorOfMinusOne_StillSolvesTheRepaidLoanPiece()
    {
        // Long 200,000, short -100,000, loan 50,000, equity 50,000; no price change.
        var baseline = Baseline("RegulationT", equity: 50_000m, cash: -50_000m, loan: 50_000m,
            Linear("XYZ", 2_000m, 200_000m), Linear("ABC", -1_000m, -100_000m));
        // -10% for 3,600 days on a 360 basis: f = -0.1 x 10 = -1.
        var scenario = Scenario("Negative rates", 0m) with { StressedFinancingRatePercent = -10m, HorizonDays = 3_600, DayCountBasis = 360 };

        var result = LinearAccountStressModel.Evaluate(baseline, scenario);

        // Maintenance 200,000 x 25% + 100,000 x 130% = 180,000; headroom -130,000; after financing -130,000 + 50,000 = -80,000.
        result.StressedHeadroomAfterFinancing.Should().Be(-80_000m);
        // The loan piece has slope 1 + f = 0, so it cannot reach zero. A 130,000 deposit repays the loan
        // (no financing left) and restores exactly zero headroom.
        result.Cure!.CashDepositToRestoreHeadroom.Should().Be(130_000m);
    }

    [Fact]
    public void Cure_ReportedAmountsAppliedToAVeryLargeAccount_StillCloseTheDeficit()
    {
        // The -60% / 10% fixture scaled by 1,000,000: XYZ 150 billion, loan 50 billion, equity 100 billion.
        var baseline = Baseline("RegulationT", equity: 100_000_000_000m, cash: -50_000_000_000m, loan: 50_000_000_000m,
            Linear("XYZ", 1_000_000_000m, 150_000_000_000m));
        var scenario = Scenario("Equity -60%, 10% financing", -60m) with { StressedFinancingRatePercent = 10m, HorizonDays = 365, DayCountBasis = 365 };
        var current = Current(baseline, scenario);
        var cure = current.Single().Accounts.Single().Cure!;

        // Exact k is 8 1/3%; rounding it to the nearest 8.333333% would leave about -400 of headroom here.
        cure.ProRataLongReductionPercent.Should().Be(8.333334m);
        cure.LongValueToSell.Should().Be(12_500_001_000m, "150 billion x 8.333334%, the sale the reported percentage describes");
        var trimmed = MarginStressProposalModel.Evaluate(baseline,
                Proposal("Trim", new MarginStressAdjustmentDto(MarginStressAdjustmentKinds.ReducePosition, Symbol: "XYZ", ReducePercent: cure.ProRataLongReductionPercent!.Value)), current)
            .Comparisons.Single().Proposed;
        trimmed.StressedHeadroomAfterFinancing.Should().BeGreaterThanOrEqualTo(0m);
        var deposited = MarginStressProposalModel.Evaluate(baseline,
                Proposal("Deposit", Cash(MarginStressAdjustmentKinds.CashDeposit, cure.CashDepositToRestoreHeadroom!.Value)), current)
            .Comparisons.Single().Proposed;
        deposited.StressedHeadroomAfterFinancing.Should().BeGreaterThanOrEqualTo(0m);
    }

    [Fact]
    public void Cure_OnlyCuringSaleRepaysTheLoanExactly_ReportsThatNoSixDecimalPercentageCures()
    {
        // Long 150 billion, short -56.25 billion, loan 50 billion, equity 43.75 billion.
        var baseline = Baseline("RegulationT", equity: 43_750_000_000m, cash: -50_000_000_000m, loan: 50_000_000_000m,
            Linear("XYZ", 1_000_000_000m, 150_000_000_000m), Linear("ABC", -562_500_000m, -56_250_000_000m));
        // Long +50%, short unchanged; 25% long and 100% short maintenance; 20% financing for a year.
        var scenario = Scenario("Long rally, 20% financing", 50m) with
        {
            SymbolShocks = [new MarginStressSymbolShockDto("ABC", 0m)],
            LongMaintenanceRatePercent = 25m,
            ShortMaintenanceRatePercent = 100m,
            StressedFinancingRatePercent = 20m,
            HorizonDays = 365,
            DayCountBasis = 365
        };

        var result = LinearAccountStressModel.Evaluate(baseline, scenario);

        // Equity 43.75 + 75 = 118.75 bn; maintenance 225 x 25% + 56.25 x 100% = 112.5 bn; headroom 6.25 bn;
        // financing 50 x 20% = 10 bn; after financing -3.75 bn.
        result.StressedHeadroomAfterFinancing.Should().Be(-3_750_000_000m);
        // Each long contributes G = 75 - 56.25 = +18.75 bn, so selling longs helps only through the loan:
        // k = (10 - 6.25) / (150 x 0.2 - 18.75) = 1/3, which repays exactly the 50 bn loan. 33.333334% oversells
        // (-125) and 33.333333% undersells, so no six-decimal percentage cures.
        result.Cure!.LongReductionStatus.Should().Be("PrecisionUnrepresentable");
        result.Cure.ProRataLongReductionPercent.Should().BeNull();
        result.Cure.LongValueToSell.Should().BeNull();
        result.Cure.CashDepositToRestoreHeadroom.Should().NotBeNull("a deposit still cures");
    }

    [Fact]
    public void Cure_ScenarioWithSpareHeadroom_ReportsNoDeficitAsZeroNotUnavailable()
    {
        var cure = LinearAccountStressModel.Evaluate(Leveraged(), Scenario("Equity -20%", -20m)).Cure!;

        cure.LongReductionStatus.Should().Be("NoDeficit");
        cure.HeadroomDeficit.Should().Be(0m);
        cure.CashDepositToRestoreHeadroom.Should().Be(0m);
        cure.ProRataLongReductionPercent.Should().Be(0m);
    }

    [Fact]
    public void Cure_ShortSqueezeInAShortOnlyAccount_NeedsCashAndHasNoLongsToSell()
    {
        // Short 20,000 of ABC with 60,000 cash: equity 40,000. ABC doubles: short -40,000, equity 20,000.
        var baseline = Baseline("RegulationT", equity: 40_000m, cash: 60_000m, loan: null, Linear("ABC", -200m, -20_000m));

        var result = LinearAccountStressModel.Evaluate(baseline, Scenario("Squeeze", 100m));

        // Maintenance 40,000 x 130% = 52,000; headroom 20,000 - 52,000 = -32,000.
        result.StressedModeledHeadroom.Should().Be(-32_000m);
        result.Cure!.CashDepositToRestoreHeadroom.Should().Be(32_000m);
        result.Cure.LongReductionStatus.Should().Be("NoLinearLongs");
        result.Cure.ProRataLongReductionPercent.Should().BeNull();
    }

    [Fact]
    public void Cure_ShortLossLargerThanAllLongs_ReportsThatSellingEveryLongIsNotEnough()
    {
        // Long XYZ 50,000, short ABC -30,000, equity 20,000. XYZ -10% (45,000); ABC +50% (-45,000).
        var baseline = Baseline("RegulationT", equity: 20_000m, cash: 0m, loan: null,
            Linear("XYZ", 500m, 50_000m), Linear("ABC", -300m, -30_000m));
        var scenario = Scenario("Pair blows out", -10m) with { SymbolShocks = [new MarginStressSymbolShockDto("ABC", 50m)] };

        var result = LinearAccountStressModel.Evaluate(baseline, scenario);

        // Equity 20,000 - 5,000 - 15,000 = 0; maintenance 45,000 x 25% + 45,000 x 130% = 69,750.
        result.StressedModeledHeadroom.Should().Be(-69_750m);
        result.Cure!.CashDepositToRestoreHeadroom.Should().Be(69_750m);
        // Selling all XYZ recovers only 5,000 + 11,250 = 16,250: k = 69,750 / 16,250 > 1.
        result.Cure.LongReductionStatus.Should().Be("ExceedsLongHoldings");
        result.Cure.ProRataLongReductionPercent.Should().BeNull();
        result.Cure.LongValueToSell.Should().BeNull();
    }

    [Fact]
    public void Cure_RallyWhereLongsAddMaintenanceFasterThanValue_ReportsThatSellingLongsDoesNotHelp()
    {
        // Long 10,000, short -50,000, cash 80,000: equity 40,000. Everything +50%.
        var baseline = Baseline("RegulationT", equity: 40_000m, cash: 80_000m, loan: null,
            Linear("XYZ", 100m, 10_000m), Linear("ABC", -500m, -50_000m));
        var scenario = Scenario("Rally", 50m) with { LongMaintenanceRatePercent = 40m };

        var result = LinearAccountStressModel.Evaluate(baseline, scenario);

        // Equity 40,000 + 5,000 - 25,000 = 20,000; maintenance 15,000 x 40% + 75,000 x 130% = 103,500.
        result.StressedModeledHeadroom.Should().Be(-83_500m);
        // XYZ adds 5,000 value but 15,000 x 40% = 6,000 maintenance: G = -1,000, so selling helps only a little
        // and k = 83,500 / 1,000 is far above 1.
        result.Cure!.LongReductionStatus.Should().Be("ExceedsLongHoldings");

        var lowMaintenance = LinearAccountStressModel.Evaluate(baseline, scenario with { LongMaintenanceRatePercent = 25m });
        // G = 5,000 - 15,000 x 25% = +1,250: selling longs lowers headroom, so no fraction solves it.
        lowMaintenance.Cure!.LongReductionStatus.Should().Be("ReductionDoesNotHelp");
        lowMaintenance.Cure.CashDepositToRestoreHeadroom.Should().Be(81_250m, "20,000 - (3,750 + 97,500) = -81,250");
    }

    [Fact]
    public void Cure_UnvaluedPosition_LeavesTheCureUnavailableRatherThanZero()
    {
        var baseline = Baseline("RegulationT", equity: 100_000m, cash: -50_000m, loan: 50_000m,
            Linear("XYZ", 1_000m, 150_000m), new MarginStressBaselinePositionDto("ODD", 10m, null, "USD", MarginStressPositionTreatments.Unvalued));

        var cure = LinearAccountStressModel.Evaluate(baseline, Scenario("Equity -60%", -60m)).Cure!;

        cure.Basis.Should().Be("Unavailable");
        cure.CashDepositToRestoreHeadroom.Should().BeNull();
        cure.LongReductionStatus.Should().Be("Unavailable");
    }

    [Fact]
    public void Proposal_DepositTenThousand_ImprovesHeadroomAndCutsFinancingAgainstTheSameScenario()
    {
        var baseline = Leveraged();
        var scenario = Scenario("Equity -20%, 7.5% financing", -20m) with
        {
            BaseFinancingRatePercent = 5m,
            StressedFinancingRatePercent = 7.5m,
            HorizonDays = 365,
            DayCountBasis = 365
        };
        var current = Current(baseline, scenario);
        var proposal = Proposal("Deposit 10k", Cash(MarginStressAdjustmentKinds.CashDeposit, 10_000m));

        var result = MarginStressProposalModel.Evaluate(baseline, proposal, current);

        // Equity 110,000; loan 40,000. Stressed: equity 80,000, maintenance 30,000, headroom 50,000 (was 40,000).
        result.AdjustedBaseline.ReportedEquity.Should().Be(110_000m);
        result.AdjustedBaseline.ProviderMarginLoan.Should().Be(40_000m);
        result.AdjustedBaseline.ProviderMaintenanceMargin.Should().BeNull("provider figures describe the reported account only");
        result.SourceFingerprint.Should().Be(baseline.Fingerprint);
        result.AdjustedBaseline.Fingerprint.Should().NotBe(baseline.Fingerprint);
        var comparison = result.Comparisons.Single();
        comparison.Proposed.StressedEquity.Should().Be(80_000m);
        comparison.StressedEquityChange.Should().Be(10_000m);
        comparison.StressedHeadroomChange.Should().Be(10_000m);
        // Interest 40,000 x 7.5% = 3,000 against 50,000 x 7.5% = 3,750.
        comparison.StressedFinancingCostChange.Should().Be(-750m);
        comparison.HeadroomAfterFinancingChange.Should().Be(10_750m);
        // Uniform move: 72,500 / 112,500 = 64.444444% against 62,500 / 112,500 = 55.555556%.
        comparison.Proposed.UniformPriceChangeToZeroHeadroomPercent.Should().Be(-64.444444m);
        comparison.UniformMoveToZeroHeadroomChangePoints.Should().Be(-8.888888m);
        result.AppliedAdjustments.Single().Should().Contain("repays 10,000.00 USD of the margin loan");
    }

    [Fact]
    public void Proposal_SellFortyPercentOfTheLeveragedLong_RepaysTheLoanAndLeavesEquityUnchanged()
    {
        var baseline = Leveraged();
        var scenario = Scenario("Equity -20%, 7.5% financing", -20m) with { StressedFinancingRatePercent = 7.5m, HorizonDays = 365, DayCountBasis = 365 };
        var proposal = Proposal("Trim XYZ", new MarginStressAdjustmentDto(MarginStressAdjustmentKinds.ReducePosition, Symbol: "xyz", ReducePercent: 40m));

        var result = MarginStressProposalModel.Evaluate(baseline, proposal, Current(baseline, scenario));

        // Sell 60,000 at reported value: XYZ 90,000 (600 shares); the 50,000 loan is repaid and 10,000 stays as cash.
        result.AdjustedBaseline.ReportedEquity.Should().Be(100_000m, "a sale at reported value does not change equity");
        result.AdjustedBaseline.ProviderMarginLoan.Should().Be(0m);
        result.AdjustedBaseline.ReportedCash.Should().Be(10_000m);
        result.AdjustedBaseline.Positions.Single().Should().Match<MarginStressBaselinePositionDto>(p => p.MarketValue == 90_000m && p.Quantity == 600m);
        // Stressed XYZ 72,000; equity 82,000; maintenance 18,000; headroom 64,000 against 40,000.
        var comparison = result.Comparisons.Single();
        comparison.Proposed.StressedModeledHeadroom.Should().Be(64_000m);
        comparison.StressedHeadroomChange.Should().Be(24_000m);
        comparison.StressedFinancingCostChange.Should().Be(-3_750m);
        baseline.Positions.Single().MarketValue.Should().Be(150_000m, "the source baseline is never changed");
    }

    [Fact]
    public void Proposal_BuyFiftyThousandOnMargin_AssumesBorrowingAndRaisesStressedExposure()
    {
        var baseline = Leveraged();
        var scenario = Scenario("Equity -20%, 7.5% financing", -20m) with { StressedFinancingRatePercent = 7.5m, HorizonDays = 365, DayCountBasis = 365 };
        var proposal = Proposal("Add ABC", new MarginStressAdjustmentDto(MarginStressAdjustmentKinds.AddPosition, Amount: 50_000m, Symbol: "ABC"));

        var result = MarginStressProposalModel.Evaluate(baseline, proposal, Current(baseline, scenario));

        // Reported cash is a debit, so all 50,000 is borrowed: loan 100,000.
        result.AdjustedBaseline.ProviderMarginLoan.Should().Be(100_000m);
        result.Warnings.Should().Contain(w => w.Contains("assumes 50,000.00 USD of additional margin borrowing"));
        // Stressed: XYZ 120,000 + ABC 40,000; equity 60,000; maintenance 40,000; headroom 20,000 against 40,000.
        var comparison = result.Comparisons.Single();
        comparison.Proposed.StressedEquity.Should().Be(60_000m);
        comparison.StressedHeadroomChange.Should().Be(-20_000m);
        // Interest 100,000 x 7.5% = 7,500 against 3,750.
        comparison.StressedFinancingCostChange.Should().Be(3_750m);
    }

    [Fact]
    public void Proposal_ShortThenFullCover_UsesTheShortProceedsInsteadOfBorrowing()
    {
        // Reported cash is a 50,000 debit; short 10,000 of ABC, then cover all of it.
        var baseline = Leveraged();
        var proposal = Proposal("Round trip",
            new MarginStressAdjustmentDto(MarginStressAdjustmentKinds.AddPosition, Amount: -10_000m, Symbol: "ABC"),
            new MarginStressAdjustmentDto(MarginStressAdjustmentKinds.ReducePosition, Symbol: "ABC", ReducePercent: 100m));

        var (adjusted, _, warnings) = MarginStressProposalModel.Apply(baseline, proposal);

        // The 10,000 short proceeds pay for the cover: cash, loan and positions return to the baseline.
        adjusted.ProviderMarginLoan.Should().Be(50_000m, "an equity-neutral round trip invents no debt");
        adjusted.ReportedCash.Should().Be(-50_000m);
        adjusted.ReportedEquity.Should().Be(100_000m);
        adjusted.Positions.Should().ContainSingle(p => p.Symbol == "XYZ");
        warnings.Should().NotContain(w => w.Contains("additional margin borrowing"));
    }

    [Fact]
    public void Proposal_WithdrawalFromACashAccountBeyondItsCash_IsRefusedRatherThanAssumedBorrowed()
    {
        var baseline = Baseline("Cash", equity: 30_000m, cash: 10_000m, loan: 0m, Linear("XYZ", 200m, 20_000m));
        var proposal = Proposal("Take 15k", Cash(MarginStressAdjustmentKinds.CashWithdrawal, 15_000m));

        var act = () => MarginStressProposalModel.Apply(baseline, proposal);

        act.Should().Throw<ArgumentException>().WithMessage("*cash account cannot borrow*");
    }

    [Theory]
    [InlineData("NOPE", "*not a position*")]
    [InlineData("AAPL  261218C00200000", "*not revalued*")]
    public void Proposal_ReducingAPositionTheModelCannotRevalue_IsRefused(string symbol, string message)
    {
        var baseline = Baseline("RegulationT", equity: 100_000m, cash: -50_000m, loan: 50_000m,
            Linear("XYZ", 1_000m, 150_000m),
            new MarginStressBaselinePositionDto("AAPL  261218C00200000", 1m, 1_500m, "USD", MarginStressPositionTreatments.OptionNotModeled));
        var proposal = Proposal("Bad", new MarginStressAdjustmentDto(MarginStressAdjustmentKinds.ReducePosition, Symbol: symbol, ReducePercent: 50m));

        var act = () => MarginStressProposalModel.Apply(baseline, proposal);

        act.Should().Throw<ArgumentException>().WithMessage(message);
    }

    [Fact]
    public void Validate_RejectsMalformedAdjustmentsWithoutApplyingAnything()
    {
        var proposal = new MarginStressProposalDto("Bad", "ib-flex", "U1",
        [
            new MarginStressAdjustmentDto(MarginStressAdjustmentKinds.CashDeposit, Amount: -1m),
            new MarginStressAdjustmentDto(MarginStressAdjustmentKinds.ReducePosition, Symbol: "XYZ", ReducePercent: 150m),
            new MarginStressAdjustmentDto(MarginStressAdjustmentKinds.AddPosition, Amount: 0m, Symbol: "ABC"),
            new MarginStressAdjustmentDto("Liquidate", Amount: 1m)
        ]);

        var errors = MarginStressProposalModel.Validate(proposal);

        errors.Should().HaveCount(4);
        errors.Should().Contain(e => e.Contains("kind must be one of"));
    }

    [Fact]
    public void Proposal_DepositEqualToTheSolvedCure_BringsHeadroomAfterFinancingToZero()
    {
        // Property: the cure deposit from the -60% / 10% scenario, applied as a proposal, closes the deficit.
        var baseline = Leveraged();
        var scenario = Scenario("Equity -60%, 10% financing", -60m) with { StressedFinancingRatePercent = 10m, HorizonDays = 365, DayCountBasis = 365 };
        var current = Current(baseline, scenario);
        var deposit = current.Single().Accounts.Single().Cure!.CashDepositToRestoreHeadroom!.Value;

        var proposed = MarginStressProposalModel.Evaluate(baseline, Proposal("Cure", Cash(MarginStressAdjustmentKinds.CashDeposit, deposit)), current)
            .Comparisons.Single().Proposed;

        proposed.StressedHeadroomAfterFinancing.Should().BeApproximately(0m, 0.01m);
        proposed.Cure!.LongReductionStatus.Should().Be("NoDeficit");
        // The same holds for the solved pro-rata sale (8.333334% of XYZ, proceeds repaying the loan).
        var percent = current.Single().Accounts.Single().Cure!.ProRataLongReductionPercent!.Value;
        var trimmed = MarginStressProposalModel.Evaluate(baseline,
                Proposal("Trim", new MarginStressAdjustmentDto(MarginStressAdjustmentKinds.ReducePosition, Symbol: "XYZ", ReducePercent: percent)), current)
            .Comparisons.Single().Proposed;
        trimmed.StressedHeadroomAfterFinancing.Should().BeApproximately(0m, 0.01m);
    }

    private static IReadOnlyList<MarginStressScenarioResultDto> Current(MarginStressBaselineDto baseline, MarginStressScenarioDto scenario)
    {
        var account = LinearAccountStressModel.Evaluate(baseline, scenario);
        return [new MarginStressScenarioResultDto(scenario, [account], LinearAccountStressModel.TotalByCurrency([account]))];
    }

    private static MarginStressProposalDto Proposal(string name, params MarginStressAdjustmentDto[] adjustments)
        => new(name, "ib-flex", "U1", adjustments);

    private static MarginStressAdjustmentDto Cash(string kind, decimal amount) => new(kind, Amount: amount);

    private static MarginStressScenarioDto Scenario(string name, decimal change) => new(name, change);

    private static MarginStressBaselinePositionDto Linear(string symbol, decimal quantity, decimal value)
        => new(symbol, quantity, value, "USD", MarginStressPositionTreatments.Linear);

    private static MarginStressBaselineDto Baseline(
        string regime, decimal equity, decimal cash, decimal? loan, params MarginStressBaselinePositionDto[] positions)
    {
        var baseline = new MarginStressBaselineDto(
            ProviderId: "ib-flex",
            AccountId: "U1",
            Currency: "USD",
            AsOf: new DateTimeOffset(2026, 12, 4, 21, 0, 0, TimeSpan.Zero),
            EvidencePath: "reconciliation/statement-connector-imports/ib/canonical-evidence.json",
            MarginRegime: regime,
            ReportedEquity: equity,
            ReportedCash: cash,
            ProviderMarginLoan: loan,
            Positions: positions,
            Fingerprint: string.Empty);
        return baseline with { Fingerprint = LinearAccountStressModel.ComputeFingerprint(baseline) };
    }
}
