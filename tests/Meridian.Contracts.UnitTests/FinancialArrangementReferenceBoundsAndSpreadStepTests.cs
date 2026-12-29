using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.CashFlows.Arrangements;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Xunit;

namespace Meridian.Contracts.UnitTests;

/// <summary>
/// Floors and caps on the reference rate (before spread), and dated contractual spread steps.
/// Every expected amount is worked by hand from the stated terms, never by calling the builder or
/// engine under test. The single-period floater lends 200,000 for 90 days under Actual/360, so its
/// interest is 200,000 × rate × 90/360 = 50,000 × rate. The quarterly floater uses 30/360, so each
/// quarter is exactly 0.25 years.
/// </summary>
public sealed class FinancialArrangementReferenceBoundsAndSpreadStepTests
{
    private static readonly DateOnly Start = new(2026, 1, 1);
    private static readonly DateOnly Q2 = new(2026, 4, 1);
    private static readonly DateOnly Q3 = new(2026, 7, 1);
    private static readonly DateOnly Q4 = new(2026, 10, 1);
    private static readonly DateOnly Y1 = new(2027, 1, 1);
    private static readonly Guid CurveId = Guid.Parse("7b1c3e20-4a8d-4f7b-9d32-6e5f1c8b0001");
    private static readonly Guid CurveVersionId = Guid.Parse("7b1c3e20-4a8d-4f7b-9d32-6e5f1c8b0002");

    /// <summary>USD 200,000, one 90-day Actual/360 period, bullet; one observed fixing on the start date.</summary>
    private static FinancialArrangementDefinition SinglePeriod(decimal referencePercent, decimal spreadPercent,
        decimal? floor, decimal? cap, ArrangementFloorCapBasis basis) => new(
        FinancialArrangementTemplates.FloatingRateLoan, "Synthetic floater", "USD", Start, Q2, 200_000m, 0,
        DayCountConvention.Actual360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.Bullet),
        Floating: new("SYNTH-SOFR", spreadPercent, floor, cap, basis,
            [new ArrangementRateFixing(Start, referencePercent, "synthetic-fixing-feed")]));

    /// <summary>USD 100,000, quarterly 30/360 for one year at reference + 2%, with optional spread steps.</summary>
    private static FinancialArrangementDefinition Quarterly(IReadOnlyList<ArrangementSpreadStep>? steps,
        params ArrangementRateFixing[] fixings) => new(
        FinancialArrangementTemplates.FloatingRateLoan, "Synthetic step-up", "USD", Start, Y1, 100_000m, 3,
        DayCountConvention.Thirty360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.Bullet),
        Floating: new("SYNTH-SOFR", 2m, null, null, ArrangementFloorCapBasis.AllInRate,
            fixings.Length > 0 ? fixings : [new ArrangementRateFixing(Start, 4m, "synthetic-fixing-feed")], steps));

    private static decimal Interest(FinancialArrangementPreview preview, DateOnly date)
        => preview.CashFlows.Where(l => l.Date == date && l.Component == ArrangementCashFlowComponent.Interest).Sum(l => l.Amount);

    [Theory]
    // Reference 2% + 1%, floor 4% on the reference: max(2, 4) + 1 = 5% → 2,500. On the all-in rate: max(3, 4) = 4% → 2,000.
    [InlineData(2, 4, null, 2_500, 2_000)]
    // Reference 8% + 1%, cap 7% on the reference: min(8, 7) + 1 = 8% → 4,000. On the all-in rate: min(9, 7) = 7% → 3,500.
    [InlineData(8, null, 7, 4_000, 3_500)]
    // Reference 5% + 1% inside a 4%–7% collar on either basis: 6% → 3,000 both ways.
    [InlineData(5, 4, 7, 3_000, 3_000)]
    public void E_the_stated_basis_decides_whether_the_floor_and_cap_bound_the_reference_or_the_all_in_rate(
        decimal referencePercent, int? floorPercent, int? capPercent, decimal referenceBasisInterest, decimal allInBasisInterest)
    {
        decimal? floor = floorPercent is { } f ? (decimal)f : null;
        decimal? cap = capPercent is { } c ? (decimal)c : null;

        var onReference = FinancialArrangementBuilder.Preview(new(SinglePeriod(referencePercent, 1m, floor, cap, ArrangementFloorCapBasis.ReferenceRate)));
        var onAllIn = FinancialArrangementBuilder.Preview(new(SinglePeriod(referencePercent, 1m, floor, cap, ArrangementFloorCapBasis.AllInRate)));

        onReference.IsCalculated.Should().BeTrue();
        onAllIn.IsCalculated.Should().BeTrue();
        Interest(onReference, Q2).Should().Be(referenceBasisInterest);
        Interest(onAllIn, Q2).Should().Be(allInBasisInterest);
        onReference.Diagnostics.Should().NotContain(d => d.Severity == ArrangementDiagnosticSeverity.Unsupported);
        onReference.Assumptions.Should().Contain(a => a.Contains("bounds the SYNTH-SOFR reference rate before the spread is added", StringComparison.Ordinal));
        onAllIn.Assumptions.Should().Contain(a => a.Contains("bounds the all-in rate (reference plus spread)", StringComparison.Ordinal));
    }

    [Fact]
    public void A_zero_reference_floor_lifts_a_negative_fixing_to_zero_before_the_spread()
    {
        // Reference −0.5%, floor 0% on the reference, spread 2%: 0 + 2 = 2% → 50,000 × 0.02 = 1,000.
        // The same floor on the all-in rate does not bind (−0.5 + 2 = 1.5% → 750).
        var onReference = FinancialArrangementBuilder.Preview(new(SinglePeriod(-0.5m, 2m, 0m, null, ArrangementFloorCapBasis.ReferenceRate)));
        var onAllIn = FinancialArrangementBuilder.Preview(new(SinglePeriod(-0.5m, 2m, 0m, null, ArrangementFloorCapBasis.AllInRate)));

        Interest(onReference, Q2).Should().Be(1_000m);
        Interest(onAllIn, Q2).Should().Be(750m);
    }

    [Fact]
    public void The_reference_floor_maps_to_the_engine_reference_bound_and_never_to_the_all_in_bound()
    {
        var preview = FinancialArrangementBuilder.Preview(new(SinglePeriod(2m, 1m, 4m, 7m, ArrangementFloorCapBasis.ReferenceRate)));

        var stream = preview.Contract!.Streams.Should().ContainSingle().Subject;
        stream.ReferenceFloor.Should().Be(0.04m);
        stream.ReferenceCap.Should().Be(0.07m);
        stream.Floor.Should().BeNull();
        stream.Cap.Should().BeNull();
    }

    [Theory]
    [InlineData(2, 0.05, "ReferenceFloor")]
    [InlineData(8, 0.08, "ReferenceCap")]
    [InlineData(5, 0.06, null)]
    public void The_fixing_inventory_reports_which_reference_bound_changed_the_rate(decimal referencePercent, decimal expectedAllIn, string? bound)
    {
        // Reference + 1% with a 4%–7% collar on the reference rate.
        var requirement = FinancialArrangementScenarios.FixingRequirements(new(SinglePeriod(referencePercent, 1m, 4m, 7m, ArrangementFloorCapBasis.ReferenceRate)))
            .Requirements.Should().ContainSingle().Subject;

        requirement.Status.Should().Be(ArrangementFixingStatus.Observed);
        requirement.AllInRateFraction.Should().Be(expectedAllIn);
        requirement.BoundApplied.Should().Be(bound);
    }

    [Fact]
    public void A_spread_step_up_changes_interest_only_from_its_accrual_start()
    {
        // 100,000 × (4% + 2%) × 0.25 = 1,500 for the first two quarters; from 2026-07-01 the spread steps
        // up to 2.5%, so 100,000 × 6.5% × 0.25 = 1,625 for the last two. Interest 6,250; principal 100,000.
        var steps = new[] { new ArrangementSpreadStep(Q3, 2.5m, "Margin step-up after two quarters (synthetic clause 4.2)") };
        var preview = FinancialArrangementBuilder.Preview(new(Quarterly(steps), CurvePins: [new("SYNTH-SOFR", CurveId, CurveVersionId)]),
            curves: [Curve(.04m)]);

        preview.IsCalculated.Should().BeTrue();
        Interest(preview, Q2).Should().Be(1_500m);
        Interest(preview, Q3).Should().Be(1_500m);
        Interest(preview, Q4).Should().Be(1_625m);
        Interest(preview, Y1).Should().Be(1_625m);
        preview.Totals!.Interest.Should().Be(6_250m);
        preview.Totals.Principal.Should().Be(100_000m);
        preview.Totals.TotalPayments.Should().Be(106_250m);
        preview.Contract!.Streams[0].SpreadSteps.Should().ContainSingle().Which.Should().Be(new ContractualSpreadStep(Q3, 250m));
        preview.Assumptions.Should().Contain(a => a.Contains("2.5 Percent from 2026-07-01", StringComparison.Ordinal));
    }

    [Fact]
    public void The_fixing_inventory_applies_the_spread_in_force_on_each_reset()
    {
        // As of 2026-07-01 three resets are observed at 4%: spread 2% before the step, 2.5% from it.
        var steps = new[] { new ArrangementSpreadStep(Q3, 2.5m, "Margin step-up") };
        var definition = Quarterly(steps,
            new ArrangementRateFixing(Start, 4m, "synthetic-fixing-feed"),
            new ArrangementRateFixing(Q2, 4m, "synthetic-fixing-feed"),
            new ArrangementRateFixing(Q3, 4m, "synthetic-fixing-feed"));

        var inventory = FinancialArrangementScenarios.FixingRequirements(new(definition, Q3));

        inventory.Requirements.Where(r => r.Status == ArrangementFixingStatus.Observed)
            .Select(r => (r.ResetDate, r.AllInRateFraction)).Should().Equal((Start, 0.06m), (Q2, 0.06m), (Q3, 0.065m));
        inventory.Requirements.Should().ContainSingle(r => r.ResetDate == Q4 && r.Status == ArrangementFixingStatus.ForwardCurveRequired);
    }

    [Fact]
    public void A_spread_step_inside_an_accrual_period_is_refused_rather_than_split()
    {
        var steps = new[] { new ArrangementSpreadStep(new DateOnly(2026, 8, 15), 2.5m, "Mid-period change") };

        var preview = FinancialArrangementBuilder.Preview(new(Quarterly(steps)));

        preview.IsValid.Should().BeFalse();
        preview.Contract.Should().BeNull();
        preview.Diagnostics.Should().ContainSingle(d => d.Code == "SpreadStepNotOnAccrualStart" && d.Severity == ArrangementDiagnosticSeverity.Error)
            .Which.Message.Should().Contain("2026-08-15").And.Contain("2026-07-01");
    }

    [Fact]
    public void Spread_steps_need_a_reason_a_unique_date_and_a_date_inside_the_term()
    {
        var steps = new[]
        {
            new ArrangementSpreadStep(Q3, 2.5m, " "),
            new ArrangementSpreadStep(Q3, 3m, "Duplicate date"),
            new ArrangementSpreadStep(Y1, 3m, "At maturity")
        };

        var codes = FinancialArrangementBuilder.Validate(Quarterly(steps)).Select(d => d.Code).ToArray();

        codes.Should().Contain(["SpreadStepReasonRequired", "SpreadStepDuplicate", "SpreadStepOutsideTerm"]);
        FinancialArrangementBuilder.Validate(Quarterly([])).Should().Contain(d => d.Code == "SpreadStepsEmpty");
    }

    [Fact]
    public void Definitions_and_engine_contracts_without_the_new_terms_keep_their_serialized_bytes()
    {
        // Absent terms are not written, so retained definition hashes and engine input hashes do not move.
        var plain = Quarterly(null);
        var json = JsonSerializer.Serialize(plain, FinancialArrangementJsonContext.Default.FinancialArrangementDefinition);
        json.Should().NotContain("spreadSteps");

        var contract = FinancialArrangementBuilder.Preview(new(SinglePeriod(5m, 1m, 4m, 7m, ArrangementFloorCapBasis.AllInRate))).Contract!;
        var contractJson = JsonSerializer.Serialize(contract, ContractualCashFlowJsonContext.Default.ContractualCashFlowContract);
        contractJson.Should().NotContain("referenceFloor").And.NotContain("referenceCap").And.NotContain("spreadSteps");

        var stepped = JsonSerializer.Serialize(Quarterly([new ArrangementSpreadStep(Q3, 2.5m, "Step")]), FinancialArrangementJsonContext.Default.FinancialArrangementDefinition);
        stepped.Should().Contain("\"spreadSteps\":[{\"effectiveDate\":\"2026-07-01\",\"spread\":2.5,\"reason\":\"Step\"}]");
        JsonSerializer.Deserialize(stepped, FinancialArrangementJsonContext.Default.FinancialArrangementDefinition)!
            .Floating!.SpreadSteps.Should().ContainSingle().Which.Should().Be(new ArrangementSpreadStep(Q3, 2.5m, "Step"));
    }

    [Fact]
    public void The_engine_refuses_reference_bounds_or_spread_steps_on_a_fixed_stream_and_an_inverted_reference_collar()
    {
        var fixedStream = new ContractualCashFlowStream("main", 100_000m, 12, DayCountConvention.Thirty360, 0.05m, ReferenceFloor: 0m);
        var fixedContract = new ContractualCashFlowContract(Start, Y1, "USD", [fixedStream]);
        var request = new ContractualCashFlowRequest(Start, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

        FluentActions.Invoking(() => ContractualCashFlowEngine.Validate(fixedContract, request)).Should().Throw<ArgumentException>()
            .WithMessage("*indexed stream*");
        var stepped = fixedContract with { Streams = [fixedStream with { ReferenceFloor = null, SpreadSteps = [new(Q3, 100m)] }] };
        FluentActions.Invoking(() => ContractualCashFlowEngine.Validate(stepped, request)).Should().Throw<ArgumentException>()
            .WithMessage("*indexed stream*");

        var inverted = fixedContract with
        {
            Streams = [fixedStream with { FixedRate = null, IndexName = "SYNTH-SOFR", ReferenceFloor = 0.05m, ReferenceCap = 0.04m }]
        };
        FluentActions.Invoking(() => ContractualCashFlowEngine.Validate(inverted, request)).Should().Throw<ArgumentException>()
            .WithMessage("*floor exceeds its cap*");
    }

    [Fact]
    public void The_rate_shift_grid_attributes_a_reference_floor_that_absorbs_a_downward_shift()
    {
        // USD 360,000 quarterly Actual/360 over six months, reference + 1%, floor 0% on the reference.
        // Q1 (90 days) is observed at 4%: 360,000 × 5% × 90/360 = 4,500 under every shift.
        // Q2 (91 days) projects the 1% curve: interest = 91,000 × all-in rate.
        //   Down300: reference −2% → floored to 0% → 1% → 910; without the floor −1% → −910; effect 1,820.
        //   Down200: reference −1% → 0% → 1% → 910; without the floor 0% → 0; effect 910.
        //   Down100: reference 0% → 1% → 910; no effect. Base: 2% → 1,820; no effect.
        // (An all-in floor of 0% would add only 910 at Down300: −1% → 0%.)
        var definition = new FinancialArrangementDefinition(
            FinancialArrangementTemplates.FloatingRateLoan, "Synthetic floater", "USD", Start, Q3, 360_000m, 3,
            DayCountConvention.Actual360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.Bullet),
            Floating: new("SYNTH-SOFR", 1m, 0m, null, ArrangementFloorCapBasis.ReferenceRate,
                [new ArrangementRateFixing(Start, 4m, "synthetic-fixing-feed")]));

        var grid = FinancialArrangementRateShifts.Grid(new(definition, CurvePins: [new("SYNTH-SOFR", CurveId, CurveVersionId)]), curves: [Curve(.01m)]);

        grid.Scenarios.Select(s => s.ShiftBasisPoints).Should().Equal(-300, -200, -100, 0, 100, 200, 300);
        var q2 = grid.Scenarios.Select(s => s.Periods.Single(p => p.PaymentDate == Q3)).ToArray();
        q2.Select(p => p.Interest).Should().Equal(910m, 910m, 910m, 1_820m, 2_730m, 3_640m, 4_550m);
        q2.Select(p => p.BoundEffect).Should().Equal(1_820m, 910m, 0m, 0m, 0m, 0m, 0m);
        grid.Scenarios.Select(s => s.FloorBindingPeriods).Should().Equal(1, 1, 0, 0, 0, 0, 0);
        grid.Scenarios.Should().OnlyContain(s => s.Periods.Single(p => p.PaymentDate == Q2).Interest == 4_500m);
        grid.Methodology.Should().Contain("reference-rate floor or cap bounds the shifted reference before the spread");
    }

    [Fact]
    public void An_evidence_packet_retains_a_reference_floor_and_spread_step_and_replays_them_exactly()
    {
        // Step-up floater with a 0% reference floor: as before, 1,500 + 1,500 + 1,625 + 1,625 = 6,250 interest.
        var stepped = Quarterly([new ArrangementSpreadStep(Q3, 2.5m, "Margin step-up")]);
        var definition = stepped with { Floating = stepped.Floating! with { Floor = 0m, FloorCapBasis = ArrangementFloorCapBasis.ReferenceRate } };
        var request = new FinancialArrangementPreviewRequest(definition, CurvePins: [new("SYNTH-SOFR", CurveId, CurveVersionId)]);
        var package = FinancialArrangementEvidence.Export(request, FinancialArrangementBuilder.Preview(request, curves: [Curve(.04m)]));

        var replay = FinancialArrangementEvidence.Replay(package);

        replay.Verified.Should().BeTrue();
        replay.Packet!.Request.Definition.Floating!.SpreadSteps.Should().ContainSingle(x => x.EffectiveDate == Q3 && x.Spread == 2.5m);
        replay.Packet.Request.Definition.Floating.FloorCapBasis.Should().Be(ArrangementFloorCapBasis.ReferenceRate);
        replay.Replay!.Totals!.Interest.Should().Be(6_250m);
        replay.Replay.Contract!.Streams[0].ReferenceFloor.Should().Be(0m);
    }

    private static CashFlowCurveSnapshot Curve(decimal rate)
    {
        SecurityCurvePointDto[] points = [new(new DateOnly(2026, 12, 31), rate)];
        var recorded = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var definition = new SecurityCurveDefinitionDto(CurveId, "SYNTH-SOFR", SecurityCurveKind.Forward, "USD", "SYNTH-SOFR",
            null, "Actual360", SecurityCurveInterpolation.Linear, "synthetic", null, "test", recorded);
        var version = new SecurityCurveVersionDto(CurveVersionId, CurveId, "SYNTH-SOFR", 1, Start, recorded, recorded,
            "synthetic", "test", points, SecurityCurveRules.ContentSha256(Start, points));
        return new(definition, version);
    }
}
