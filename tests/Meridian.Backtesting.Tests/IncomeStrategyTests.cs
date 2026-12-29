using FluentAssertions;
using Meridian.Backtesting.ContractualIncome;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Backtesting.Tests;

public sealed class IncomeStrategyTests
{
    private static readonly DateOnly Start = new(2026, 1, 1);
    private static readonly DateOnly End = Start.AddYears(1);
    private static readonly DateOnly Half = Start.AddMonths(6);
    private static readonly DateTimeOffset Cutoff = new(2026, 1, 1, 16, 0, 0, TimeSpan.Zero);
    private static readonly Guid Bond = new("00000000-0000-0000-0000-000000000001");
    private static readonly Guid Loan = new("00000000-0000-0000-0000-000000000002");
    private static readonly ContractualCashFlowStream Fixed = new("main", 1000, 6, DayCountConvention.Thirty360, .08m);
    private static readonly ContractualCashFlowRequest Request = new(Start, Cutoff);
    private static readonly IncomeStudy Study = new(Start, Cutoff, End, Curve(SecurityCurveKind.Discount, .96m),
        1100, 1, 1, IncomeObjective.CarryAndRoll);

    [Fact]
    public void Coupon_alone_reverses_same_price_selection_and_portfolio_wealth()
    {
        var loan = Candidate(Loan, Fixed with { FixedRate = .06m });
        var low = IncomeStrategy.Evaluate(Study, [Candidate(Bond, Fixed with { FixedRate = .04m }), loan]);
        var high = IncomeStrategy.Evaluate(Study, [Candidate(Bond, Fixed), loan]);

        low.Decisions.First().Candidate.BaseRun.SubjectId.Should().Be(Loan);
        high.Decisions.First().Candidate.BaseRun.SubjectId.Should().Be(Bond);
        low.Base.EndingValue.Should().Be(1160);
        high.Base.EndingValue.Should().Be(1180);
        high.Base.Totals.ScheduledPrincipal.Should().Be(1000);
        high.Base.Totals.Profit.Should().Be(80);
        high.Base.Return.Should().Be(80m / 1100);
        high.Base.GrossReceipts[End].Should().Be(1040);
        high.Base.Totals.TerminalValue.Should().Be(0);
        high.IsPostable.Should().BeFalse();
    }

    [Fact]
    public void Premium_call_flips_defensive_choice_and_stops_funding_on_payoff()
    {
        var callable = WithExercise(CashFlowExerciseSide.Call, 100) with { DirtyCost = 1050 };
        var loan = Candidate(Loan, Fixed with { FixedRate = .02m });
        var study = Study with { FundingRate = .01m };
        var carry = IncomeStrategy.Evaluate(study, [callable, loan]);
        var defensive = IncomeStrategy.Evaluate(study with { Objective = IncomeObjective.LowerScenarioReturn }, [callable, loan]);

        carry.Decisions.First().Candidate.Should().Be(callable);
        var comparison = carry.Decisions.First().LifetimeComparison!;
        comparison.LeftReplayVerified.Should().BeTrue();
        comparison.RightReplayVerified.Should().BeTrue();
        comparison.TotalDelta.Should().Be(-40);
        carry.Base.Totals.Profit.Should().Be(19.5m);
        carry.Stress.Totals.FundingCost.Should().Be(10.5m * 181 / 365);
        carry.Stress.Totals.Redemption.Should().Be(1000);
        carry.Stress.Totals.ScheduledPrincipal.Should().Be(0);
        carry.Stress.GrossReceipts.Should().ContainSingle().Which.Value.Should().Be(1040);
        carry.Stress.Totals.Profit.Should().BeApproximately(-15.207m, .001m);
        defensive.Decisions.First().Candidate.Should().Be(loan);
        defensive.Stress.Totals.Profit.Should().Be(10);
    }

    [Fact]
    public void Put_premium_is_separate_from_coupon_and_displaces_remaining_payments()
    {
        var result = IncomeStrategy.Evaluate(Study with { Horizon = Half }, [WithExercise(CashFlowExerciseSide.Put, 103)]);
        result.Base.Totals.TerminalValue.Should().BeGreaterThan(0);
        result.Stress.Totals.TerminalValue.Should().Be(0);
        result.Stress.Totals.RedemptionPremium.Should().Be(30);
        result.Stress.Totals.CashInterest.Should().Be(40);
        result.Stress.EndingValue.Should().Be(1170);
    }

    [Fact]
    public void Roll_uses_remaining_tenor_and_shocks_only_unpaid_flows()
    {
        var candidate = Candidate(Bond, Fixed) with { StressSpreadShiftBps = 200 };
        var result = IncomeStrategy.Evaluate(Study with { Horizon = Half, StressRateShiftBps = 100 }, [candidate]);
        var rolled = 1040m * (1 - .04m * (184m / 365));
        result.Base.Totals.RolledValue.Should().BeApproximately(rolled, .000001m);
        result.Base.EndingValue.Should().BeApproximately(140 + rolled, .000001m);
        result.Stress.Totals.RateImpact.Should().BeNegative();
        result.Stress.Totals.SpreadImpact.Should().BeNegative();
        result.Stress.EndingValue.Should().BeApproximately(140 + rolled * (decimal)Math.Exp(-.03 * 184 / 365), .000001m);
        result.Stress.EndingValue.Should().Be(Study.Budget + result.Stress.Totals.Profit);
    }

    [Fact]
    public void Amortization_and_pik_separate_income_from_capital_and_change_ranking()
    {
        var pik = Candidate(Loan, Fixed with { FixedRate = .1m, PikFraction = .5m });
        var amortizing = Candidate(Bond, Fixed with { Amortization = CashFlowAmortization.EqualPrincipal });
        var income = IncomeStrategy.Evaluate(Study with { Objective = IncomeObjective.NetCashIncome }, [pik, amortizing]);
        var total = IncomeStrategy.Evaluate(Study, [pik, amortizing]);

        income.Decisions.First().Candidate.Should().Be(amortizing);
        income.Base.GrossReceipts[Half].Should().Be(540);
        income.Base.Totals.CashInterest.Should().Be(60);
        total.Decisions.First().Candidate.Should().Be(pik);
        total.Base.Totals.CashInterest.Should().Be(50.625m);
        total.Base.Totals.CapitalizedInterest.Should().Be(50.625m);
        total.Base.Totals.ScheduledPrincipal.Should().Be(1050.625m);
        total.Base.Totals.Profit.Should().Be(101.25m);
    }

    [Fact]
    public void Prepayment_reduces_private_loan_income_and_earns_only_declared_penalty()
    {
        var stream = Fixed with { PrepaymentAllowed = true, PrepaymentPenaltyRate = .02m };
        var early = Request with { Prepayments = [new("main", Half, End, CashFlowPrepaymentMethod.Amount, 500)] };
        var loan = Candidate(Loan, stream) with { StressRun = Run(Loan, stream, early) };
        var result = IncomeStrategy.Evaluate(Study, [loan]);
        result.Base.Totals.Profit.Should().Be(80);
        result.Stress.Totals.Prepayment.Should().Be(500);
        result.Stress.Totals.PrepaymentPenalty.Should().Be(10);
        result.Stress.Payments[Half].Should().Be(new IncomePayment(40, 500, 0, 10));
        result.Stress.Totals.CashInterest.Should().Be(60);
        result.Stress.Totals.Profit.Should().Be(70);
    }

    [Fact]
    public void Floating_floor_and_cap_bind_on_observed_and_projected_resets()
    {
        var forward = Curve(SecurityCurveKind.Forward, .04m);
        var floating = Fixed with
        {
            FixedRate = null,
            IndexName = "SOFR",
            Resets = [new(Start, .01m)],
            SpreadBps = 100,
            Floor = .03m,
            Cap = .06m
        };
        var pinned = Request with { CurvePins = [new("SOFR", forward.Definition.CurveId, forward.Version.CurveVersionId)] };
        var candidate = new IncomeCandidate(Run(Bond, floating, pinned, curves: [forward]), 1000, Cutoff, "fixture", 1,
            StressRun: Run(Bond, floating, pinned with { RateScenario = StructuredCashFlowScenario.Up300 }, curves: [forward]));
        var result = IncomeStrategy.Evaluate(Study, [candidate]);
        result.Base.GrossReceipts[Half].Should().Be(15);
        result.Base.Totals.Profit.Should().Be(40);
        result.Stress.Totals.Profit.Should().Be(45);
        Assert.Throws<ArgumentException>(() => IncomeStrategy.Evaluate(Study, [Candidate(Bond, floating)]))
            .Message.Should().Contain("ForwardCurveMissing");
    }

    [Fact]
    public void Mixed_portfolio_obeys_limits_conserves_cash_and_breaks_ties_by_identity()
    {
        var study = Study with { Budget = 5000, MaxPositions = 2, MaxWeight = .5m };
        var loan = Candidate(Loan, Fixed) with { EntryCostBps = 50 };
        var bond = Candidate(Bond, Fixed) with { EntryCostBps = 50, AvailableUnits = 10 };
        var result = IncomeStrategy.Evaluate(study, [loan, bond]);
        result.Decisions.Select(d => d.Units).Should().Equal(2, 1);
        result.Decisions.First().Candidate.Should().Be(bond);
        result.Uninvested.Should().Be(1985);
        result.Base.Totals.EntryCost.Should().Be(15);
        result.Base.GrossReceipts[Half].Should().Be(120);
        result.Base.EndingValue.Should().Be(5225);
        result.Base.Return.Should().Be(.045m);
        IncomeStrategy.Evaluate(study, [bond, loan]).Should().BeEquivalentTo(result);
    }

    [Fact]
    public void Hurdle_cost_and_liquidity_can_leave_everything_in_cash()
    {
        var bond = Candidate(Bond, Fixed) with { AvailableUnits = 0 };
        var loan = Candidate(Loan, Fixed) with { EntryCostBps = 800 };
        var result = IncomeStrategy.Evaluate(Study, [bond, loan]);
        result.Decisions.Select(d => d.Reason).Should().Equal("NoLiquidity", "BelowHurdle");
        result.Uninvested.Should().Be(Study.Budget);
        result.Base.Return.Should().Be(0);
        result.Stress.EndingCash.Should().Be(Study.Budget);
    }

    [Fact]
    public void Fail_closed_on_stale_or_forward_looking_inputs_and_uncovered_tenor()
    {
        var bond = Candidate(Bond, Fixed);
        foreach (var quote in new[] { Cutoff.AddDays(-1), Cutoff.AddTicks(1) })
            Assert.Throws<ArgumentException>(() => IncomeStrategy.Evaluate(Study, [bond with { QuotedAt = quote }]));
        var curve = Study.DiscountCurve;
        var future = curve with { Version = curve.Version with { RecordedAt = Cutoff.AddTicks(1) } };
        Assert.Throws<ArgumentException>(() => IncomeStrategy.Evaluate(Study with { DiscountCurve = future }, [bond]));
        SecurityCurvePointDto[] points = [new(Half, .98m)];
        var shortCurve = curve with
        {
            Version = curve.Version with
            {
                Points = points,
                ContentSha256 = SecurityCurveRules.ContentSha256(Start, points)
            }
        };
        Assert.Throws<ArgumentException>(() => IncomeStrategy.Evaluate(Study with { Horizon = Half, DiscountCurve = shortCurve }, [bond]))
            .Message.Should().Contain("remaining tenor");
    }

    [Fact]
    public void Refuse_relabelled_tampered_duplicate_or_mismatched_packets()
    {
        var bond = Candidate(Bond, Fixed);
        var run = bond.BaseRun;
        var relabelled = run with { SubjectId = Loan };
        var tampered = run with { Result = run.Result with { Events = run.Result.Events.Skip(1).ToArray() } };
        Assert.Throws<ArgumentException>(() => IncomeStrategy.Evaluate(Study, [bond, bond]));
        Assert.Throws<ArgumentException>(() => IncomeStrategy.Evaluate(Study, [bond with { BaseRun = relabelled }]));
        Assert.Throws<ArgumentException>(() => IncomeStrategy.Evaluate(Study, [bond with { BaseRun = tampered }]));
        var changed = Run(Bond, Fixed with { FixedRate = .12m }, Request);
        Assert.Throws<ArgumentException>(() => IncomeStrategy.Evaluate(Study, [bond with { StressRun = changed }]));
    }

    [Fact]
    public void Unsupported_economics_cannot_silently_enter_the_universe()
    {
        var bond = Candidate(Bond, Fixed);
        foreach (var unsupported in new[]
        {
            Candidate(Loan, Fixed with { ExchangesPrincipal = false }),
            Candidate(Loan, Fixed with { Direction = CashFlowLegDirection.Pay }),
            Candidate(Loan, Fixed with { SpreadBps = 50 }),
            Candidate(Loan, Fixed with { IndexName = "SOFR" }),
            new IncomeCandidate(Run(Loan, Fixed, Request with { Horizon = Half }), 1000, Cutoff, "fixture", 1),
            new IncomeCandidate(Run(Loan, Fixed, Request with { ContractOverride = bond.BaseRun.Contract }), 1000, Cutoff, "fixture", 1)
        })
            Assert.Throws<ArgumentException>(() => IncomeStrategy.Evaluate(Study, [bond, unsupported]));
    }

    [Fact]
    public void Entry_after_coupon_excludes_same_day_receipts()
    {
        var contract = new ContractualCashFlowContract(Start.AddYears(-1), End, "USD", [Fixed]);
        var result = ContractualCashFlowEngine.Calculate(contract, Request, sourceVersion: $"security:{Bond}:version:1");
        result.Events.First().Date.Should().Be(Start);
        var run = new ContractualCashFlowRun(Guid.NewGuid(), "Security", Bond, Cutoff, contract, Request, result);
        var study = IncomeStrategy.Evaluate(Study, [new(run, 1000, Cutoff, "fixture", 1)]);
        study.Base.GrossReceipts.Should().NotContainKey(Start);
        study.Base.Totals.CashInterest.Should().Be(80);
        study.Base.Totals.Profit.Should().Be(80);
    }

    [Fact]
    public void Discount_purchase_releases_half_the_cost_after_half_the_principal()
    {
        var loan = Candidate(Loan, Fixed with { Amortization = CashFlowAmortization.EqualPrincipal }) with { DirtyCost = 900 };
        var study = IncomeStrategy.Evaluate(Study with { FundingRate = .05m }, [loan]);
        study.Base.Totals.FundingCost.Should().Be((900 * 181 + 450 * 184) * .05m / 365);
    }

    [Fact]
    public void Pinned_curve_must_project_the_floaters_index()
    {
        var forward = Curve(SecurityCurveKind.Forward, .04m);
        var wrong = forward with { Definition = forward.Definition with { IndexName = "Other" } };
        var floating = Fixed with { FixedRate = null, IndexName = "SOFR" };
        var request = Request with { CurvePins = [new("SOFR", wrong.Definition.CurveId, wrong.Version.CurveVersionId)] };
        var run = Run(Bond, floating, request, curves: [wrong]);
        run.Result.IsCalculated.Should().BeTrue();
        Assert.Throws<ArgumentException>(() => IncomeStrategy.Evaluate(Study, [new(run, 1000, Cutoff, "fixture", 1)]))
            .Message.Should().Contain("Forward index mismatch");
    }

    [Fact]
    public void Advance_hidden_by_larger_coupon_still_requires_additional_funding()
    {
        var candidate = Candidate(Loan, Fixed with { Advances = [new(Half, 10)] });
        candidate.BaseRun.Result.Events.First().NetCash.Should().Be(30);
        Assert.Throws<ArgumentException>(() => IncomeStrategy.Evaluate(Study, [candidate]))
            .Message.Should().Contain("principal advances");
    }

    [Fact]
    public void Dated_reference_bounds_and_spread_change_portfolio_selection()
    {
        var forward = Curve(SecurityCurveKind.Forward, .04m);
        var floating = Fixed with { FixedRate = null, IndexName = "SOFR", SpreadBps = 100 };
        var stepped = floating with
        {
            BoundSteps = [new(Half, null, null, .06m, null)],
            SpreadSteps = [new(Half, 200)]
        };
        var request = Request with { CurvePins = [new("SOFR", forward.Definition.CurveId, forward.Version.CurveVersionId)] };
        IncomeCandidate Floater(ContractualCashFlowStream stream) =>
            new(Run(Bond, stream, request, curves: [forward]), 1000, Cutoff, "fixture", 1);
        var loan = Candidate(Loan, Fixed with { FixedRate = .06m });
        var level = IncomeStrategy.Evaluate(Study, [Floater(floating), loan]);
        var reset = IncomeStrategy.Evaluate(Study, [Floater(stepped), loan]);

        level.Decisions.First().Candidate.Should().Be(loan);
        level.Base.Totals.Profit.Should().Be(60);
        reset.Decisions.First().Candidate.BaseRun.SubjectId.Should().Be(Bond);
        reset.Base.GrossReceipts[Half].Should().Be(25);
        reset.Base.GrossReceipts[End].Should().Be(1040);
        reset.Base.Totals.Profit.Should().Be(65);
    }

    [Fact]
    public void Stress_comparison_requires_distinct_verified_packets()
    {
        var candidate = WithExercise(CashFlowExerciseSide.Put, 103);
        var stress = candidate.StressRun!;
        var sameId = stress with { RunId = candidate.BaseRun.RunId };
        var tampered = stress with { Result = stress.Result with { Events = [stress.Result.Events[0] with { CashInterest = 999 }] } };
        Assert.Throws<ArgumentException>(() => IncomeStrategy.Evaluate(Study, [candidate with { StressRun = sameId }]));
        Assert.Throws<ArgumentException>(() => IncomeStrategy.Evaluate(Study, [candidate with { StressRun = tampered }]))
            .Message.Should().Contain("replay mismatch");
    }

    [Fact]
    public void Valid_hash_cannot_admit_late_observations_or_undated_curve_evidence()
    {
        var curve = Study.DiscountCurve;
        var observation = new SecurityRateObservationDto("fixture", "reviewed", .04m, "0.04",
            SecurityRateUnit.Fraction, "fraction", Start, Cutoff, Start, null, Cutoff, "raw",
            SecurityRateObservationKind.Assumption, "USD");
        IncomeStudy WithObservation(SecurityRateObservationDto source)
        {
            var point = curve.Version.Points.Single() with
            {
                RateEvidence = new(source, SecurityRateConstructionMethod.ReviewedDiscountFactors, "fixture", "test")
            };
            var version = curve.Version with { Points = [point], ContentSha256 = SecurityCurveRules.ContentSha256(Start, [point]) };
            return Study with { DiscountCurve = curve with { Version = version } };
        }
        var bond = Candidate(Bond, Fixed);
        IncomeStrategy.Evaluate(WithObservation(observation), [bond]).Base.Totals.Profit.Should().Be(80);
        foreach (var invalid in new[]
        {
            WithObservation(observation with { RetrievedAt = Cutoff.AddTicks(1) }),
            WithObservation(observation with { PublishedAt = Cutoff.AddTicks(1) }),
            WithObservation(observation with { ObservationDate = Start.AddDays(1) }),
            WithObservation(observation with { VintageDate = Start.AddDays(1) }),
            Study with { DiscountCurve = curve with { Version = curve.Version with { RecordedAt = default } } },
            Study with { DiscountCurve = curve with { Definition = curve.Definition with { CreatedAt = default } } }
        })
            Assert.Throws<ArgumentException>(() => IncomeStrategy.Evaluate(invalid, [bond]));
    }

    private static IncomeCandidate WithExercise(CashFlowExerciseSide side, decimal price)
    {
        ContractualExerciseEntry[] terms = [new(side, Half, null, CashFlowExerciseStyle.European, price, "main")];
        var exercise = Request with { Exercises = [new(side, Half, "main", Half, Half, 1000)] };
        return new(Run(Bond, Fixed, Request, terms), 1000, Cutoff, "fixture", 1,
            StressRun: Run(Bond, Fixed, exercise, terms));
    }

    private static IncomeCandidate Candidate(Guid id, ContractualCashFlowStream stream) =>
        new(Run(id, stream, Request), 1000, Cutoff, "fixture", 1);

    private static ContractualCashFlowRun Run(Guid id, ContractualCashFlowStream stream, ContractualCashFlowRequest request,
        ContractualExerciseEntry[]? terms = null, CashFlowCurveSnapshot[]? curves = null)
    {
        var contract = new ContractualCashFlowContract(Start, End, "USD", [stream], terms);
        var version = id == Loan ? $"loan:{id}:terms:1:servicing:1" : $"security:{id}:version:1";
        var result = ContractualCashFlowEngine.Calculate(contract, request, curves: curves, sourceVersion: version);
        return new(Guid.NewGuid(), id == Loan ? "Loan" : "Security", id, Cutoff, contract, request, result);
    }

    private static CashFlowCurveSnapshot Curve(SecurityCurveKind kind, decimal value)
    {
        var id = Guid.NewGuid();
        var key = kind == SecurityCurveKind.Discount ? "USD" : "SOFR";
        SecurityCurvePointDto[] points = [new(End, value)];
        return new(new(id, key, kind, "USD", kind == SecurityCurveKind.Forward ? key : null, null, "Actual365",
                SecurityCurveInterpolation.Linear, "fixture", null, "test", Cutoff),
            new(Guid.NewGuid(), id, key, 1, Start, Cutoff, Cutoff, "fixture", "test", points,
                SecurityCurveRules.ContentSha256(Start, points)));
    }

    [Fact]
    public void Dated_withdrawal_switches_from_bullet_to_amortizing_loan_on_payment_day()
    {
        var bullet = Candidate(Bond, Fixed);
        var loan = Candidate(Loan, Fixed with { Amortization = CashFlowAmortization.EqualPrincipal });
        var needs = Study with { Withdrawals = new Dictionary<DateOnly, decimal> { [Half] = 600, [End] = 300 } };
        var unconstrained = IncomeStrategy.Evaluate(Study, [bullet, loan]);
        unconstrained.Decisions.First().Units.Should().Be(1);
        unconstrained.Coverage.Should().BeEmpty();

        var result = IncomeStrategy.Evaluate(needs, [bullet, loan]);
        result.Decisions.First().Reason.Should().Be("CashReserve");
        result.Decisions.Last().Units.Should().Be(1);
        result.Coverage.First().BaseCash.Should().Be(40);
        result.Coverage.Last().StressCash.Should().Be(260);
        result.Base.EndingValue.Should().Be(1160);
        var early = needs with { Withdrawals = new Dictionary<DateOnly, decimal> { [Half.AddDays(-1)] = 600 } };
        IncomeStrategy.Evaluate(early, [loan]).Uninvested.Should().Be(1100);
    }

    [Fact]
    public void Stress_continuation_cannot_use_a_base_only_redemption_to_fund_a_withdrawal()
    {
        var call = WithExercise(CashFlowExerciseSide.Call, 100);
        var redeemed = call with { BaseRun = call.StressRun!, StressRun = call.BaseRun };
        var needs = Study with { Withdrawals = new Dictionary<DateOnly, decimal> { [Half] = 500 } };
        IncomeStrategy.Evaluate(needs, [redeemed]).Decisions.Single().Reason.Should().Be("CashReserve");
        var calledBoth = redeemed with { StressRun = null };
        var covered = IncomeStrategy.Evaluate(needs, [calledBoth]);
        covered.Coverage.First().StressCash.Should().Be(640);
        covered.Coverage.Last().BaseCash.Should().Be(covered.Base.EndingCash - 500);
    }

    [Theory]
    [InlineData(IncomeAllocationMethod.GreedyV1)]
    [InlineData(IncomeAllocationMethod.ScenarioOptimizedV1)]
    public void Reserve_sizes_whole_units_and_accounts_for_horizon_funding(IncomeAllocationMethod method)
    {
        var candidate = Candidate(Bond, Fixed) with { AvailableUnits = 4 };
        var needs = Study with
        {
            AllocationMethod = method,
            Budget = 4000,
            FundingRate = .01m,
            Withdrawals = new Dictionary<DateOnly, decimal> { [Half] = 1100 }
        };
        var result = IncomeStrategy.Evaluate(needs, [candidate]);
        result.Decisions.Single().Units.Should().Be(3);
        result.Coverage.First().BaseCash.Should().Be(20);
        result.Coverage.Last().BaseCash.Should().Be(3110);
        result.Coverage.Last().BaseCash.Should().Be(result.Base.EndingCash - 1100);
    }

    [Fact]
    public void Invalid_or_unfunded_withdrawals_fail_closed()
    {
        foreach (var (date, amount) in new[] { (Start, 1m), (End.AddDays(1), 1m), (End, 0m), (Half, 1101m) })
        {
            var needs = Study with { Withdrawals = new Dictionary<DateOnly, decimal> { [date] = amount } };
            Assert.Throws<ArgumentException>(() => IncomeStrategy.Evaluate(needs, [Candidate(Bond, Fixed)]));
        }
    }

    [Fact]
    public void Two_holdings_share_a_single_cash_reserve()
    {
        var loan = Candidate(Loan, Fixed with { Amortization = CashFlowAmortization.EqualPrincipal });
        var bullet = Candidate(Bond, Fixed);
        var study = Study with
        {
            Budget = 2000,
            MaxPositions = 2,
            Withdrawals = new Dictionary<DateOnly, decimal> { [Half] = 580 }
        };
        var exact = IncomeStrategy.Evaluate(study, [loan, bullet]);
        exact.Decisions.Should().OnlyContain(d => d.Units == 1);
        exact.Coverage.First().BaseCash.Should().Be(0);
        var higher = study with { Withdrawals = new Dictionary<DateOnly, decimal> { [Half] = 581 } };
        var constrained = IncomeStrategy.Evaluate(higher, [loan, bullet]);
        constrained.Decisions.Last().Reason.Should().Be("CashReserve");
        constrained.Coverage.First().BaseCash.Should().Be(459);
    }

    private static IncomeCandidate[] Complementary(decimal rate)
    {
        var stream = new ContractualCashFlowStream("main", 100, 6, DayCountConvention.Thirty360, rate);
        ContractualExerciseEntry[] terms = [new(CashFlowExerciseSide.Call, Half, null, CashFlowExerciseStyle.European, 100, "main")];
        var called = Request with { Exercises = [new(CashFlowExerciseSide.Call, Half, "main", Half, Half, 100)] };
        var other = new Guid("00000000-0000-0000-0000-000000000003");
        return [
            new(Run(Bond, stream, called, terms), 100, Cutoff, "fixture", 1, StressRun: Run(Bond, stream, Request, terms)),
            new(Run(other, stream, Request, terms), 100, Cutoff, "fixture", 1, StressRun: Run(other, stream, called, terms))
        ];
    }

    private static IncomeStudy Joint(decimal withdrawal = 110) => Study with
    {
        AllocationMethod = IncomeAllocationMethod.ScenarioOptimizedV1,
        Objective = IncomeObjective.LowerScenarioReturn,
        Budget = 200,
        MaxPositions = 2,
        Withdrawals = new Dictionary<DateOnly, decimal> { [Half] = withdrawal }
    };

    [Fact]
    public void Complementary_calls_cover_a_need_neither_holding_can_fund_alone()
    {
        var pair = Complementary(.10m);
        var study = Joint();
        IncomeStrategy.Evaluate(study with { AllocationMethod = IncomeAllocationMethod.GreedyV1 }, pair)
            .Uninvested.Should().Be(200);
        foreach (var candidate in pair)
            IncomeStrategy.Evaluate(study, [candidate]).Uninvested.Should().Be(200);
        foreach (var order in new[] { pair, pair.Reverse().ToArray() })
        {
            var result = IncomeStrategy.Evaluate(study, order);
            result.Decisions.Select(d => d.Units).Should().Equal(1, 1);
            result.Coverage.Should().Equal(new IncomeCoverage(Half, 110, 0, 0), new IncomeCoverage(End, 0, 105, 105));
            result.Base.Return.Should().Be(.075m);
            result.Stress.Totals.Profit.Should().Be(15);
            result.Optimization!.Solver.RuntimeVersion.Should().NotBeNullOrEmpty();
        }
    }

    [Fact]
    public void Joint_limits_and_settlement_dates_can_force_cash()
    {
        var pair = Complementary(.10m);
        foreach (var study in new[]
        {
            Joint(110.01m), Joint() with { MaxPositions = 1 }, Joint() with { MaxWeight = .49m },
            Joint() with { MinimumScore = .05m },
            Joint() with { Withdrawals = new Dictionary<DateOnly, decimal> { [Half.AddDays(-1)] = 110 } }
        })
            IncomeStrategy.Evaluate(study, pair).Uninvested.Should().Be(200);
        IncomeStrategy.Evaluate(Joint(105), [pair[0]]).Uninvested.Should().Be(100);
    }

    [Fact]
    public void Generated_portfolios_match_independent_whole_unit_enumeration()
    {
        var random = new Random(4905);
        for (var i = 0; i < 100; i++)
        {
            var coupon = random.Next(1, 1001) / 100m;
            var withdrawal = 100 + 2 * coupon;
            var study = Joint(withdrawal);
            var result = IncomeStrategy.Evaluate(study, Complementary(coupon / 50));
            var profits = from a in new[] { 0, 1 }
                          from b in new[] { 0, 1 }
                          let cash = 200 - 100 * (a + b) + coupon * (a + b) - withdrawal
                          where cash + 100 * a >= 0 && cash + 100 * b >= 0
                          select coupon * Math.Min(a + 2 * b, 2 * a + b);
            Math.Min(result.Base.Totals.Profit, result.Stress.Totals.Profit).Should().Be(profits.Max());
        }
    }

    [Theory]
    [InlineData(IncomeObjective.NetCashIncome, 2)]
    [InlineData(IncomeObjective.CarryAndRoll, 2)]
    [InlineData(IncomeObjective.LowerScenarioReturn, 1)]
    public void Objective_applies_to_the_same_portfolio_across_paths(IncomeObjective objective, int expectedSecond)
    {
        var pair = Complementary(.10m).Select(c => c with { AvailableUnits = 2 }).ToArray();
        var result = IncomeStrategy.Evaluate(Joint() with { Objective = objective, Withdrawals = null }, pair);
        result.Decisions.Single(d => d.Candidate == pair[1]).Units.Should().Be(expectedSecond);
    }

    [Fact]
    public void Residual_marks_cannot_pay_funding_even_without_withdrawals()
    {
        var candidate = Candidate(Bond, Fixed) with { DirtyCost = 800 };
        var study = Study with
        {
            AllocationMethod = IncomeAllocationMethod.ScenarioOptimizedV1,
            Budget = 800,
            Horizon = Half,
            FundingRate = .12m
        };
        var result = IncomeStrategy.Evaluate(study, [candidate]);
        result.Decisions.Single().Score.Should().BePositive();
        result.Uninvested.Should().Be(800);
        result.Coverage.Should().Equal(new IncomeCoverage(Half, 0, 800, 800));
    }

    [Fact]
    public void Net_income_excludes_principal_gains_and_deducts_entry_costs()
    {
        var discount = Candidate(Bond, Fixed with { FixedRate = .04m }) with { DirtyCost = 900 };
        var income = Candidate(Loan, Fixed) with { EntryCostBps = 100 };
        var study = Study with { AllocationMethod = IncomeAllocationMethod.ScenarioOptimizedV1 };
        var carry = IncomeStrategy.Evaluate(study, [discount, income]);
        carry.Optimization!.Objective.Should().Be(140);
        var net = IncomeStrategy.Evaluate(study with { Objective = IncomeObjective.NetCashIncome }, [discount, income]);
        net.Optimization!.Objective.Should().Be(70);
        net.Uninvested.Should().Be(90);
    }

    [Fact]
    public void Named_call_changes_defensive_ranking_but_never_reselects_inside_a_path()
    {
        var exercised = WithExercise(CashFlowExerciseSide.Call, 101);
        var bond = exercised with { StressRun = null };
        var loan = Candidate(Loan, Fixed with { FixedRate = .06m });
        var call = new IncomeStressPath("Early call", 0, new Dictionary<Guid, IncomePathOverride>
        {
            [bond.BaseRun.RunId] = new(exercised.StressRun)
        });
        var study = Study with { AdditionalPaths = [call] };
        var carry = IncomeStrategy.Evaluate(study, [bond, loan]);
        carry.Base.EndingValue.Should().Be(1180);
        carry.Stress.EndingValue.Should().Be(1180);
        var early = carry.AdditionalScenarios[call.Name];
        early.EndingValue.Should().Be(1150);
        early.Payments.Should().ContainSingle().Which.Value.Should().Be(new IncomePayment(40, 1000, 10, 0));
        var robust = IncomeStrategy.Evaluate(study with { Objective = IncomeObjective.LowerScenarioReturn }, [bond, loan]);
        robust.Decisions.Single(d => d.Units == 1).Candidate.Should().Be(loan);
        robust.AdditionalScenarios[call.Name].EndingValue.Should().Be(1160);
        robust.Decisions.Single(d => d.Candidate == bond).Score.Should().Be(.05m);
    }

    [Theory]
    [InlineData(IncomeAllocationMethod.GreedyV1)]
    [InlineData(IncomeAllocationMethod.ScenarioOptimizedV1)]
    public void Residual_exit_cost_changes_choice_without_spending_cash_or_charging_paid_principal(IncomeAllocationMethod method)
    {
        var study = Study with { Horizon = Half, AllocationMethod = method, StressRateShiftBps = 100 };
        var bond = Candidate(Bond, Fixed) with { ExitCostBps = 300 };
        var loan = Candidate(Loan, Fixed with { FixedRate = .06m });
        var report = IncomeStrategy.Evaluate(study, [bond, loan]);
        report.Decisions.Single(d => d.Units == 1).Candidate.Should().Be(loan);
        var held = IncomeStrategy.Evaluate(study, [bond]);
        foreach (var path in new[] { held.Base, held.Stress })
        {
            path.Totals.ExitCost.Should().Be(path.Totals.GrossTerminalValue * .03m);
            var a = path.Totals;
            (a.EntryEdge + a.CarryAndRoll + a.RateImpact + a.SpreadImpact - a.FundingCost - a.ExitCost)
                .Should().BeApproximately(a.Profit, .00000001m);
            path.EndingCash.Should().Be(140);
            path.EndingValue.Should().Be(140 + path.Totals.TerminalValue);
            path.EndingValue.Should().Be(study.Budget + path.Totals.Profit);
        }
        held.Stress.Totals.ExitCost.Should().BeLessThan(held.Base.Totals.ExitCost);
        IncomeStrategy.Evaluate(Study, [bond]).Base.Totals.ExitCost.Should().Be(0);
    }

    [Theory]
    [InlineData(IncomeAllocationMethod.GreedyV1)]
    [InlineData(IncomeAllocationMethod.ScenarioOptimizedV1)]
    public void Income_hurdle_can_also_require_capital_preservation(IncomeAllocationMethod method)
    {
        var premium = Candidate(Bond, Fixed) with { DirtyCost = 1090 };
        var study = Study with { AllocationMethod = method, Objective = IncomeObjective.NetCashIncome };
        IncomeStrategy.Evaluate(study, [premium]).Base.Totals.Profit.Should().Be(-10);
        var screened = IncomeStrategy.Evaluate(study with { MinimumReturn = 0 }, [premium]);
        screened.Decisions.Single().Reason.Should().Be("BelowReturnFloor");
        screened.Uninvested.Should().Be(1100);
    }

    [Fact]
    public void Short_curve_can_mark_remaining_tenor_without_inventing_entry_attribution()
    {
        var curve = Study.DiscountCurve;
        SecurityCurvePointDto[] points = [new(Half.AddDays(5), .98m)];
        var version = curve.Version with { Points = points, ContentSha256 = SecurityCurveRules.ContentSha256(Start, points) };
        var study = Study with { Horizon = Half, DiscountCurve = curve with { Version = version } };
        var totals = IncomeStrategy.Evaluate(study, [Candidate(Bond, Fixed)]).Base.Totals;
        totals.EntryModelValue.Should().BeNull();
        totals.CarryAndRoll.Should().BeNull();
        totals.TerminalValue.Should().BePositive();
    }

    [Fact]
    public void Additional_paths_refuse_unverified_evidence_and_unsupported_allocation_modes()
    {
        var bond = Candidate(Bond, Fixed);
        var path = new IncomeStressPath("Rates", 50, new Dictionary<Guid, IncomePathOverride>());
        var study = Study with { AdditionalPaths = [path] };
        var changed = Run(Bond, Fixed with { FixedRate = .12m }, Request);
        foreach (var invalid in new[]
        {
            study with { AllocationMethod = IncomeAllocationMethod.ScenarioOptimizedV1 },
            study with { Withdrawals = new Dictionary<DateOnly, decimal> { [Half] = 5 } },
            study with { AdditionalPaths = [path, path] },
            study with { AdditionalPaths = [path with { Overrides = new Dictionary<Guid, IncomePathOverride>
                { [bond.BaseRun.RunId] = new(changed) } }] },
            study with { AdditionalPaths = [path with { Overrides = new Dictionary<Guid, IncomePathOverride>
                { [Guid.Empty] = new() } }] }
        })
            Assert.Throws<ArgumentException>(() => IncomeStrategy.Evaluate(invalid, [bond]));
        Assert.Throws<ArgumentException>(() => IncomeStrategy.Evaluate(study, [bond with { ExitCostBps = -1 }]));
        Assert.Throws<ArgumentException>(() => IncomeStrategy.Evaluate(study, [bond with { ExitCostBps = 10000 }]));
    }
}
