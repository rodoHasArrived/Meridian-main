using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Risk.Scenarios;
using Xunit;

namespace Meridian.Tests.Risk;

/// <summary>
/// Hypothetical account stress. Every expected figure below is worked by hand in the comment
/// beside it; none is produced by calling the model.
/// </summary>
public sealed class LinearAccountStressModelTests
{
    [Fact]
    public void Evaluate_LeveragedEquityFallsTwentyPercent_LoanIsUnchangedAndEquityLosesThirtyPercent()
    {
        // 150,000 of stock financed by a 50,000 margin loan: equity 100,000.
        var baseline = Baseline("RegulationT", equity: 100_000m, cash: -50_000m, loan: 50_000m,
            Linear("XYZ", 1_000m, 150_000m));

        var result = LinearAccountStressModel.Evaluate(baseline, Scenario("Equity -20%", -20m));

        // 150,000 x 0.8 = 120,000; equity 120,000 - 50,000 = 70,000; loss 30,000 = 30% of 100,000.
        result.Positions.Single().StressedMarketValue.Should().Be(120_000m);
        result.StressedEquity.Should().Be(70_000m);
        result.EquityChange.Should().Be(-30_000m);
        result.EquityChangePercent.Should().Be(-30m);
        result.MarginLoan.Should().Be(50_000m, "an asset loss does not reduce what is owed");
        // Reg T long maintenance 25%: 37,500 -> 30,000; headroom 62,500 -> 40,000.
        result.BaselineModeledMaintenance.Should().Be(37_500m);
        result.StressedModeledMaintenance.Should().Be(30_000m);
        result.BaselineModeledHeadroom.Should().Be(62_500m);
        result.StressedModeledHeadroom.Should().Be(40_000m);
        result.ModeledBreach.Should().BeFalse();
        // Gross leverage 150,000 / 100,000 = 1.5 -> 120,000 / 70,000 = 1.7143.
        result.BaselineGrossLeverage.Should().Be(1.5m);
        result.StressedGrossLeverage.Should().Be(1.7143m);
        result.Coverage.Should().Be("Complete");
        // Reverse: 62,500 + m(150,000 - 37,500) = 0 -> m = -0.5555...
        result.ReverseStressStatus.Should().Be("BreachOnUniformFall");
        result.UniformPriceChangeToZeroHeadroomPercent.Should().Be(-55.555556m);
    }

    [Fact]
    public void Evaluate_ThirtyPercentMaintenanceAssumption_SolvesTheModeledThresholdAtFiftyTwoPointFourPercentFall()
    {
        var baseline = Baseline("RegulationT", equity: 100_000m, cash: -50_000m, loan: 50_000m,
            Linear("XYZ", 1_000m, 150_000m));
        var scenario = Scenario("30% maintenance", 0m) with { LongMaintenanceRatePercent = 30m };

        var result = LinearAccountStressModel.Evaluate(baseline, scenario);

        // Equity V - 50,000 equals 0.3V at V = 50,000 / 0.7 = 71,428.57, a fall of 1 - 71,428.57/150,000 = 52.380952%.
        result.UniformPriceChangeToZeroHeadroomPercent.Should().Be(-52.380952m);
        var thresholdValue = 150_000m * (1m + result.UniformPriceChangeToZeroHeadroomPercent!.Value / 100m);
        thresholdValue.Should().BeApproximately(71_428.57m, 0.01m);

        var atThreshold = LinearAccountStressModel.Evaluate(baseline, scenario with { EquityPriceChangePercent = -52.380952m });
        atThreshold.StressedModeledHeadroom.Should().BeApproximately(0m, 0.01m);
        var beyond = LinearAccountStressModel.Evaluate(baseline, scenario with { EquityPriceChangePercent = -53m });
        beyond.ModeledBreach.Should().BeTrue();
    }

    [Fact]
    public void Evaluate_FinancingRateRisesFromFiveToSevenAndAHalfPercent_AddsFiveThousandOverAYear()
    {
        var baseline = Baseline("RegulationT", equity: 300_000m, cash: -200_000m, loan: 200_000m,
            Linear("XYZ", 5_000m, 500_000m));
        var scenario = Scenario("Rates +250bp", 0m) with
        {
            BaseFinancingRatePercent = 5m,
            StressedFinancingRatePercent = 7.5m,
            HorizonDays = 365,
            DayCountBasis = 365
        };

        var result = LinearAccountStressModel.Evaluate(baseline, scenario);

        // 200,000 x 5% = 10,000; 200,000 x 7.5% = 15,000; increment 5,000.
        result.HorizonFinancingCostAtBaseRate.Should().Be(10_000m);
        result.HorizonFinancingCostAtStressedRate.Should().Be(15_000m);
        result.IncrementalFinancingCost.Should().Be(5_000m);
        result.MarginLoan.Should().Be(200_000m, "principal and interest are separate figures");
        // Headroom 300,000 - 125,000 = 175,000; after financing 160,000; break-even rate 175,000 / 200,000 = 87.5%.
        result.StressedModeledHeadroom.Should().Be(175_000m);
        result.StressedHeadroomAfterFinancing.Should().Be(160_000m);
        result.MaximumFinancingRatePercentBeforeZeroHeadroom.Should().Be(87.5m);
    }

    [Fact]
    public void Evaluate_FinancingOverThirtyDaysOnActual360_ProratesTheAnnualRate()
    {
        var baseline = Baseline("RegulationT", equity: 100_000m, cash: -36_000m, loan: 36_000m,
            Linear("XYZ", 100m, 136_000m));
        var scenario = Scenario("Rates", -10m) with { BaseFinancingRatePercent = 6m, StressedFinancingRatePercent = 8m };

        var result = LinearAccountStressModel.Evaluate(baseline, scenario);

        // 36,000 x 6% x 30/360 = 180; at 8% = 240.
        result.HorizonFinancingCostAtBaseRate.Should().Be(180m);
        result.HorizonFinancingCostAtStressedRate.Should().Be(240m);
        result.IncrementalFinancingCost.Should().Be(60m);
    }

    [Fact]
    public void Evaluate_NoReportedLoan_LeavesFinancingUnavailableInsteadOfZero()
    {
        var baseline = Baseline("RegulationT", equity: 10_000m, cash: 0m, loan: null, Linear("XYZ", 10m, 10_000m));

        var result = LinearAccountStressModel.Evaluate(baseline, Scenario("Rates", 0m) with { StressedFinancingRatePercent = 9m });

        result.MarginLoan.Should().BeNull();
        result.HorizonFinancingCostAtStressedRate.Should().BeNull();
        result.MaximumFinancingRatePercentBeforeZeroHeadroom.Should().BeNull();
        result.Warnings.Should().Contain(w => w.Contains("did not report a margin loan"));
    }

    [Fact]
    public void Evaluate_ShortPositionInARally_LosesAndBreachesOnAUniformRise()
    {
        // Short 10,000 of GME; cash 35,000 includes the short proceeds; equity 25,000.
        var baseline = Baseline("RegulationT", equity: 25_000m, cash: 35_000m, loan: null, Linear("GME", -100m, -10_000m));

        var rally = LinearAccountStressModel.Evaluate(baseline, Scenario("Rally", 50m));
        var fall = LinearAccountStressModel.Evaluate(baseline, Scenario("Fall", -30m));

        // Short marks to -15,000: loss 5,000, equity 20,000; maintenance 130% x 15,000 = 19,500.
        rally.StressedEquity.Should().Be(20_000m);
        rally.StressedModeledMaintenance.Should().Be(19_500m);
        rally.StressedModeledHeadroom.Should().Be(500m);
        // A fall helps the short: -7,000 mark, gain 3,000.
        fall.EquityChange.Should().Be(3_000m);
        // Reverse: 12,000 + m(-10,000 - 13,000) = 0 -> m = +0.52173913.
        rally.ReverseStressStatus.Should().Be("BreachOnUniformRise");
        rally.UniformPriceChangeToZeroHeadroomPercent.Should().Be(52.173913m);
    }

    [Fact]
    public void Evaluate_DollarNeutralBookWithShortMaintenanceOverride_RallyBreachesDespiteFlatEquity()
    {
        var baseline = Baseline("RegulationT", equity: 40_000m, cash: 40_000m, loan: 0m,
            Linear("LONG", 200m, 20_000m), Linear("SHORT", -200m, -20_000m));
        var scenario = Scenario("Uniform rally", 20m) with { ShortMaintenanceRatePercent = 150m };

        var result = LinearAccountStressModel.Evaluate(baseline, scenario);

        // Equal opposite price changes cancel, but both absolute maintenance requirements rise.
        result.Positions.Single(p => p.Symbol == "LONG").ValueChange.Should().Be(4_000m);
        result.Positions.Single(p => p.Symbol == "SHORT").ValueChange.Should().Be(-4_000m);
        result.StressedEquity.Should().Be(40_000m);
        // 25% long plus 150% short, applied to 20,000 per side, then 24,000 per side.
        result.BaselineModeledMaintenance.Should().Be(35_000m);
        result.StressedModeledMaintenance.Should().Be(42_000m);
        result.StressedModeledHeadroom.Should().Be(-2_000m);
        result.ModeledBreach.Should().BeTrue();
        // 35,000 x (1 + m) = 40,000 at m = 1/7.
        result.ReverseStressStatus.Should().Be("BreachOnUniformRise");
        result.UniformPriceChangeToZeroHeadroomPercent.Should().Be(14.285714m);
    }

    [Fact]
    public void Evaluate_SymbolOverride_ReplacesTheUniformChangeForThatSymbolOnly()
    {
        var baseline = Baseline("RegulationT", equity: 20_000m, cash: 0m, loan: null,
            Linear("AAA", 10m, 10_000m), Linear("BBB", 10m, 10_000m));
        var scenario = Scenario("Issuer shock", -10m) with { SymbolShocks = [new MarginStressSymbolShockDto("bbb", -50m)] };

        var result = LinearAccountStressModel.Evaluate(baseline, scenario);

        // AAA -1,000; BBB -5,000.
        result.Positions.Single(p => p.Symbol == "AAA").ValueChange.Should().Be(-1_000m);
        result.Positions.Single(p => p.Symbol == "BBB").ValueChange.Should().Be(-5_000m);
        result.EquityChange.Should().Be(-6_000m);
        result.Warnings.Should().Contain(w => w.Contains("ignores this scenario's symbol overrides"));
    }

    [Fact]
    public void Evaluate_PortfolioWithAnOptionAForeignPositionAndAnUnvaluedPosition_ReportsPartialCoverageWithoutZeroFilling()
    {
        var baseline = Baseline("RegulationT", equity: 20_000m, cash: 3_000m, loan: null,
            Linear("AAPL", 100m, 10_000m),
            Position("AAPL  250117C00150000", 1m, 2_000m, null, MarginStressPositionTreatments.OptionNotModeled),
            Position("BMW", 50m, 5_000m, "EUR", MarginStressPositionTreatments.ForeignCurrencyNotModeled),
            Position("ZZZ", 10m, null, null, MarginStressPositionTreatments.Unvalued));

        var result = LinearAccountStressModel.Evaluate(baseline, Scenario("Equity -10%", -10m));

        // Only AAPL is revalued: -1,000.
        result.StressedEquity.Should().Be(19_000m);
        result.Coverage.Should().Be("Partial");
        result.NotModeledPositionCount.Should().Be(3);
        result.NotModeledMarketValue.Should().Be(2_000m, "only the option is in the account currency; the EUR position is never added to USD figures");
        var unvalued = result.Positions.Single(p => p.Symbol == "ZZZ");
        unvalued.BaselineMarketValue.Should().BeNull("an unreported value is unknown, not zero");
        unvalued.StressedMarketValue.Should().BeNull();
        result.Positions.Single(p => p.Symbol.StartsWith("AAPL  ")).Should().Match<MarginStressPositionResultDto>(p =>
            p.Treatment == MarginStressPositionTreatments.OptionNotModeled && p.BaselineMarketValue == 2_000m && p.StressedMarketValue == null);
        result.StressedModeledMaintenance.Should().BeNull("the unvalued position's requirement is unknown");
        result.StressedModeledHeadroom.Should().BeNull();
        result.ModeledBreach.Should().BeNull();
        result.ReverseStressStatus.Should().Be("HeadroomUnavailable");
        result.StressedGrossLeverage.Should().BeNull();
    }

    [Fact]
    public void Evaluate_HeldPositionsKeepTheirBaselineRequirement()
    {
        var baseline = Baseline("RegulationT", equity: 20_000m, cash: 8_000m, loan: null,
            Linear("AAPL", 100m, 10_000m),
            Position("AAPL250117C00150000", 1m, 2_000m, null, MarginStressPositionTreatments.OptionNotModeled));

        var result = LinearAccountStressModel.Evaluate(baseline, Scenario("Equity -10%", -10m));

        // Maintenance: 25% x 9,000 + 25% x 2,000 held = 2,750; headroom 19,000 - 2,750 = 16,250.
        result.StressedModeledMaintenance.Should().Be(2_750m);
        result.StressedModeledHeadroom.Should().Be(16_250m);
        // Reverse uses only AAPL: 20,000 - 3,000 = 17,000; slope 10,000 - 2,500 = 7,500; m = -2.27 < -1.
        result.ReverseStressStatus.Should().Be("NoBreachBeforePricesReachZero");
    }

    [Fact]
    public void Evaluate_ForeignCurrencyPosition_IsNotAddedToAccountCurrencyMaintenanceOrLeverage()
    {
        // USD account: 10,000 of a USD stock and a EUR 50,000 position with no FX rate.
        var baseline = Baseline("RegulationT", equity: 60_000m, cash: 0m, loan: null,
            Linear("AAPL", 100m, 10_000m),
            Position("SAP", 100m, 50_000m, "EUR", MarginStressPositionTreatments.ForeignCurrencyNotModeled));

        var result = LinearAccountStressModel.Evaluate(baseline, Scenario("Equity -10%", -10m));

        result.StressedEquity.Should().Be(59_000m);
        result.StressedModeledMaintenance.Should().BeNull("EUR 50,000 cannot be weighted into a USD requirement");
        result.StressedModeledHeadroom.Should().BeNull();
        result.BaselineGrossLeverage.Should().BeNull();
        result.NotModeledMarketValue.Should().Be(0m);
        result.Coverage.Should().Be("Partial");
        result.Positions.Single(p => p.Symbol == "SAP").BaselineMarketValue.Should().Be(50_000m);
        result.Warnings.Should().Contain(w => w.Contains("another currency"));
    }

    [Theory]
    [InlineData("EUR", -2_000)]
    [InlineData("MIXED", null)]
    public void Evaluate_LegacyForeignOptionTreatment_ExcludesItsNativeValueFromDollarRequirements(string currency, int? nativeValue)
    {
        var baseline = Baseline("RegulationT", equity: 40_000m, cash: 30_000m, loan: null,
            Linear("ABC", 100m, 10_000m),
            Position("SPY250620P00500000", -1m, -2_000m, currency, MarginStressPositionTreatments.OptionNotModeled));

        var result = LinearAccountStressModel.Evaluate(baseline, Scenario("Equity fall", -20m));

        result.StressedEquity.Should().Be(38_000m);
        result.StressedModeledMaintenance.Should().BeNull();
        result.StressedModeledHeadroom.Should().BeNull();
        result.ModeledBreach.Should().BeNull();
        result.UniformPriceChangeToZeroHeadroomPercent.Should().BeNull();
        result.NotModeledMarketValue.Should().Be(0m);
        var option = result.Positions.Single(p => p.Symbol == "SPY250620P00500000");
        option.Treatment.Should().Be(MarginStressPositionTreatments.ForeignCurrencyNotModeled);
        option.BaselineMarketValue.Should().Be(nativeValue);
        option.StressedModeledMaintenance.Should().BeNull();
    }

    [Theory]
    [InlineData("PortfolioMargin", 12_000, 38_000)]
    [InlineData("Cash", 0, 50_000)]
    public void Evaluate_RegimeDefaults_UseTheDocumentedRates(string regime, int maintenance, int headroom)
    {
        var baseline = Baseline(regime, equity: 50_000m, cash: -50_000m, loan: null, Linear("XYZ", 1_000m, 100_000m));

        var result = LinearAccountStressModel.Evaluate(baseline, Scenario("Flat", 0m));

        result.StressedModeledMaintenance.Should().Be(maintenance);
        result.StressedModeledHeadroom.Should().Be(headroom);
    }

    [Fact]
    public void Evaluate_UnknownRegime_NeedsExplicitRatesBeforeHeadroomIsShown()
    {
        var baseline = Baseline("Unknown", equity: 50_000m, cash: 0m, loan: null, Linear("XYZ", 1_000m, 50_000m));

        var withoutRates = LinearAccountStressModel.Evaluate(baseline, Scenario("Flat", 0m));
        var withRates = LinearAccountStressModel.Evaluate(baseline,
            Scenario("Flat", 0m) with { LongMaintenanceRatePercent = 40m, ShortMaintenanceRatePercent = 150m });

        withoutRates.StressedModeledHeadroom.Should().BeNull();
        withoutRates.Warnings.Should().Contain(w => w.Contains("no default maintenance rates"));
        withRates.StressedModeledHeadroom.Should().Be(30_000m);
    }

    [Fact]
    public void Evaluate_AlreadyBelowModeledMaintenance_SaysSoInsteadOfSolving()
    {
        var baseline = Baseline("RegulationT", equity: 10_000m, cash: -90_000m, loan: 90_000m, Linear("XYZ", 1_000m, 100_000m));

        var result = LinearAccountStressModel.Evaluate(baseline, Scenario("Flat", 0m) with { StressedFinancingRatePercent = 8m });

        result.BaselineModeledHeadroom.Should().Be(-15_000m);
        result.ReverseStressStatus.Should().Be("AlreadyBelowModeledMaintenance");
        result.UniformPriceChangeToZeroHeadroomPercent.Should().BeNull();
        result.MaximumFinancingRatePercentBeforeZeroHeadroom.Should().BeNull();
    }

    [Theory]
    [InlineData(-100, 30, 360, "greater than -100%")]
    [InlineData(-10, 0, 360, "horizon")]
    [InlineData(-10, 30, 300, "day-count basis")]
    public void Validate_RejectsEconomicallyInvalidAssumptions(decimal change, int horizon, int basis, string message)
    {
        var errors = LinearAccountStressModel.Validate(Scenario("Bad", change) with { HorizonDays = horizon, DayCountBasis = basis });

        errors.Should().Contain(e => e.Contains(message));
        var act = () => LinearAccountStressModel.Evaluate(Baseline("RegulationT", 1m, 1m, null), Scenario("Bad", change) with { HorizonDays = horizon, DayCountBasis = basis });
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Validate_RejectsDuplicateSymbolOverrides()
    {
        var scenario = Scenario("Dup", -5m) with
        {
            SymbolShocks = [new MarginStressSymbolShockDto("AAA", -10m), new MarginStressSymbolShockDto(" aaa ", -20m)]
        };

        LinearAccountStressModel.Validate(scenario).Should().ContainSingle(e => e.Contains("overridden twice"));
    }

    [Fact]
    public void TotalByCurrency_KeepsEachCurrencySeparate()
    {
        var usdA = LinearAccountStressModel.Evaluate(Baseline("Cash", 100_000m, 0m, null, Linear("A", 1m, 100_000m)) with { AccountId = "U1" }, Scenario("S", -10m));
        var usdB = LinearAccountStressModel.Evaluate(Baseline("Cash", 50_000m, 0m, null, Linear("B", 1m, 50_000m)) with { AccountId = "U2" }, Scenario("S", -10m));
        var eur = LinearAccountStressModel.Evaluate(
            Baseline("Cash", 50_000m, 0m, null, Position("C", 1m, 50_000m, "EUR", MarginStressPositionTreatments.Linear)) with { AccountId = "E1", Currency = "EUR" },
            Scenario("S", -10m));

        var totals = LinearAccountStressModel.TotalByCurrency([usdA, usdB, eur]);

        totals.Should().HaveCount(2);
        totals.Single(t => t.Currency == "USD").Should().Match<MarginStressCurrencyTotalDto>(t =>
            t.AccountCount == 2 && t.BaselineEquity == 150_000m && t.StressedEquity == 135_000m && t.EquityChange == -15_000m);
        totals.Single(t => t.Currency == "EUR").Should().Match<MarginStressCurrencyTotalDto>(t =>
            t.AccountCount == 1 && t.BaselineEquity == 50_000m && t.StressedEquity == 45_000m);
    }

    [Fact]
    public void ComputeFingerprint_IgnoresDecimalScaleAndPositionOrderButSeesChangedInputs()
    {
        var a = Baseline("RegulationT", 100_000m, -50_000m, 50_000m, Linear("AAA", 10m, 1_000m), Linear("BBB", 5m, 500m));
        var b = Baseline("RegulationT", 100_000.00m, -50_000.0m, 50_000m, Linear("BBB", 5.0m, 500.00m), Linear("AAA", 10m, 1_000m));
        var c = Baseline("RegulationT", 100_000m, -50_000m, 50_000m, Linear("AAA", 10m, 1_001m), Linear("BBB", 5m, 500m));

        LinearAccountStressModel.ComputeFingerprint(a).Should().Be(LinearAccountStressModel.ComputeFingerprint(b));
        LinearAccountStressModel.ComputeFingerprint(a).Should().NotBe(LinearAccountStressModel.ComputeFingerprint(c));
    }

    [Theory]
    [InlineData("AAPL  250117C00150000", "USD", 1, 100, MarginStressPositionTreatments.OptionNotModeled)]
    [InlineData("SPY250620P00500000", "USD", 1, 100, MarginStressPositionTreatments.OptionNotModeled)]
    [InlineData("SPY250620P00500000", "EUR", -1, -100, MarginStressPositionTreatments.ForeignCurrencyNotModeled)]
    [InlineData("SAP", "EUR", 10, 1000, MarginStressPositionTreatments.ForeignCurrencyNotModeled)]
    [InlineData("MSFT", "MIXED", 10, 1000, MarginStressPositionTreatments.ForeignCurrencyNotModeled)]
    [InlineData("MSFT", null, 10, 0, MarginStressPositionTreatments.Unvalued)]
    [InlineData("AAPL  250117C00150000", "USD", -5, 0, MarginStressPositionTreatments.Unvalued)]
    [InlineData("SAP", "EUR", 10, 0, MarginStressPositionTreatments.Unvalued)]
    [InlineData("MSFT", "usd", 10, 1000, MarginStressPositionTreatments.Linear)]
    public void ClassifyPosition_SeparatesWhatTheLinearModelCanRevalue(string symbol, string? currency, int quantity, int value, string expected)
        => LinearAccountStressModel.ClassifyPosition(symbol, quantity, value, currency, "USD").Should().Be(expected);

    private static MarginStressScenarioDto Scenario(string name, decimal change) => new(name, change);

    private static MarginStressBaselinePositionDto Linear(string symbol, decimal quantity, decimal value)
        => Position(symbol, quantity, value, "USD", MarginStressPositionTreatments.Linear);

    private static MarginStressBaselinePositionDto Position(string symbol, decimal quantity, decimal? value, string? currency, string treatment)
        => new(symbol, quantity, value, currency, treatment);

    private static MarginStressBaselineDto Baseline(
        string regime, decimal equity, decimal cash, decimal? loan, params MarginStressBaselinePositionDto[] positions)
        => new(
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
}
