namespace Meridian.Optimization;

/// <summary>Signed row multipliers and reduced costs in model order. Positive means lower bound.</summary>
public sealed record ContinuousDuals(IReadOnlyList<double> Rows, IReadOnlyList<double> Columns);

/// <summary>First-order numerical evidence for an admitted continuous LP or convex QP.</summary>
public sealed record OptimalityReport(bool Passed, ContinuousDuals? Duals, double? MaxScaledStationarity,
    double? MaxScaledComplementarity, double? DualObjective, double? RelativeGap);

/// <summary>Recomputes KKT conditions after model admission and independent primal verification.</summary>
internal static class ContinuousOptimality
{
    internal static VerificationReport Verify(OptimizationProblem problem, IReadOnlyList<double> x,
        ContinuousDuals? duals, OptimizationTolerances tolerances, VerificationReport primal)
    {
        VerificationReport Refuse(string reason) => primal with
        {
            Passed = false,
            Issues = [.. primal.Issues, reason],
            Optimality = new(false, null, null, null, null, null)
        };

        var n = problem.Variables.Count;
        var m = problem.Constraints.Count;
        if (duals?.Rows is null || duals.Columns is null)
            return Refuse("Continuous optimality requires row and column dual evidence.");
        if (duals.Rows.Count != m || duals.Columns.Count != n)
            return Refuse("Dual vector dimensions do not match the original problem.");
        duals = new(Array.AsReadOnly(duals.Rows.ToArray()), Array.AsReadOnly(duals.Columns.ToArray()));
        if (duals.Rows.Any(d => !double.IsFinite(d)) || duals.Columns.Any(d => !double.IsFinite(d)))
            return Refuse("Continuous dual evidence contains a non-finite value.");

        var issues = new List<string>();
        // The two sides encounter costs in different orders. Preserve small contributions
        // even when much larger signed terms cancel across rows, columns or quadratic terms.
        var primalSum = new CompensatedSum();
        var dualSum = new CompensatedSum();
        var stationarity = 0d;
        var complementarity = 0d;
        var maxSlack = 0d;
        var linearScale = problem.LinearObjective.Max(Math.Abs);

        // For min with l <= Ax <= u and L <= x <= U, gradient = Aᵀy + z.
        // Each multiplier selects the bound contributing to the dual objective.
        bool Accumulate(double multiplier, double value, double lower, double upper)
        {
            if (multiplier == 0)
                return true;
            var bound = multiplier > 0 ? lower : upper;
            if (!double.IsFinite(bound))
                return false;
            dualSum.Add(multiplier * bound);
            var product = Math.Abs(multiplier * (value - bound));
            complementarity = Math.Max(complementarity, product);
            maxSlack = Math.Max(maxSlack, Math.Abs(value - bound) / Math.Max(1, Math.Abs(bound)));
            return double.IsFinite(dualSum.Value) && double.IsFinite(product);
        }

        for (var i = 0; i < m; i++)
        {
            var row = problem.Constraints[i];
            // Continuous primal checks contain n bounds followed by m original rows.
            if (!Accumulate(duals.Rows[i], primal.Checks[n + i].Value, row.Lower, row.Upper))
                return Refuse($"Invalid dual sign or non-finite dual contribution for row '{row.Name}'.");
        }

        for (var j = 0; j < n; j++)
        {
            var variable = problem.Variables[j];
            var reduced = duals.Columns[j];
            if (!Accumulate(reduced, x[j], variable.Lower, variable.Upper))
                return Refuse($"Invalid dual sign or non-finite dual contribution for variable '{variable.Name}'.");

            var c = problem.LinearObjective[j];
            var qx = new CompensatedSum();
            var magnitude = Math.Abs(c);
            if (problem.Quadratic is { } q)
            {
                for (var k = 0; k < n; k++)
                {
                    var term = (0.5 * q[j, k] + 0.5 * q[k, j]) * x[k];
                    qx.Add(term);
                    magnitude += Math.Abs(term);
                }
            }
            // Never divide by gross dual magnitudes. Cancelling equality multipliers
            // could otherwise hide an arbitrary error in the primal gradient.
            var dualGradient = new CompensatedSum();
            dualGradient.Add(reduced);
            var largestDualTerm = Math.Abs(reduced);
            for (var i = 0; i < m; i++)
            {
                var term = problem.Constraints[i].Coefficients[j] * duals.Rows[i];
                dualGradient.Add(term);
                largestDualTerm = Math.Max(largestDualTerm, Math.Abs(term));
            }
            var residual = c + qx.Value - dualGradient.Value;
            if (!double.IsFinite(magnitude) || !double.IsFinite(residual))
                return Refuse($"Non-finite stationarity arithmetic for '{variable.Name}'.");
            // A zero-cost carry variable may have a zero gradient and opposing row
            // multipliers that cancel to a few ulps. Cap the rounding allowance by
            // primal data so arbitrarily large multipliers cannot expand the budget.
            const double epsilon = 2.2204460492503131e-16;
            var rounding = magnitude == 0 ? 8 * epsilon * Math.Min(linearScale, largestDualTerm) : 0;
            var scaled = Math.Abs(residual) <= rounding ? 0 :
                Relative(Math.Abs(residual), Math.Max(magnitude, Math.Abs(dualGradient.Value)));
            stationarity = Math.Max(stationarity, scaled);
            if (scaled > tolerances.VerificationFeasibility)
                issues.Add($"Stationarity failed for '{variable.Name}' (scaled residual {scaled:R}).");

            var halfQuadratic = 0.5 * qx.Value * x[j];
            primalSum.Add(c * x[j]);
            primalSum.Add(halfQuadratic);
            dualSum.Add(-halfQuadratic);
        }

        // Evaluate the gap without the constant offset, which could mask a material error.
        // Avoid a unit floor so changing the objective's units preserves the verdict.
        var dual = dualSum.Value;
        var scale = Math.Max(Math.Abs(primalSum.Value), Math.Abs(dual));
        var gap = Relative(Math.Abs(primalSum.Value - dual), scale);
        var slack = Math.Max(maxSlack, Relative(complementarity, scale));
        var dualObjective = dual + problem.ObjectiveOffset;
        if (!double.IsFinite(scale) || !double.IsFinite(dualObjective) || !double.IsFinite(gap) || !double.IsFinite(slack))
            return Refuse("Non-finite dual objective, complementarity or primal-dual gap.");
        if (slack > tolerances.VerificationFeasibility)
            issues.Add($"Complementary slackness failed (scaled residual {slack:R}).");
        if (gap > tolerances.ObjectiveRelative)
            issues.Add($"Relative primal-dual gap {gap:R} exceeds the objective tolerance.");

        return primal with
        {
            Passed = issues.Count == 0,
            Issues = issues,
            Optimality = new(issues.Count == 0, duals, stationarity, slack, dualObjective, gap)
        };
    }

    // Neumaier summation retains small terms between large opposing multipliers.
    private struct CompensatedSum
    {
        private double _sum;
        private double _correction;
        public readonly double Value => _sum + _correction;

        public void Add(double term)
        {
            var next = _sum + term;
            _correction += Math.Abs(_sum) >= Math.Abs(term) ? (_sum - next) + term : (term - next) + _sum;
            _sum = next;
        }
    }

    private static double Relative(double error, double scale) =>
        scale > 0 ? error / scale : error == 0 ? 0 : double.PositiveInfinity;
}
