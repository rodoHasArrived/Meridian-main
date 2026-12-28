using Meridian.Contracts.CashFlows;
using Meridian.Contracts.SecurityMaster;
using Meridian.Instruments.FixedIncome;

namespace Meridian.Backtesting.ContractualIncome;

/// <summary>
/// A single entry, long-only study. Invalid evidence fails the study rather than silently changing
/// the universe. Both scenarios evaluate the same whole-unit portfolio.
/// </summary>
public static partial class IncomeStrategy
{
    public static IncomeStudyResult Evaluate(IncomeStudy study, IReadOnlyList<IncomeCandidate> universe)
    {
        ArgumentNullException.ThrowIfNull(study);
        ArgumentNullException.ThrowIfNull(universe);
        IncomeEvidence.Validate(study, universe);

        var ranked = universe.Select(candidate => Score(study, candidate))
            .OrderByDescending(d => d.Score)
            .ThenBy(d => d.Candidate.BaseRun.SubjectId)
            .ThenBy(d => d.Candidate.BaseRun.SubjectKind, StringComparer.Ordinal)
            .ToArray();
        var greedy = AllocateGreedy(study, ranked);
        return study.AllocationMethod == IncomeAllocationMethod.GreedyV1
            ? greedy : Optimize(study, ranked, greedy);
    }

    private static IncomeStudyResult AllocateGreedy(IncomeStudy study, IncomeDecision[] ranked)
    {
        var decisions = new List<IncomeDecision>();
        var cash = study.Budget;
        var positions = 0;
        var reserve = new IncomeCashReserve(study.AsOf, study.Horizon, cash, study.Withdrawals);
        foreach (var decision in ranked)
        {
            var candidate = decision.Candidate;
            var allocation = Math.Min(cash, study.Budget * study.MaxWeight);
            var units = (int)Math.Min(candidate.AvailableUnits, decimal.Floor(allocation / candidate.UnitCost));
            var reason = decision.Exclusion(study) ?? (positions >= study.MaxPositions ? "PositionLimit"
                : candidate.AvailableUnits == 0 ? "NoLiquidity"
                : units == 0 ? "InsufficientAllocation" : "Selected");
            if (reason == "Selected")
            {
                units = reserve.Allocate(units, candidate.UnitCost, candidate.BaseRun,
                    candidate.StressRun ?? candidate.BaseRun, decision.BasePerUnit.FundingCost, decision.StressPerUnit.FundingCost);
                if (units == 0)
                    reason = "CashReserve";
            }
            if (reason == "Selected")
            {
                cash -= units * candidate.UnitCost;
                positions++;
            }
            else
                units = 0;
            decisions.Add(decision with { Units = units, Reason = reason });
        }
        return new(study, decisions, cash, Aggregate(study, decisions, false), Aggregate(study, decisions, true))
        {
            Coverage = reserve.Coverage,
            AdditionalScenarios = study.AdditionalPaths.ToDictionary(path => path.Name,
                path => Aggregate(study, decisions, true, path))
        };
    }

    private static IncomeDecision Score(IncomeStudy study, IncomeCandidate candidate)
    {
        var comparison = IncomeEvidence.ValidateCandidate(study, candidate);
        var baseline = Project(study, candidate, candidate.BaseRun, 0, 0);
        var stress = Project(study, candidate, candidate.StressRun ?? candidate.BaseRun,
            study.StressRateShiftBps, candidate.StressSpreadShiftBps);
        var additional = new Dictionary<string, IncomeAttribution>();
        var lowest = Math.Min(baseline.Profit, stress.Profit);
        foreach (var path in study.AdditionalPaths)
        {
            var change = path.Overrides.GetValueOrDefault(candidate.BaseRun.RunId);
            if (change?.Run is { } run)
                IncomeEvidence.ValidateCandidate(study, candidate with { StressRun = run });
            var attribution = Project(study, candidate, change?.Run ?? candidate.BaseRun,
                path.RateShiftBps, change?.SpreadShiftBps ?? 0);
            additional.Add(path.Name, attribution);
            lowest = Math.Min(lowest, attribution.Profit);
        }
        var profit = study.Objective switch
        {
            IncomeObjective.NetCashIncome => baseline.NetCashIncome,
            IncomeObjective.CarryAndRoll => baseline.Profit,
            IncomeObjective.LowerScenarioReturn => lowest,
            _ => throw new ArgumentOutOfRangeException(nameof(study))
        };
        return new(candidate, profit / candidate.UnitCost, 0, "Unallocated", baseline, stress, comparison)
        { AdditionalPerUnit = additional };
    }

    private static IncomeAttribution Project(IncomeStudy study, IncomeCandidate candidate,
        ContractualCashFlowRun run, decimal rateShift, decimal spreadShift)
    {
        var events = run.Result.Events.Where(e => e.Date > study.AsOf).ToArray();
        var receipts = events.TakeWhile(e => e.Date <= study.Horizon).ToArray();

        // Simple ACT/365 capital charge. Release the same fraction of cost as principal,
        // including on a premium or discount investment. PIK requires no new outlay.
        var deployed = candidate.DirtyCost;
        decimal capitalDays = 0;
        var previous = study.AsOf;
        foreach (var e in receipts)
        {
            capitalDays += deployed * (e.Date.DayNumber - previous.DayNumber);
            var beforePayment = e.OpeningBalance + e.CapitalizedInterest;
            if (e.ClosingBalance == 0)
                deployed = 0;
            else if (beforePayment > e.ClosingBalance)
                deployed *= e.ClosingBalance / beforePayment;
            previous = e.Date;
        }
        capitalDays += deployed * (study.Horizon.DayNumber - previous.DayNumber);

        // Some existing studies cover only remaining tenors. Never extrapolate an entry mark.
        decimal? entry = 0;
        foreach (var e in events)
        {
            var factor = SecurityCurveRules.DiscountFactorAt(study.DiscountCurve.Version, study.AsOf, e.Date);
            if (factor is null)
            {
                entry = null;
                break;
            }
            entry += e.NetCash * factor.Value * AlmEconomics.ShiftMultiplier(candidate.SpreadBps / 10_000m, study.AsOf, e.Date);
        }

        // Hold today's curve fixed by remaining tenor. Shock risk-free zeros first, then credit.
        decimal rolled = 0, rates = 0, spreads = 0;
        foreach (var e in events.Skip(receipts.Length))
        {
            var days = e.Date.DayNumber - study.Horizon.DayNumber;
            var factor = SecurityCurveRules.DiscountFactorAt(study.DiscountCurve.Version, study.AsOf, study.AsOf.AddDays(days))
                ?? throw new ArgumentException($"Discount curve does not cover remaining tenor for {run.SubjectId} on {e.Date}.");
            decimal Mark(decimal bps) => e.NetCash * factor * AlmEconomics.ShiftMultiplier(bps / 10_000m, study.Horizon, e.Date);
            var value = Mark(candidate.SpreadBps);
            var shocked = Mark(candidate.SpreadBps + rateShift);
            rolled += value;
            rates += shocked - value;
            spreads += Mark(candidate.SpreadBps + rateShift + spreadShift) - shocked;
        }
        return new(candidate.DirtyCost, candidate.UnitCost - candidate.DirtyCost,
            receipts.Sum(e => e.CashInterest), receipts.Sum(e => e.CapitalizedInterest),
            receipts.Sum(e => e.ScheduledPrincipal), receipts.Sum(e => e.ForecastPrepayment),
            receipts.Sum(e => e.RedeemedPrincipal), receipts.Sum(e => e.RedemptionPremium),
            receipts.Sum(e => e.PrepaymentPenalty), capitalDays * study.FundingRate / 365,
            rolled, rates, spreads)
        { EntryModelValue = entry, ExitCost = (rolled + rates + spreads) * (candidate.ExitCostBps / 10000m) };
    }

    private static IncomeScenario Aggregate(IncomeStudy study, List<IncomeDecision> decisions, bool stress, IncomeStressPath? path = null)
    {
        var held = decisions.Where(d => d.Units > 0).ToArray();
        IncomeAttribution Unit(IncomeDecision d) => path is not null ? d.AdditionalPerUnit[path.Name]
            : stress ? d.StressPerUnit : d.BasePerUnit;
        decimal Sum(Func<IncomeAttribution, decimal> amount) => held.Sum(d => d.Units * amount(Unit(d)));
        var totals = new IncomeAttribution(Sum(a => a.DirtyCost), Sum(a => a.EntryCost),
            Sum(a => a.CashInterest), Sum(a => a.CapitalizedInterest), Sum(a => a.ScheduledPrincipal),
            Sum(a => a.Prepayment), Sum(a => a.Redemption), Sum(a => a.RedemptionPremium),
            Sum(a => a.PrepaymentPenalty), Sum(a => a.FundingCost), Sum(a => a.RolledValue),
            Sum(a => a.RateImpact), Sum(a => a.SpreadImpact))
        {
            EntryModelValue = held.All(d => Unit(d).EntryModelValue.HasValue)
                ? Sum(a => a.EntryModelValue!.Value) : null,
            ExitCost = Sum(a => a.ExitCost)
        };
        var ladder = new SortedDictionary<DateOnly, decimal>();
        var payments = new SortedDictionary<DateOnly, IncomePayment>();
        foreach (var d in held)
        {
            var run = path is not null
                ? path.Overrides.GetValueOrDefault(d.Candidate.BaseRun.RunId)?.Run ?? d.Candidate.BaseRun
                : stress ? d.Candidate.StressRun ?? d.Candidate.BaseRun : d.Candidate.BaseRun;
            foreach (var e in run.Result.Events.Where(e => e.Date > study.AsOf && e.Date <= study.Horizon && e.NetCash != 0))
            {
                ladder[e.Date] = ladder.GetValueOrDefault(e.Date) + d.Units * e.NetCash;
                var row = payments.GetValueOrDefault(e.Date) ?? new IncomePayment(0, 0, 0, 0);
                payments[e.Date] = new(row.Interest + d.Units * e.CashInterest,
                    row.Principal + d.Units * (e.ScheduledPrincipal + e.ForecastPrepayment + e.RedeemedPrincipal),
                    row.RedemptionPremium + d.Units * e.RedemptionPremium,
                    row.PrepaymentPenalty + d.Units * e.PrepaymentPenalty);
            }
        }
        var cash = study.Budget - totals.DirtyCost - totals.EntryCost + ladder.Values.Sum() - totals.FundingCost;
        return new(totals, cash, cash + totals.TerminalValue, totals.Profit / study.Budget, ladder)
        { Payments = payments };
    }
}
