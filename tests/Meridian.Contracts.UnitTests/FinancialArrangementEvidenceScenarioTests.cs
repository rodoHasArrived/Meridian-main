using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Contracts.CashFlows.Arrangements;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Xunit;

namespace Meridian.Contracts.UnitTests;

/// <summary>
/// Hypothetical call and prepayment scenarios retained in portable arrangement evidence must replay from
/// the packet's own terms and dependencies. Every monetary expectation is worked by hand in the comments,
/// never produced by the engine under test.
/// </summary>
public sealed class FinancialArrangementEvidenceScenarioTests
{
    private static readonly DateOnly Start = new(2026, 1, 1);
    private static readonly DateOnly Y1 = new(2027, 1, 1);
    private static readonly DateOnly Y2 = new(2028, 1, 1);
    private static readonly DateOnly Y3 = new(2029, 1, 1);
    private static readonly DateOnly Y5 = new(2031, 1, 1);

    /// <summary>USD 100,000 at 6% 30/360 annual, three years, callable on coupon dates from year 1 at 102% of par.</summary>
    private static FinancialArrangementDefinition Callable() => new(
        FinancialArrangementTemplates.FixedRateBullet, "Synthetic callable bond", "USD", Start, Y3, 100_000m, 12,
        DayCountConvention.Thirty360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.Bullet), FixedRate: 6m,
        Calls: [new(Y1, 102m)]);

    /// <summary>USD 100,000 at 6% 30/360, five annual repayments of 20,000, prepayable with a 2% early-repayment fee.</summary>
    private static FinancialArrangementDefinition Amortizing() => new(
        FinancialArrangementTemplates.FixedRateAmortizingLoan, "Synthetic amortizing loan", "USD", Start, Y5, 100_000m, 12,
        DayCountConvention.Thirty360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.EqualPrincipal), FixedRate: 6m)
    {
        Prepayment = new ArrangementPrepaymentTerms(2m)
    };

    private static ArrangementEvidencePrepaymentSelection PrepayAtYearOne(decimal amount = 30_000m) =>
        new([new ArrangementPrepaymentElection(Y1, amount)], ArrangementPrepaymentApplication.PreserveInstallments);

    private static string Export(FinancialArrangementDefinition definition, FinancialArrangementEvidenceScenarioSelection selection)
    {
        var request = new FinancialArrangementPreviewRequest(definition);
        var preview = FinancialArrangementBuilder.Preview(request);
        var scenarios = FinancialArrangementEvidence.CalculateScenarios(request, preview, selection);
        return FinancialArrangementEvidence.Export(request, preview, scenarios: scenarios);
    }

    private static decimal Sum(IEnumerable<ArrangementCashFlowLine> lines, ArrangementCashFlowComponent component)
        => lines.Where(l => l.Component == component).Sum(l => l.Amount);

    [Fact]
    public void Replay_RetainedCallScenarios_ReproducesEachHypotheticalRedemptionBesideTheUnexercisedBase()
    {
        // To maturity: 3 × 6,000 interest + 100,000 = 118,000.
        // Call at year 1: 6,000 + 100,000 + 2% premium 2,000 = 108,000 (Δ −10,000).
        // Call at year 2: 12,000 + 100,000 + 2,000 = 114,000 (Δ −4,000).
        var package = Export(Callable(), new(Calls: new ArrangementEvidenceCallSelection()));

        var replay = FinancialArrangementEvidence.Replay(package);

        replay.Verified.Should().BeTrue(string.Join("; ", replay.Diagnostics.Select(d => d.Message)));
        var packet = replay.Packet!;
        packet.SchemaVersion.Should().Be(FinancialArrangementEvidence.ScenarioSchemaVersion);
        replay.Replay!.Totals!.TotalPayments.Should().Be(118_000m, "the base preview never assumes the call");
        replay.Replay.CashFlows.Should().NotContain(l => l.Component == ArrangementCashFlowComponent.RedemptionPremium);

        var calls = packet.Scenarios!.Calls!;
        calls.ToMaturity!.Totals.TotalPayments.Should().Be(118_000m);
        calls.Calls.Select(c => c.ExerciseDate).Should().Equal(Y1, Y2);
        calls.Calls[0].Totals.Interest.Should().Be(6_000m);
        calls.Calls[0].Totals.Principal.Should().Be(100_000m);
        calls.Calls[0].Totals.RedemptionPremium.Should().Be(2_000m);
        calls.Calls[0].Totals.TotalPayments.Should().Be(108_000m);
        calls.Calls[0].TotalPaymentsDeltaVsMaturity.Should().Be(-10_000m);
        calls.Calls[1].Totals.TotalPayments.Should().Be(114_000m);
        calls.Calls[1].TotalPaymentsDeltaVsMaturity.Should().Be(-4_000m);
        calls.Calls.Should().OnlyContain(c => c.IsHypothetical && !c.IsConfirmedRedemption);
        calls.IsOptionValue.Should().BeFalse();
        packet.Scenarios.Prepayment.Should().BeNull();
        packet.Scenarios.IsPostable.Should().BeFalse();
        packet.Scenarios.GrantsTransactionAuthority.Should().BeFalse();
        replay.Diagnostics.Should().ContainSingle(d => d.Code == "EvidenceReproduced")
            .Which.Message.Should().Contain("not").And.Contain("confirmed redemption");
    }

    [Fact]
    public void Replay_RetainedPrepaymentScenario_ReproducesElectionInterestFeeAndShortenedTerm()
    {
        // Year 1: interest 6,000 on 100,000; scheduled 20,000; prepay 30,000, fee 2% = 600; balance 50,000.
        // Year 2: 3,000 + 20,000 → 30,000. Year 3: 1,800 + 20,000 → 10,000. Year 4: 600 + 10,000 → 0.
        // Interest 11,400 against 18,000; total 100,000 + 11,400 + 600 = 112,000 against 118,000.
        var package = Export(Amortizing(), new(Prepayment: PrepayAtYearOne()));

        var replay = FinancialArrangementEvidence.Replay(package);

        replay.Verified.Should().BeTrue(string.Join("; ", replay.Diagnostics.Select(d => d.Message)));
        var retained = replay.Packet!.Scenarios!;
        retained.PrepaymentSelection!.Application.Should().Be(ArrangementPrepaymentApplication.PreserveInstallments);
        retained.PrepaymentSelection.Prepayments.Should().ContainSingle().Which.Should().Be(new ArrangementPrepaymentElection(Y1, 30_000m));
        var scenario = retained.Prepayment!;
        scenario.Contractual!.Totals.TotalPayments.Should().Be(118_000m);
        scenario.Prepaid!.Totals.Interest.Should().Be(11_400m);
        scenario.Prepaid.Totals.Fees.Should().Be(600m);
        scenario.Prepaid.Totals.Principal.Should().Be(100_000m);
        scenario.Prepaid.Totals.TotalPayments.Should().Be(112_000m);
        scenario.Prepaid.Totals.LastPaymentDate.Should().Be(new DateOnly(2030, 1, 1));
        scenario.InterestDelta.Should().Be(-6_600m);
        scenario.Applied.Should().ContainSingle().Which.Should().Be(
            new ArrangementPrepaymentApplied(Y1, 30_000m, 80_000m, 50_000m, 600m, false));
        scenario.IsConfirmedPrepayment.Should().BeFalse();
        scenario.IsPostable.Should().BeFalse();
        replay.Replay!.Totals!.TotalPayments.Should().Be(118_000m, "the base preview never assumes the prepayment");
        Sum(replay.Replay.CashFlows, ArrangementCashFlowComponent.Fee).Should().Be(0m);
    }

    [Fact]
    public void Export_PrepaymentWithOpeningPrincipalFee_RemainsUnsupportedEvidence()
    {
        // The scenario itself calculates (1% opening-principal fee: 1,000 + 500 + 300 + 100 = 1,900 after the
        // prepayment, plus the 600 early-repayment fee). Portable evidence still refuses opening-principal fees
        // because their preview withholds the engine contract override; retaining a scenario must not bypass that.
        var definition = Amortizing() with
        {
            Fees = [new("servicing", ArrangementFeeKind.AnnualOpeningBalance, ArrangementFeeBasis.AnnualRateOnLoanAccrualPeriods, 1m)]
        };
        var request = new FinancialArrangementPreviewRequest(definition);
        var preview = FinancialArrangementBuilder.Preview(request);
        var scenarios = FinancialArrangementEvidence.CalculateScenarios(request, preview, new(Prepayment: PrepayAtYearOne()));
        scenarios.Prepayment!.Prepaid!.Totals.Fees.Should().Be(2_500m);

        var act = () => FinancialArrangementEvidence.Export(request, preview, scenarios: scenarios);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Export_ReplayedScenarioPacket_ReproducesTheSameBytes()
    {
        var package = Export(Amortizing(), new(Prepayment: PrepayAtYearOne()));
        var replay = FinancialArrangementEvidence.Replay(package);

        FinancialArrangementEvidence.Export(replay.Packet!.Request, replay.Replay!, replay.Packet.CalculationCulture, replay.Packet.Scenarios)
            .Should().Be(package);
    }

    [Fact]
    public void Export_WithoutScenarios_KeepsVersionOnePacketBytes()
    {
        var request = new FinancialArrangementPreviewRequest(Callable());
        var package = FinancialArrangementEvidence.Export(request, FinancialArrangementBuilder.Preview(request));

        using var document = JsonDocument.Parse(package);
        document.RootElement.GetProperty("schemaVersion").GetInt32().Should().Be(FinancialArrangementEvidence.SchemaVersion);
        document.RootElement.TryGetProperty("scenarios", out _).Should().BeFalse("existing packets keep their exact shape and digest");
        FinancialArrangementEvidence.Replay(package).Verified.Should().BeTrue();
    }

    [Fact]
    public void Replay_ForgedScenarioResultWithRecomputedDigest_IsRefused()
    {
        // A consistent digest proves nothing on its own: the retained scenario must be recalculated.
        var packet = FinancialArrangementEvidence.Replay(Export(Callable(), new(Calls: new ArrangementEvidenceCallSelection()))).Packet!;
        var calls = packet.Scenarios!.Calls!;
        var forged = packet.Scenarios with
        {
            Calls = calls with { Calls = [calls.Calls[0] with { TotalPaymentsDeltaVsMaturity = -9_000m }, calls.Calls[1]] }
        };

        var replay = FinancialArrangementEvidence.Replay(Resign(packet with { Scenarios = forged }));

        replay.Verified.Should().BeFalse();
        replay.Packet.Should().BeNull();
        replay.Diagnostics.Should().ContainSingle().Which.Code.Should().Be("EvidenceScenarioMismatch");
    }

    [Fact]
    public void Replay_ForgedPrepaymentSelectionWithRecomputedDigest_IsRefused()
    {
        var packet = FinancialArrangementEvidence.Replay(Export(Amortizing(), new(Prepayment: PrepayAtYearOne()))).Packet!;
        var forged = packet.Scenarios! with { PrepaymentSelection = PrepayAtYearOne(40_000m) };

        var replay = FinancialArrangementEvidence.Replay(Resign(packet with { Scenarios = forged }));

        replay.Verified.Should().BeFalse();
        replay.Diagnostics.Should().ContainSingle().Which.Code.Should().Be("EvidenceScenarioMismatch");
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public void Replay_SchemaVersionThatDisagreesWithScenarioPresence_IsRefused(int schemaVersion, bool keepScenarios)
    {
        var packet = FinancialArrangementEvidence.Replay(Export(Amortizing(), new(Prepayment: PrepayAtYearOne()))).Packet!;
        var changed = packet with { SchemaVersion = schemaVersion, Scenarios = keepScenarios ? packet.Scenarios : null };

        var replay = FinancialArrangementEvidence.Replay(Resign(changed));

        replay.Verified.Should().BeFalse();
        replay.Diagnostics.Should().Contain(d => d.Severity == ArrangementDiagnosticSeverity.Error);
    }

    [Fact]
    public void Replay_ScenarioSelectionWithoutResult_IsRefused()
    {
        var packet = FinancialArrangementEvidence.Replay(Export(Amortizing(), new(Prepayment: PrepayAtYearOne()))).Packet!;
        var changed = packet with { Scenarios = packet.Scenarios! with { Prepayment = null } };

        FinancialArrangementEvidence.Replay(Resign(changed)).Verified.Should().BeFalse();
    }

    [Fact]
    public void CalculateScenarios_PrepaymentAboveAvailableBalance_RefusesInsteadOfRetainingAClippedScenario()
    {
        // After year 1's scheduled 20,000 only 80,000 remains; 90,000 cannot be prepaid.
        var request = new FinancialArrangementPreviewRequest(Amortizing());
        var preview = FinancialArrangementBuilder.Preview(request);

        var act = () => FinancialArrangementEvidence.CalculateScenarios(request, preview, new(Prepayment: PrepayAtYearOne(90_000m)));

        act.Should().Throw<ArgumentException>().WithMessage("*PrepaymentExceedsBalance*");
    }

    [Fact]
    public void CalculateScenarios_CallSelectionOnNonCallableArrangement_IsRefused()
    {
        var request = new FinancialArrangementPreviewRequest(Callable() with { Calls = null });
        var preview = FinancialArrangementBuilder.Preview(request);

        var act = () => FinancialArrangementEvidence.CalculateScenarios(request, preview, new(Calls: new ArrangementEvidenceCallSelection()));

        act.Should().Throw<ArgumentException>().WithMessage("*CallProvisionRequired*");
    }

    [Fact]
    public void CalculateScenarios_TruncatedCallSet_IsRefusedRatherThanRetainedPartially()
    {
        // Monthly coupons for 15 years, callable from the first coupon: 179 eligible dates exceed the 120 shown.
        var definition = Callable() with { PaymentMonths = 1, MaturityDate = new DateOnly(2041, 1, 1), Calls = [new(new DateOnly(2026, 2, 1), 100m)] };
        var request = new FinancialArrangementPreviewRequest(definition);
        var preview = FinancialArrangementBuilder.Preview(request);

        var act = () => FinancialArrangementEvidence.CalculateScenarios(request, preview, new(Calls: new ArrangementEvidenceCallSelection()));

        act.Should().Throw<ArgumentException>().WithMessage("*CallScenariosTruncated*");
        FinancialArrangementEvidence.CalculateScenarios(request, preview,
                new(Calls: new ArrangementEvidenceCallSelection([new DateOnly(2030, 1, 1)])))
            .Calls!.Calls.Should().ContainSingle("an explicit subset is complete and can be retained");
    }

    [Fact]
    public void CalculateScenarios_EmptyExerciseDateList_IsRefusedAsAmbiguous()
    {
        var request = new FinancialArrangementPreviewRequest(Callable());
        var preview = FinancialArrangementBuilder.Preview(request);

        var act = () => FinancialArrangementEvidence.CalculateScenarios(request, preview, new(Calls: new ArrangementEvidenceCallSelection([])));

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void CalculateScenarios_EmptySelection_IsRefused()
    {
        var request = new FinancialArrangementPreviewRequest(Amortizing());
        var preview = FinancialArrangementBuilder.Preview(request);

        var act = () => FinancialArrangementEvidence.CalculateScenarios(request, preview, new());

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void ReadExportRequest_SeparatesScenarioSelectionAndKeepsExactDecimals()
    {
        var json = JsonSerializer.SerializeToElement(new JsonObject
        {
            ["definition"] = JsonNode.Parse(JsonSerializer.Serialize(Amortizing(), new JsonSerializerOptions(JsonSerializerDefaults.Web))),
            ["scenarios"] = new JsonObject
            {
                ["prepayment"] = new JsonObject
                {
                    ["prepayments"] = new JsonArray(new JsonObject { ["date"] = "2027-01-01", ["amount"] = "30000.125" }),
                    ["application"] = "RecastInstallments"
                }
            }
        });

        var (request, scenarios) = FinancialArrangementEvidence.ReadExportRequest(json);

        request.Definition.Should().BeEquivalentTo(Amortizing());
        scenarios!.Prepayment!.Prepayments.Should().ContainSingle().Which.Amount.Should().Be(30_000.125m);
        scenarios.Prepayment.Application.Should().Be(ArrangementPrepaymentApplication.RecastInstallments);
        scenarios.Calls.Should().BeNull();
    }

    [Theory]
    [InlineData("{\"prepayment\":{\"prepayments\":[{\"date\":\"2027-01-01\",\"amount\":\"30000\"}]}}")] // election omitted
    [InlineData("{\"prepayment\":{\"prepayments\":[{\"date\":\"2027-01-01\",\"amount\":\"3e4\"}],\"application\":\"PreserveInstallments\"}}")]
    [InlineData("{\"calls\":{},\"script\":\"x\"}")] // unknown member
    [InlineData("{}")] // nothing selected
    [InlineData("[]")]
    public void ReadExportRequest_AmbiguousOrIncompleteScenarioSelection_IsRefused(string selection)
    {
        var definition = JsonSerializer.Serialize(Amortizing(), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var json = JsonDocument.Parse($"{{\"definition\":{definition},\"scenarios\":{selection}}}").RootElement;

        var act = () => FinancialArrangementEvidence.ReadExportRequest(json);

        act.Should().Throw<JsonException>();
    }

    [Fact]
    public void ReadExportRequest_WithoutScenarios_MatchesOrdinaryRequestAdmission()
    {
        var definition = JsonSerializer.Serialize(Amortizing(), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var json = JsonDocument.Parse($"{{\"definition\":{definition}}}").RootElement;

        var (request, scenarios) = FinancialArrangementEvidence.ReadExportRequest(json);

        scenarios.Should().BeNull();
        request.Should().BeEquivalentTo(FinancialArrangementEvidence.ReadRequest(json));
    }

    /// <summary>Re-signs a changed packet so that only the scenario recalculation can detect the change.</summary>
    private static string Resign(FinancialArrangementEvidencePacket packet)
    {
        var content = new FinancialArrangementEvidenceContent(packet.SchemaVersion, packet.BuilderVersion,
            packet.CalculationCulture, packet.Request, packet.Preview)
        { Scenarios = packet.Scenarios };
        var hash = Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(content,
            FinancialArrangementEvidenceJsonContext.Default.FinancialArrangementEvidenceContent));
        return JsonSerializer.Serialize(packet with { ContentHash = hash },
            FinancialArrangementEvidenceJsonContext.Default.FinancialArrangementEvidencePacket);
    }
}
