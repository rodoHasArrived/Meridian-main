using FluentAssertions;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.CashFlows.Arrangements;
using Meridian.Contracts.SecurityMaster;
using Xunit;

namespace Meridian.Contracts.UnitTests;

/// <summary>
/// Payment-in-kind (PIK) interest on builder arrangements. Every expected amount is worked by hand
/// from the stated terms (shown in each test), never by calling the builder or engine under test.
/// 30/360 with annual payments makes each accrual fraction exactly one.
/// </summary>
public sealed class FinancialArrangementCapitalizedInterestTests
{
    private static readonly DateOnly Start = new(2026, 1, 1);
    private static readonly DateOnly Y1 = new(2027, 1, 1);
    private static readonly DateOnly Y2 = new(2028, 1, 1);
    private static readonly DateOnly Y3 = new(2029, 1, 1);

    private static FinancialArrangementDefinition PikNote(decimal sharePercent) => new(
        FinancialArrangementTemplates.FixedRateBullet, "Synthetic PIK note", "USD", Start, Y3, 100_000m, 12,
        DayCountConvention.Thirty360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.Bullet), FixedRate: 10m)
    {
        CapitalizedInterest = new(sharePercent)
    };

    private static decimal[] Amounts(FinancialArrangementPreview p, ArrangementCashFlowComponent c)
        => p.CashFlows.Where(l => l.Component == c).Select(l => l.Amount).ToArray();

    [Fact]
    public void Half_pik_pays_half_in_cash_and_accretes_the_rest_into_the_repaid_principal()
    {
        // Year 1: 100,000 × 10% = 10,000 → 5,000 cash, 5,000 capitalized → balance 105,000.
        // Year 2: 105,000 × 10% = 10,500 → 5,250 cash, 5,250 capitalized → balance 110,250.
        // Year 3: 110,250 × 10% = 11,025 → 5,512.50 cash, 5,512.50 capitalized → 115,762.50 repaid.
        // Cash total: 5,000 + 5,250 + 5,512.50 + 115,762.50 = 131,525.
        var preview = FinancialArrangementBuilder.Preview(new(PikNote(50m)));

        preview.IsCalculated.Should().BeTrue(string.Join("; ", preview.Diagnostics.Select(d => d.Message)));
        Amounts(preview, ArrangementCashFlowComponent.Interest).Should().Equal(5_000m, 5_250m, 5_512.50m);
        Amounts(preview, ArrangementCashFlowComponent.CapitalizedInterest).Should().Equal(5_000m, 5_250m, 5_512.50m);
        Amounts(preview, ArrangementCashFlowComponent.Principal).Should().Equal(115_762.50m);
        preview.CashFlows.Single(l => l.Component == ArrangementCashFlowComponent.Principal).Date.Should().Be(Y3);
        preview.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.CapitalizedInterest)
            .Select(l => l.ClosingBalance).Should().Equal(105_000m, 110_250m, 0m);
        preview.CashFlows.Where(l => l.Component == ArrangementCashFlowComponent.CapitalizedInterest)
            .Should().OnlyContain(l => l.RateBasis == "CapitalizedNotCash");

        var totals = preview.Totals!;
        totals.Interest.Should().Be(15_762.50m);
        totals.CapitalizedInterest.Should().Be(15_762.50m);
        totals.Principal.Should().Be(115_762.50m);
        totals.TotalPayments.Should().Be(131_525m, "capitalized interest is not cash and is counted once, inside repaid principal");
        totals.Principal.Should().Be(preview.Definition.Principal + totals.CapitalizedInterest, "repaid principal conserves original plus capitalized amounts");
        totals.FinalBalance.Should().Be(0m);
    }

    [Fact]
    public void Full_pik_pays_no_cash_interest_and_compounds_annually_to_maturity()
    {
        // 100,000 × 1.10³ = 133,100; capitalized 10,000, 11,000 and 12,100.
        var preview = FinancialArrangementBuilder.Preview(new(PikNote(100m)));

        preview.IsCalculated.Should().BeTrue();
        Amounts(preview, ArrangementCashFlowComponent.Interest).Should().BeEmpty();
        Amounts(preview, ArrangementCashFlowComponent.CapitalizedInterest).Should().Equal(10_000m, 11_000m, 12_100m);
        Amounts(preview, ArrangementCashFlowComponent.Principal).Should().Equal(133_100m);
        preview.Totals!.TotalPayments.Should().Be(133_100m);
        preview.Totals.FirstPaymentDate.Should().Be(Y3, "a full PIK note pays no cash until maturity");
    }

    [Fact]
    public void Pik_states_its_capability_and_assumption_and_leaves_accounting_undetermined()
    {
        var preview = FinancialArrangementBuilder.Preview(new(PikNote(50m)));

        var capability = preview.Capabilities.Single(c => c.Capability == FinancialArrangementCapitalizedInterest.CapabilityName);
        capability.Level.Should().Be(ArrangementSupportLevel.Supported);
        capability.Reason.Should().Contain("not determined");
        preview.Capabilities.Single(c => c.Capability == "Accounting").Level.Should().Be(ArrangementSupportLevel.Unsupported);
        preview.Assumptions.Should().Contain(a => a.StartsWith("Payment-in-kind: 50%", StringComparison.Ordinal));
        preview.IsPostable.Should().BeFalse();
        preview.GrantsTransactionAuthority.Should().BeFalse();
    }

    [Fact]
    public void A_definition_without_pik_keeps_its_portable_json_and_capability_list()
    {
        var plain = PikNote(50m) with { CapitalizedInterest = null };
        var json = System.Text.Json.JsonSerializer.Serialize(plain, FinancialArrangementJsonContext.Default.FinancialArrangementDefinition);

        json.Should().NotContain("capitalizedInterest");
        FinancialArrangementBuilder.Preview(new(plain)).Capabilities
            .Should().NotContain(c => c.Capability == FinancialArrangementCapitalizedInterest.CapabilityName);
        FinancialArrangementBuilder.Hash(plain).Should().NotBe(FinancialArrangementBuilder.Hash(PikNote(50m)));
    }

    [Fact]
    public void Floating_pik_with_a_zero_floor_capitalizes_the_all_in_coupon()
    {
        // 200,000 × (4% fixing + 2% spread) × 90/360 = 3,000, fully capitalized; 203,000 repaid on 2026-04-01.
        var definition = new FinancialArrangementDefinition(
            FinancialArrangementTemplates.FloatingRateLoan, "Synthetic PIK floater", "USD", Start, new DateOnly(2026, 4, 1), 200_000m, 0,
            DayCountConvention.Actual360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.Bullet),
            Floating: new("SYNTH-SOFR", 2m, Floor: 0m, Fixings: [new ArrangementRateFixing(Start, 4m, "synthetic-fixing-feed")]))
        {
            CapitalizedInterest = new(100m)
        };

        var preview = FinancialArrangementBuilder.Preview(new(definition));

        preview.IsCalculated.Should().BeTrue(string.Join("; ", preview.Diagnostics.Select(d => d.Message)));
        Amounts(preview, ArrangementCashFlowComponent.CapitalizedInterest).Should().Equal(3_000m);
        Amounts(preview, ArrangementCashFlowComponent.Principal).Should().Equal(203_000m);
        Amounts(preview, ArrangementCashFlowComponent.Interest).Should().BeEmpty();
    }

    [Fact]
    public void Borrower_perspective_signs_cash_and_capitalized_lines_as_paid()
    {
        var preview = FinancialArrangementBuilder.Preview(new(PikNote(50m) with { Perspective = ArrangementPerspective.Borrower }));

        Amounts(preview, ArrangementCashFlowComponent.CapitalizedInterest).Should().Equal(-5_000m, -5_250m, -5_512.50m);
        Amounts(preview, ArrangementCashFlowComponent.Principal).Should().Equal(-115_762.50m);
        preview.Totals!.TotalPayments.Should().Be(131_525m, "borrower totals are net payments");
    }

    public static TheoryData<string, FinancialArrangementDefinition, string> Refusals()
    {
        var note = PikNote(50m);
        return new()
        {
            { "zero share", note with { CapitalizedInterest = new(0m) }, "CapitalizedShareOutOfRange" },
            { "share above 100", note with { CapitalizedInterest = new(150m) }, "CapitalizedShareOutOfRange" },
            { "amortizing template", note with { TemplateId = FinancialArrangementTemplates.FixedRateAmortizingLoan, Repayment = new(ArrangementRepaymentKind.EqualPrincipal) },
                "CapitalizedInterestNotSupportedByTemplate" },
            { "amortizing repayment", note with { TemplateId = FinancialArrangementTemplates.FixedRateAmortizingLoan, Repayment = new(ArrangementRepaymentKind.EqualPrincipal) },
                "CapitalizedInterestRequiresBullet" },
            { "call right", note with { Calls = [new ArrangementCallProvision(Y1, 100m)] }, "CapitalizedInterestWithCallsUnsupported" },
            { "prepayment right", note with { Prepayment = new ArrangementPrepaymentTerms() }, "CapitalizedInterestWithPrepaymentUnsupported" },
            { "holder put", note with { Puts = [new ArrangementPutProvision(Y1, 100m)] }, "CapitalizedInterestWithPutsUnsupported" },
            { "reference-rate floor below a negative spread", new FinancialArrangementDefinition(
                FinancialArrangementTemplates.FloatingRateLoan, "f", "USD", Start, Y1, 100_000m, 0, DayCountConvention.Actual360, ArrangementRateUnit.Percent,
                new(ArrangementRepaymentKind.Bullet), Floating: new("SYNTH-SOFR", -1m, Floor: 0m, FloorCapBasis: ArrangementFloorCapBasis.ReferenceRate,
                    Fixings: [new ArrangementRateFixing(Start, 4m, "feed")])) { CapitalizedInterest = new(100m) },
                "CapitalizedInterestFloorRequired" },
            { "negative coupon", note with { FixedRate = -0.5m }, "CapitalizedInterestNegativeRateUnsupported" },
            { "negative revision", note with { RateRevisions = [new ArrangementRateRevision(Y2, -1m, "synthetic")] }, "CapitalizedInterestNegativeRateUnsupported" },
            { "floater without floor", new FinancialArrangementDefinition(
                FinancialArrangementTemplates.FloatingRateLoan, "f", "USD", Start, Y1, 100_000m, 0, DayCountConvention.Actual360, ArrangementRateUnit.Percent,
                new(ArrangementRepaymentKind.Bullet), Floating: new("SYNTH-SOFR", 2m, Fixings: [new ArrangementRateFixing(Start, 4m, "feed")])) { CapitalizedInterest = new(100m) },
                "CapitalizedInterestFloorRequired" }
        };
    }

    [Theory]
    [MemberData(nameof(Refusals))]
    public void Unsupported_pik_combinations_are_refused_rather_than_approximated(string _, FinancialArrangementDefinition definition, string code)
    {
        var preview = FinancialArrangementBuilder.Preview(new(definition));

        preview.Diagnostics.Should().Contain(d => d.Code == code);
        preview.IsValid.Should().BeFalse();
        preview.CashFlows.Should().BeEmpty();
        preview.Capabilities.Single(c => c.Capability == FinancialArrangementCapitalizedInterest.CapabilityName)
            .Level.Should().Be(ArrangementSupportLevel.Unsupported);
    }

    [Fact]
    public void Floating_pik_with_a_reference_rate_floor_and_nonnegative_spread_is_accepted()
    {
        // Reference floor 0% plus a 2% spread keeps the all-in rate at or above 2%.
        // 200,000 × (4% fixing + 2% spread) × 90/360 = 3,000, fully capitalized; 203,000 repaid.
        var definition = new FinancialArrangementDefinition(
            FinancialArrangementTemplates.FloatingRateLoan, "Synthetic PIK floater", "USD", Start, new DateOnly(2026, 4, 1), 200_000m, 0,
            DayCountConvention.Actual360, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.Bullet),
            Floating: new("SYNTH-SOFR", 2m, Floor: 0m, FloorCapBasis: ArrangementFloorCapBasis.ReferenceRate,
                Fixings: [new ArrangementRateFixing(Start, 4m, "synthetic-fixing-feed")]))
        {
            CapitalizedInterest = new(100m)
        };

        var preview = FinancialArrangementBuilder.Preview(new(definition));

        preview.IsCalculated.Should().BeTrue(string.Join("; ", preview.Diagnostics.Select(d => d.Message)));
        Amounts(preview, ArrangementCashFlowComponent.Principal).Should().Equal(203_000m);
    }

    [Fact]
    public void A_final_payment_that_precedes_the_last_capitalization_is_refused()
    {
        // 2028-01-01 is a Saturday. Preceding moves the final payment to Friday 2027-12-31 while
        // unadjusted accruals end on 2028-01-01, so the engine would repay 100,000 and then capitalize
        // 100,000 × 10% × 365/365 = 10,000 (Actual/365) that is never repaid.
        var definition = new FinancialArrangementDefinition(
            FinancialArrangementTemplates.FixedRateBullet, "Synthetic PIK note", "USD", Y1, Y2, 100_000m, 12,
            DayCountConvention.Actual365, ArrangementRateUnit.Percent, new(ArrangementRepaymentKind.Bullet), FixedRate: 10m,
            Conventions: ScheduleConventionTerms.Empty with { PaymentCalendars = ["WEEKENDS"], BusinessDayConvention = "Preceding", AccrualAdjusted = false })
        {
            CapitalizedInterest = new(100m)
        };

        var preview = FinancialArrangementBuilder.Preview(new(definition), new StaticBusinessDayCalendarSource([BusinessDayCalendars.WeekendsOnly]));

        preview.Diagnostics.Should().Contain(d => d.Code == "CapitalizedInterestAfterFinalRepayment");
        preview.IsValid.Should().BeFalse();
        preview.CashFlows.Should().BeEmpty();
    }

    [Fact]
    public void A_pik_arrangement_round_trips_through_its_evidence_package()
    {
        var request = new FinancialArrangementPreviewRequest(PikNote(50m));
        var package = FinancialArrangementEvidence.Export(request, FinancialArrangementBuilder.Preview(request));

        var replay = FinancialArrangementEvidence.Replay(package);

        replay.Verified.Should().BeTrue(string.Join("; ", replay.Diagnostics.Select(d => d.Message)));
        replay.Replay!.Definition.CapitalizedInterest.Should().Be(new ArrangementCapitalizedInterestTerms(50m));
        replay.Replay.Totals!.TotalPayments.Should().Be(131_525m);
    }
}
