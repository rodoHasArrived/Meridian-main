namespace Meridian.Optimization;

/// <summary>
/// Independent, solver-free re-evaluation of a candidate solution. This is Meridian's check that a
/// solver's "optimal" claim satisfies the constraints as the caller wrote them, so solver tolerances
/// or a defective backend cannot hide a material violation.
/// </summary>
public static class SolutionVerifier
{
    public static VerificationReport Verify(
        OptimizationProblem problem,
        IReadOnlyList<double> candidate,
        double? solverObjective,
        OptimizationTolerances tolerances)
    {
        ArgumentNullException.ThrowIfNull(problem);
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(tolerances);

        var issues = new List<string>();
        var checks = new List<ConstraintCheck>();
        var n = problem.Variables.Count;

        if (candidate.Count != n)
        {
            issues.Add($"Candidate has {candidate.Count} values for {n} variables.");
            return new VerificationReport(false, double.PositiveInfinity, double.NaN, solverObjective, double.NaN, checks, issues);
        }

        if (candidate.Any(static x => !double.IsFinite(x)))
        {
            issues.Add("Candidate contains a non-finite value.");
            return new VerificationReport(false, double.PositiveInfinity, double.NaN, solverObjective, double.NaN, checks, issues);
        }

        var maxViolation = 0.0;
        for (var j = 0; j < n; j++)
        {
            var variable = problem.Variables[j];
            var check = Check($"bound:{variable.Name}", candidate[j], variable.Lower, variable.Upper, tolerances);
            checks.Add(check);
            maxViolation = Math.Max(maxViolation, check.ScaledViolation);

            if (variable.IsInteger)
            {
                var fractional = Math.Abs(candidate[j] - Math.Round(candidate[j]));
                var integral = fractional <= tolerances.VerificationFeasibility;
                checks.Add(new ConstraintCheck($"integrality:{variable.Name}", candidate[j], Math.Round(candidate[j]), Math.Round(candidate[j]), fractional, integral));
                maxViolation = Math.Max(maxViolation, fractional);
            }
        }

        foreach (var row in problem.Constraints)
        {
            var value = 0.0;
            for (var j = 0; j < n; j++)
                value += row.Coefficients[j] * candidate[j];
            var check = Check(row.Name, value, row.Lower, row.Upper, tolerances);
            checks.Add(check);
            maxViolation = Math.Max(maxViolation, check.ScaledViolation);
        }

        var recomputed = problem.EvaluateObjective(candidate);
        var discrepancy = solverObjective is { } reported
            ? Math.Abs(reported - recomputed) / Math.Max(1.0, Math.Abs(recomputed))
            : 0.0;
        if (solverObjective is not null && discrepancy > tolerances.ObjectiveRelative)
            issues.Add($"Solver objective {solverObjective:R} disagrees with recomputed objective {recomputed:R}.");

        var violations = checks.Where(static c => !c.Satisfied).ToList();
        foreach (var violation in violations)
            issues.Add($"'{violation.Name}' = {violation.Value:R} is outside [{violation.Lower:R}, {violation.Upper:R}].");

        return new VerificationReport(issues.Count == 0, maxViolation, recomputed, solverObjective, discrepancy, checks, issues);
    }

    private static ConstraintCheck Check(string name, double value, double lower, double upper, OptimizationTolerances tolerances)
    {
        var violation = 0.0;
        if (value < lower)
            violation = (lower - value) / Math.Max(1.0, Math.Abs(lower));
        else if (value > upper)
            violation = (value - upper) / Math.Max(1.0, Math.Abs(upper));
        return new ConstraintCheck(name, value, lower, upper, violation, violation <= tolerances.VerificationFeasibility);
    }
}
