using System.Diagnostics.CodeAnalysis;
using FluentAssertions;
using Meridian.Backtesting.ContractualIncome;
using Meridian.Backtesting.EmbeddedOptions;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.CashFlows;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Backtesting.Tests;

public sealed class EmbeddedOptionStrategyTests
{
    private static readonly DateOnly Start = new(2026, 1, 1);
    private static readonly DateOnly Horizon = Start.AddYears(2);
    private static readonly DateOnly Maturity = Start.AddYears(7);
    private static readonly DateTimeOffset Cutoff = new(2026, 1, 1, 16, 0, 0, TimeSpan.Zero);
    private static readonly ContractualCashFlowStream Coupon = new("main", 1000, 6, DayCountConvention.Thirty360, .06m);
    private static readonly CashFlowCurveSnapshot Discount = Curve();
    private static readonly RatePath Flat = new("Flat", []);
    private static readonly RatePath Down = Path("Down", -150);
    private static readonly RatePath Up = Path("Up", 200);
    private static readonly EmbeddedOptionStudy Study = new(Start, Cutoff, Horizon, Discount, 10000, 1, 1,
        EmbeddedOptionObjective.OptionAdjustedSpread, new(100, .03m, "synthetic"), [Flat, Down, Up]);

    private static readonly ContractualExerciseEntry[] ParCalls =
        [new(CashFlowExerciseSide.Call, Start.AddYears(1), null, CashFlowExerciseStyle.Bermudan, 100, "main")];

    [Fact]
    public void Call_schedule_alone_reverses_selection_and_the_portfolio_outcome()
    {
        // Same coupon, maturity and seniority. The callable bond is cheaper, so it yields more to maturity.
        var callable = Offer(1, Coupon, 985, ParCalls);
        var bullet = Offer(2, Coupon, 1000);
        var naive = EmbeddedOptionStrategy.Evaluate(Study with { Objective = EmbeddedOptionObjective.SpreadToMaturity }, [callable, bullet]);
        var aware = EmbeddedOptionStrategy.Evaluate(Study, [callable, bullet]);

        Held(naive).Offer.Should().Be(callable);
        Held(aware).Offer.Should().Be(bullet);
        var analytics = Held(naive).Analytics!;
        analytics.OptionCostBps.Should().BePositive();
        analytics.OptionAdjustedDuration.Should().BeLessThan(analytics.DurationToMaturity);
        Held(aware).Analytics!.OptionCostBps.Should().Be(0);

        // Falling rates: the issuer redeems at par on the first date, and the extra yield never arrives.
        var called = Held(naive).Paths["Down"];
        called.Exercise!.Right.Should().Be("Call");
        called.Exercise.SettlementDate.Should().Be(Start.AddYears(1));
        called.Exercise.ContinuationValue.Should().BeGreaterThan(called.Exercise.SettlementValue);
        called.PerUnit.CashInterest.Should().Be(60);
        called.PerUnit.PrincipalReturned.Should().Be(1000);
        called.PerUnit.TerminalMark.Should().Be(0);
        called.PerUnit.ContractTermEffect.Should().BeNegative();
        Held(aware).Paths["Down"].PerUnit.ContractTermEffect.Should().Be(0);
        naive.Scenarios["Down"].EndingEquity.Should().BeLessThan(aware.Scenarios["Down"].EndingEquity);
        naive.Scenarios["Down"].PositionsExercised.Should().Be(1);
        Held(naive).Paths["Up"].Exercise.Should().BeNull();
        naive.IsPostable.Should().BeFalse();
    }

    [Fact]
    public void Investor_put_limits_the_loss_when_rates_rise_and_is_worth_paying_for()
    {
        ContractualExerciseEntry[] puts = [new(CashFlowExerciseSide.Put, Horizon.AddMonths(-6), null, CashFlowExerciseStyle.European, 100, "main")];
        var study = Study with { Objective = EmbeddedOptionObjective.LowestPathReturn, MinimumScore = -1 };
        var result = EmbeddedOptionStrategy.Evaluate(study, [Offer(1, Coupon, 1010, puts), Offer(2, Coupon, 1000)]);
        var putable = Held(result);
        putable.Offer.DirtyCost.Should().Be(1010);
        putable.Analytics!.OptionCostBps.Should().BeNegative();
        putable.Paths["Up"].Exercise!.Right.Should().Be("Put");
        putable.Paths["Up"].PerUnit.ContractTermEffect.Should().BePositive();
        putable.Paths["Down"].Exercise.Should().BeNull();
        result.Decisions.Single(d => d.Units == 0).Paths["Up"].PerUnit.Profit.Should().BeLessThan(putable.Paths["Up"].PerUnit.Profit);
    }

    [Fact]
    public void Refinancing_cost_postpones_a_marginal_call_and_raises_the_option_adjusted_spread()
    {
        var study = Study with { Paths = [Path("Mild", -60)] };
        var free = EmbeddedOptionStrategy.Evaluate(study, [Offer(1, Coupon, 1000, ParCalls)]).Decisions.Single();
        var costly = EmbeddedOptionStrategy.Evaluate(study, [Offer(1, Coupon, 1000, ParCalls) with { RefinancingCostBps = 400 }]).Decisions.Single();
        free.Paths["Mild"].Exercise.Should().NotBeNull();
        costly.Paths["Mild"].Exercise.Should().BeNull();
        costly.Analytics!.OptionAdjustedSpreadBps.Should().BeGreaterThan(free.Analytics!.OptionAdjustedSpreadBps);
        costly.Paths["Mild"].PerUnit.TerminalMark.Should().BeGreaterThan(1000);
    }

    [Fact]
    public void Prepayment_penalty_changes_private_loan_choice_and_is_received_only_on_prepayment()
    {
        var loan = Coupon with { FixedRate = .09m, PaymentMonths = 3, PrepaymentAllowed = true };
        var open = Offer(1, loan, 1000);
        var isProtected = Offer(2, loan with { PrepaymentPenaltyRate = .03m }, 1000);
        var tighter = new RatePath("Tighter", [new(Start.AddMonths(3), 0, -250)]);
        var result = EmbeddedOptionStrategy.Evaluate(Study with { Paths = [Flat, tighter] }, [open, isProtected]);
        Held(result).Offer.Should().Be(isProtected);
        var prepaid = Held(result).Paths["Tighter"];
        prepaid.Exercise!.Right.Should().Be("Prepayment");
        prepaid.PerUnit.RedemptionPremium.Should().Be(30);
        Held(result).Paths["Flat"].PerUnit.RedemptionPremium.Should().Be(0);
        Held(result).Disclosures.Should().Contain("PrepaymentSampledOnPaymentDates");
        // Identical loans cost the same, so the penalty is the whole difference in price per unit of risk.
        var unprotected = result.Decisions.Single(d => d.Units == 0);
        unprotected.Analytics!.SpreadToMaturityBps.Should().Be(Held(result).Analytics!.SpreadToMaturityBps);
        unprotected.Paths["Tighter"].PerUnit.Profit.Should().BeLessThan(prepaid.PerUnit.Profit);
    }

    [Fact]
    public void Prepayment_of_an_amortizing_loan_returns_only_the_outstanding_balance()
    {
        var loan = Coupon with { FixedRate = .09m, Amortization = CashFlowAmortization.EqualPrincipal, PrepaymentAllowed = true, PrepaymentPenaltyRate = .01m };
        var path = Path("Down", -300);
        var held = EmbeddedOptionStrategy.Evaluate(Study with { Paths = [path] }, [Offer(1, loan, 1000)]).Decisions.Single().Paths["Down"];
        held.Exercise.Should().NotBeNull();
        held.PerUnit.PrincipalReturned.Should().BeApproximately(1000, .000001m);
        var scheduledBefore = 1000m / 14 * ((held.Exercise!.SettlementDate.DayNumber - Start.DayNumber) / 181);
        held.PerUnit.RedemptionPremium.Should().BeApproximately((1000 - scheduledBefore) * .01m, .000001m);
    }

    [Fact]
    public void Notice_is_irrevocable_so_the_call_depends_on_rates_at_notice_not_settlement()
    {
        var call = Start.AddYears(1);
        ContractualExerciseEntry[] entry = [new(CashFlowExerciseSide.Call, call, null, CashFlowExerciseStyle.European, 100, "main",
            MinimumNoticeDays: 60, MaximumNoticeDays: 90, NoticeDayType: "Calendar")];
        // Low rates at notice that have reversed by settlement, and the opposite.
        var early = new RatePath("Early", [new(call.AddDays(-61), -200), new(call.AddDays(-59), -200), new(call.AddDays(-1), 300)]);
        var late = new RatePath("Late", [new(call.AddDays(-61), 300), new(call.AddDays(-59), 300), new(call.AddDays(-1), -200)]);
        var paths = EmbeddedOptionStrategy.Evaluate(Study with { Paths = [early, late] }, [Offer(1, Coupon, 1000, entry)]).Decisions.Single().Paths;
        paths["Early"].Exercise!.DecisionDate.Should().Be(call.AddDays(-60));
        paths["Early"].Exercise!.SettlementDate.Should().Be(call);
        paths["Late"].Exercise.Should().BeNull();
    }

    [Fact]
    public void Notice_given_before_the_horizon_fixes_the_mark_of_a_later_settlement()
    {
        var call = Horizon.AddDays(20);
        ContractualExerciseEntry[] entry = [new(CashFlowExerciseSide.Call, call, null, CashFlowExerciseStyle.European, 100, "main",
            MinimumNoticeDays: 30, NoticeDayType: "Calendar")];
        var outcome = EmbeddedOptionStrategy.Evaluate(Study, [Offer(1, Coupon, 1000, entry)]).Decisions.Single().Paths["Down"];
        outcome.Exercise!.DecisionDate.Should().BeBefore(Horizon);
        outcome.PerUnit.PrincipalReturned.Should().Be(0);
        // Par plus 20 days of accrued interest, discounted for 20 days.
        outcome.PerUnit.TerminalMark.Should().BeInRange(1000, 1000 + 60m * 20 / 360);
    }

    [Fact]
    public void Ignoring_the_call_oversizes_the_hedge_and_loses_when_rates_fall()
    {
        var callable = Offer(1, Coupon, 1000, ParCalls);
        var instrument = Offer(9, Coupon with { FixedRate = .04m }, 960);
        EmbeddedOptionStudyResult Run(EmbeddedOptionHedgeMode mode) => EmbeddedOptionStrategy.Evaluate(
            Study with { Hedge = new(instrument, mode, 25), Objective = EmbeddedOptionObjective.LowestPathReturn, MinimumScore = -1 }, [callable]);
        var (naive, aware) = (Run(EmbeddedOptionHedgeMode.ToMaturity), Run(EmbeddedOptionHedgeMode.OptionAdjusted));
        Held(naive).Analytics!.HedgeRatio.Should().BeGreaterThan(Held(aware).Analytics!.HedgeRatio);
        aware.NetRateSensitivityPerBp.Should().BeApproximately(0, .000001m);
        naive.NetRateSensitivityPerBp.Should().BePositive();
        aware.Scenarios["Down"].EndingEquity.Should().BeGreaterThan(naive.Scenarios["Down"].EndingEquity);
        Held(naive).Paths["Down"].PerUnit.HedgeProfit.Should().BeNegative();
        Held(naive).Paths["Up"].PerUnit.HedgeProfit.Should().BePositive();
    }

    [Fact]
    public void Financing_scales_exposure_and_an_early_call_leaves_the_term_loan_outstanding()
    {
        var offer = Offer(1, Coupon, 1000, ParCalls);
        var plain = EmbeddedOptionStrategy.Evaluate(Study, [offer]);
        var geared = EmbeddedOptionStrategy.Evaluate(Study with { Financing = new(.5m, .05m) }, [offer]);
        Held(plain).Units.Should().Be(10);
        Held(geared).Units.Should().Be(20);
        geared.Borrowed.Should().Be(10000);
        // 730 days on 500 at 5%, even on the path where principal came back after one year.
        foreach (var path in Held(geared).Paths.Values)
            path.PerUnit.FundingCost.Should().Be(50);
        Held(geared).Paths["Down"].Exercise.Should().NotBeNull();
        geared.Scenarios["Up"].EndingEquity.Should().BeLessThan(plain.Scenarios["Up"].EndingEquity);

        var expensive = EmbeddedOptionStrategy.Evaluate(Study with
        { Financing = new(.5m, .15m), Objective = EmbeddedOptionObjective.LowestPathReturn }, [offer]);
        expensive.Decisions.Single().Reason.Should().Be("BelowHurdle");
        expensive.UninvestedEquity.Should().Be(10000);
    }

    [Fact]
    public void Bond_without_rights_reproduces_the_contractual_income_study()
    {
        var offer = Offer(1, Coupon, 1000) with { EntryCostBps = 20, ExitCostBps = 35 };
        var decision = EmbeddedOptionStrategy.Evaluate(Study, [offer]).Decisions.Single();
        var income = IncomeStrategy.Evaluate(
            new(Start, Cutoff, Horizon, Discount, 10000, 1, 1, IncomeObjective.CarryAndRoll, StressRateShiftBps: -150),
            [new(offer.Run, 1000, Cutoff, "synthetic", 100, 20, decision.Analytics!.SpreadToMaturityBps) { ExitCostBps = 35 }]);
        foreach (var (path, expected) in new[]
        {
            ("Flat", income.Decisions.Single().BasePerUnit), ("Down", income.Decisions.Single().StressPerUnit)
        })
        {
            var actual = decision.Paths[path].PerUnit;
            actual.TerminalMark.Should().BeApproximately(expected.GrossTerminalValue, .0001m);
            (actual.Profit - actual.ReinvestmentIncome).Should().BeApproximately(expected.Profit, .0001m);
        }
    }

    [Fact]
    public void Every_scenario_reconciles_from_opening_equity_to_the_holdings()
    {
        var study = Study with
        {
            MaxPositions = 2,
            MaxWeight = .45m,
            Financing = new(.25m, .04m),
            Hedge = new(Offer(9, Coupon with { FixedRate = .04m }, 960), EmbeddedOptionHedgeMode.OptionAdjusted, 10)
        };
        var result = EmbeddedOptionStrategy.Evaluate(study, [
            Offer(1, Coupon, 1000, ParCalls) with { EntryCostBps = 25, ExitCostBps = 50 },
            Offer(2, Coupon with { FixedRate = .055m }, 980), Offer(3, Coupon, 1010)]);
        var held = result.Decisions.Where(d => d.Units > 0).ToArray();
        held.Should().HaveCount(2);
        result.Decisions.Single(d => d.Units == 0).Reason.Should().Be("PositionLimit");
        result.UninvestedEquity.Should().Be(10000 - held.Sum(d => d.Units * (d.Offer.DirtyCost * .75m + d.Offer.EntryCost)));
        foreach (var (name, scenario) in result.Scenarios)
        {
            var units = held.Sum(d => d.Units * d.Paths[name].PerUnit.Profit);
            scenario.EndingEquity.Should().BeApproximately(10000 + units + scenario.UninvestedIncome, .000001m);
            scenario.Return.Should().Be((scenario.EndingEquity - 10000) / 10000);
            scenario.UninvestedIncome.Should().BeApproximately(result.UninvestedEquity * (1 / Factor(Horizon) - 1), .000001m);
        }
    }

    [Fact]
    public void American_window_is_sampled_monthly_on_business_days_and_disclosed()
    {
        var stream = Coupon with { Conventions = ScheduleConventionTerms.Empty with { PaymentCalendars = ["TEST"] } };
        ContractualExerciseEntry[] entry = [new(CashFlowExerciseSide.Call, Start.AddYears(1), Start.AddMonths(17), CashFlowExerciseStyle.American, 101, "main",
            MinimumNoticeDays: 10, NoticeDayType: "Business")];
        var decision = EmbeddedOptionStrategy.Evaluate(Study, [Offer(1, stream, 1000, entry)]).Decisions.Single();
        decision.Disclosures.Should().Contain("AmericanExerciseSampledMonthly");
        decision.Analytics!.ExerciseDates.Should().Be(6);
        var exercise = decision.Paths["Down"].Exercise!;
        // 1 January 2027 is a Friday and open here. Ten business days earlier is 18 December.
        exercise.SettlementDate.Should().Be(new DateOnly(2027, 1, 1));
        exercise.DecisionDate.Should().Be(new DateOnly(2026, 12, 18));
        decision.Paths["Down"].PerUnit.RedemptionPremium.Should().Be(10);
    }

    [Fact]
    public void Unsupported_economics_stay_visible_without_analytics_or_capital()
    {
        var conversion = Offer(1, Coupon, 700, ParCalls) with { UnmodelledRights = ["Conversion"] };
        var floater = Offer(2, Coupon with { FixedRate = null, IndexName = "SOFR", SpreadBps = 400, Resets = [new(Start, .04m)], PaymentMonths = 0 }, 700);
        var makeWhole = Offer(3, Coupon, 700, [ParCalls[0] with
        { MakeWhole = new(MakeWholeFormula.BenchmarkCurvePvV1, "USD", 50, 2, DayCountConvention.Actual365) }]);
        var preselected = Offer(4, Coupon, 700, ParCalls, request => request with
        { Exercises = [new(CashFlowExerciseSide.Call, Start.AddYears(1), "main", Start.AddYears(1), Start.AddYears(1), 1000)] });
        var tooLong = Offer(5, Coupon, 700, maturity: Start.AddYears(12));
        var priceless = Offer(6, Coupon, 100000);
        var result = EmbeddedOptionStrategy.Evaluate(Study with { MaxPositions = 9 },
            [conversion, floater, makeWhole, preselected, tooLong, priceless, Offer(7, Coupon, 1000)]);
        result.Decisions.ToDictionary(d => d.Offer.Run.SubjectId, d => d.Reason).Should().BeEquivalentTo(new Dictionary<Guid, string>
        {
            [Id(1)] = "Unsupported:UnmodelledRights",
            [Id(2)] = "Unsupported:RateDependentCoupon",
            [Id(3)] = "Unsupported:RateDependentRedemptionPrice",
            [Id(4)] = "Unsupported:ExerciseAlreadySelected",
            [Id(5)] = "Unsupported:DiscountCurveCoverage",
            [Id(6)] = "NoSpreadExplainsPrice",
            [Id(7)] = "Selected"
        });
        result.Decisions.Where(d => d.Units == 0).Should().OnlyContain(d => d.Analytics == null && d.Score == null && d.Paths.Count == 0);
        result.UninvestedEquity.Should().Be(0);
    }

    [Fact]
    public void Spread_to_worst_is_withheld_when_the_price_is_far_above_an_imminent_call()
    {
        ContractualExerciseEntry[] soon = [new(CashFlowExerciseSide.Call, Start.AddDays(10), null, CashFlowExerciseStyle.European, 100, "main")];
        var offer = Offer(1, Coupon, 1035, soon) with { RefinancingCostBps = 1000 };
        var adjusted = EmbeddedOptionStrategy.Evaluate(Study, [offer]).Decisions.Single();
        adjusted.Analytics!.SpreadToWorstBps.Should().BeNull();
        adjusted.Score.Should().Be(adjusted.Analytics.OptionAdjustedSpreadBps);
        var worst = EmbeddedOptionStrategy.Evaluate(Study with { Objective = EmbeddedOptionObjective.SpreadToWorst }, [offer]).Decisions.Single();
        worst.Reason.Should().Be("NoSpreadToWorst");
        worst.Units.Should().Be(0);
    }

    [Fact]
    public void Invalid_evidence_or_assumptions_fail_the_whole_study()
    {
        var good = Offer(1, Coupon, 1000, ParCalls);
        var tampered = good with { Run = good.Run with { Contract = good.Run.Contract with { Exercises = [] } } };
        ContractualExerciseEntry[] conflict = [.. ParCalls, new(CashFlowExerciseSide.Put, Start.AddYears(1), null, CashFlowExerciseStyle.European, 105, "main")];
        foreach (var (study, universe) in new (EmbeddedOptionStudy, EmbeddedOptionOffer[])[]
        {
            (Study, []), (Study, [tampered]), (Study, [good, good]), (Study, [good with { QuotedAt = Cutoff.AddMinutes(1) }]),
            (Study, [good with { UnmodelledRights = null! }]), (Study, [good with { UnmodelledRights = [" "] }]),
            (Study, [good with { RefinancingCostBps = -1 }]), (Study, [Offer(1, Coupon, 1000, conflict)]),
            (Study with { Paths = [] }, [good]), (Study with { Paths = [Flat, Flat] }, [good]),
            (Study with { Paths = [new("Unordered", [new(Horizon, 1), new(Horizon, 2)])] }, [good]),
            (Study with { Paths = [new("Past", [new(Start, 1)])] }, [good]),
            (Study with { Volatility = Study.Volatility with { NormalVolatilityBps = 0 } }, [good]),
            (Study with { Volatility = Study.Volatility with { Source = "" } }, [good]),
            (Study with { Financing = new(1, .05m) }, [good]),
            (Study with { Hedge = new(good, EmbeddedOptionHedgeMode.OptionAdjusted) }, [Offer(2, Coupon, 1000)]),
            (Study with { Horizon = Start.AddYears(20) }, [good])
        })
            FluentActions.Invoking(() => EmbeddedOptionStrategy.Evaluate(study, universe)).Should().Throw<ArgumentException>();
    }

    private static EmbeddedOptionDecision Held(EmbeddedOptionStudyResult result) => result.Decisions.Single(d => d.Units > 0);
    private static RatePath Path(string name, decimal shift) => new(name, [new(Start.AddMonths(3), shift)]);
    private static Guid Id(int n) => new(n, 0, 0, new byte[8]);
    private static decimal Factor(DateOnly date) => SecurityCurveRules.DiscountFactorAt(Discount.Version, Start, date)!.Value;

    private static EmbeddedOptionOffer Offer(int id, ContractualCashFlowStream stream, decimal cost, ContractualExerciseEntry[]? exercises = null,
        Func<ContractualCashFlowRequest, ContractualCashFlowRequest>? change = null, DateOnly? maturity = null)
    {
        var contract = new ContractualCashFlowContract(Start, maturity ?? Maturity, "USD", [stream], exercises);
        var request = new ContractualCashFlowRequest(Start, Cutoff);
        request = change?.Invoke(request) ?? request;
        var result = ContractualCashFlowEngine.Calculate(contract, request, new Calendars(), sourceVersion: $"security:{Id(id)}:version:1");
        result.Blockers.Should().BeEmpty();
        return new(new(Id(id + 100), ContractualCashFlowSubjectKinds.Security, Id(id), Cutoff, contract, request, result, "test"),
            cost, Cutoff, "synthetic", 100, []);
    }

    private static CashFlowCurveSnapshot Curve()
    {
        var id = Id(1000);
        // Continuously compounded 4% zero rate on yearly pillars.
        var points = Enumerable.Range(1, 8).Select(y => Start.AddYears(y))
            .Select(d => new SecurityCurvePointDto(d, Math.Round((decimal)Math.Exp(-.04 * (d.DayNumber - Start.DayNumber) / 365), 10))).ToArray();
        return new(new(id, "USD", SecurityCurveKind.Discount, "USD", null, null, "Actual365", SecurityCurveInterpolation.Linear, "synthetic", null, "test", Cutoff),
            new(Id(1001), id, "USD", 1, Start, Cutoff, Cutoff, "synthetic", "test", points, SecurityCurveRules.ContentSha256(Start, points)));
    }

    private sealed class Calendars : IBusinessDayCalendarSource, IBusinessDayCalendar
    {
        public string CalendarId => "TEST";
        public string ContentHash => "weekends";
        public CalendarCoverage Coverage => new(new DateOnly(2000, 1, 1), new DateOnly(2100, 1, 1));
        public bool IsBusinessDay(DateOnly date) => date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);
        public bool TryGet(string calendarId, [NotNullWhen(true)] out IBusinessDayCalendar? calendar) => (calendar = this) is not null;
        public bool TryResolve(IReadOnlyList<string> calendarIds, [NotNullWhen(true)] out IBusinessDayCalendar? calendar) => (calendar = this) is not null;
    }
}
