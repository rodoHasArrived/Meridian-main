using Meridian.Optimization;

namespace Meridian.Backtesting.ContractualIncome;

public static partial class IncomeStrategy
{
    private static IncomeStudyResult Optimize(IncomeStudy study, IncomeDecision[] ranked, IncomeStudyResult greedy)
    {
        var reserve = new IncomeCashReserve(study.AsOf, study.Horizon, study.Budget, study.Withdrawals, requireHorizon: true);
        var problem = BuildProblem(study, ranked, reserve);
        var solved = OptimizationEngine.CreateDefault().Solve(problem);
        if (!solved.IsUsable || solved.Solver is null)
            throw new InvalidOperationException($"Income optimization {solved.Status}: {string.Join(" ", solved.Diagnostics)}");

        var decisions = new List<IncomeDecision>();
        for (var i = 0; i < ranked.Length; i++)
        {
            var d = ranked[i];
            var units = checked((int)Math.Round(solved.Solution![i]));
            var reason = units > 0 ? "Selected" : d.Score <= study.MinimumScore ? "BelowHurdle"
                : d.Candidate.AvailableUnits == 0 ? "NoLiquidity" : "NotSelected";
            var allocation = d with { Units = units, Reason = reason };
            if (units < 0 || units > d.Candidate.AvailableUnits || allocation.Invested > study.Budget * study.MaxWeight
                || (units > 0 && d.Score <= study.MinimumScore))
                throw new InvalidOperationException("Invalid optimized income holding.");
            decisions.Add(allocation);
        }

        var cash = study.Budget - decisions.Sum(d => d.Invested);
        if (cash < 0 || decisions.Count(d => d.Units > 0) > study.MaxPositions)
            throw new InvalidOperationException("Optimized holdings exceed the budget or position limit.");

        // Replay the portfolio ladder in decimal, independently of the model's per-unit coefficients.
        var baseline = Aggregate(study, decisions, false);
        var stress = Aggregate(study, decisions, true);
        decimal Balance(IncomeScenario path, IncomeCoverage row) =>
            row.BaseCash - (study.Budget - cash) + path.GrossReceipts.Where(x => x.Key <= row.Date).Sum(x => x.Value)
            - (row.Date == study.Horizon ? path.Totals.FundingCost : 0);
        var coverage = reserve.Coverage.Select(row => row with
        {
            BaseCash = Balance(baseline, row),
            StressCash = Balance(stress, row)
        }).ToArray();
        if (coverage.Any(row => row.BaseCash < 0 || row.StressCash < 0))
            throw new InvalidOperationException("Optimized holdings fail dated cash coverage.");

        decimal Value(IncomeScenario left, IncomeScenario right) => study.Objective switch
        {
            IncomeObjective.NetCashIncome => left.Totals.NetCashIncome,
            IncomeObjective.CarryAndRoll => left.Totals.Profit,
            IncomeObjective.LowerScenarioReturn => Math.Min(left.Totals.Profit, right.Totals.Profit),
            _ => throw new ArgumentOutOfRangeException(nameof(study))
        };
        var value = Value(baseline, stress);
        var greedyFeasible = greedy.Coverage.Count > 0 || (greedy.Base.EndingCash >= 0 && greedy.Stress.EndingCash >= 0);
        if (value < 0 || (greedyFeasible && value < Value(greedy.Base, greedy.Stress))
            || Math.Abs(value + (decimal)solved.Objective!.Value) >= .005m)
            throw new InvalidOperationException("Optimized income objective is dominated or fails decimal verification.");

        return new(study, decisions, cash, baseline, stress)
        {
            Coverage = coverage,
            Optimization = new(solved.Solver, solved.Status, solved.Tolerances, value, solved.VerificationScope)
        };
    }

    private static OptimizationProblem BuildProblem(IncomeStudy study, IncomeDecision[] ranked, IncomeCashReserve reserve)
    {
        // x = whole units, y = position indicators, z = portfolio objective in currency.
        var n = ranked.Length;
        // Limit the dense coefficient matrix to roughly 32 MiB before solver translation.
        if ((2L * n + 1) * (n + 4L + 2L * reserve.Coverage.Count) > 4_000_000)
            throw new ArgumentException("Too many holdings or cash deadlines for dense income optimization.");
        var variables = new DecisionVariable[2 * n + 1];
        var objective = new double[variables.Length];
        var budget = new double[variables.Length];
        var positions = new double[variables.Length];
        var constraints = new List<LinearConstraint>();
        for (var i = 0; i < n; i++)
        {
            var d = ranked[i];
            var c = d.Candidate;
            var limit = d.Score <= study.MinimumScore ? 0
                : Math.Min(c.AvailableUnits, decimal.Floor(study.Budget * study.MaxWeight / c.UnitCost));
            variables[i] = new($"units-{i}", 0, (double)limit, true);
            variables[n + i] = new($"held-{i}", 0, 1, true);
            budget[i] = (double)c.UnitCost;
            positions[n + i] = 1;
            var link = new double[variables.Length];
            link[i] = 1;
            link[n + i] = -(double)limit;
            constraints.Add(LinearConstraint.AtMost($"position-{i}", link, 0));
        }
        constraints.Add(LinearConstraint.AtMost("budget", budget, (double)study.Budget));
        constraints.Add(LinearConstraint.AtMost("positions", positions, study.MaxPositions));
        variables[^1] = new("value", 0, double.PositiveInfinity);
        objective[^1] = -1;

        foreach (var stress in new[] { false, true })
        {
            var profit = new double[variables.Length];
            profit[^1] = -1;
            var liquidity = reserve.Coverage.Select(_ => new double[variables.Length]).ToArray();
            for (var i = 0; i < n; i++)
            {
                var d = ranked[i];
                var c = d.Candidate;
                var path = stress ? d.StressPerUnit : d.BasePerUnit;
                var run = stress ? c.StressRun ?? c.BaseRun : c.BaseRun;
                profit[i] = (double)(study.Objective == IncomeObjective.NetCashIncome ? path.NetCashIncome : path.Profit);
                var impact = reserve.CashImpact(run, c.UnitCost, path.FundingCost);
                for (var j = 0; j < liquidity.Length; j++)
                    liquidity[j][i] = (double)impact[j];
            }
            if (!stress || study.Objective == IncomeObjective.LowerScenarioReturn)
                constraints.Add(LinearConstraint.AtLeast($"profit-stress-{stress}", profit, 0));
            for (var j = 0; j < liquidity.Length; j++)
                constraints.Add(LinearConstraint.AtLeast($"cash-{j}-stress-{stress}", liquidity[j], -(double)reserve.Coverage[j].BaseCash));
        }
        return new(nameof(IncomeAllocationMethod.ScenarioOptimizedV1), variables, objective, constraints);
    }
}
