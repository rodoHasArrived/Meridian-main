namespace Meridian.Optimization;

/// <summary>A decision variable with explicit bounds. Use infinities for unbounded sides.</summary>
public sealed record DecisionVariable(string Name, double Lower, double Upper, bool IsInteger = false);

/// <summary>
/// A dense linear constraint <c>Lower ≤ Σ Coefficients[j]·x[j] ≤ Upper</c>. Use
/// <see cref="double.NegativeInfinity"/> / <see cref="double.PositiveInfinity"/> for one-sided rows
/// and equal bounds for equalities.
/// </summary>
public sealed record LinearConstraint(string Name, IReadOnlyList<double> Coefficients, double Lower, double Upper)
{
    public static LinearConstraint Equal(string name, IReadOnlyList<double> coefficients, double value) =>
        new(name, coefficients, value, value);

    public static LinearConstraint AtLeast(string name, IReadOnlyList<double> coefficients, double value) =>
        new(name, coefficients, value, double.PositiveInfinity);

    public static LinearConstraint AtMost(string name, IReadOnlyList<double> coefficients, double value) =>
        new(name, coefficients, double.NegativeInfinity, value);
}

/// <summary>
/// A minimisation problem <c>min c·x + ½·xᵀQx + offset</c> subject to variable bounds and linear
/// constraints. <see cref="Quadratic"/> must be symmetric positive semidefinite (convex QP) or
/// <see langword="null"/> (LP / MIP). Integer variables are only supported without a quadratic term
/// because the reviewed HiGHS release does not solve mixed-integer quadratic programs.
/// </summary>
/// <remarks>
/// The problem is expressed in binary floating point because that is what the solver consumes.
/// Workflows that start from decimal financial values convert explicitly and re-verify in their own
/// units (see <see cref="CashFlowMatching.CashFlowMatchingOptimizer"/>).
/// </remarks>
public sealed class OptimizationProblem
{
    public OptimizationProblem(
        string name,
        IReadOnlyList<DecisionVariable> variables,
        IReadOnlyList<double> linearObjective,
        IReadOnlyList<LinearConstraint> constraints,
        double[,]? quadratic = null,
        double objectiveOffset = 0.0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(variables);
        ArgumentNullException.ThrowIfNull(linearObjective);
        ArgumentNullException.ThrowIfNull(constraints);
        Name = name;
        Variables = variables;
        LinearObjective = linearObjective;
        Constraints = constraints;
        Quadratic = quadratic;
        ObjectiveOffset = objectiveOffset;
    }

    public string Name { get; }
    public IReadOnlyList<DecisionVariable> Variables { get; }
    public IReadOnlyList<double> LinearObjective { get; }
    public IReadOnlyList<LinearConstraint> Constraints { get; }

    /// <summary>Symmetric PSD Hessian Q of the ½·xᵀQx term, or null for a linear objective.</summary>
    public double[,]? Quadratic { get; }
    public double ObjectiveOffset { get; }

    public bool HasIntegerVariables => Variables.Any(static v => v.IsInteger);

    public bool HasQuadraticTerm
    {
        get
        {
            if (Quadratic is null)
                return false;
            foreach (var q in Quadratic)
            {
                if (q != 0.0)
                    return true;
            }
            return false;
        }
    }

    /// <summary>Evaluates the objective exactly as defined above, independent of any solver.</summary>
    public double EvaluateObjective(IReadOnlyList<double> x)
    {
        ArgumentNullException.ThrowIfNull(x);
        var value = ObjectiveOffset;
        for (var j = 0; j < Variables.Count; j++)
            value += LinearObjective[j] * x[j];
        if (Quadratic is not null)
        {
            var quadratic = 0.0;
            for (var i = 0; i < Variables.Count; i++)
                for (var j = 0; j < Variables.Count; j++)
                    quadratic += x[i] * Quadratic[i, j] * x[j];
            value += 0.5 * quadratic;
        }
        return value;
    }

    /// <summary>
    /// Structural validation performed before any solver is invoked. Returns an empty list when the
    /// problem is well formed. A non-empty list must surface as <see cref="OptimizationStatus.InvalidProblem"/>.
    /// </summary>
    public IReadOnlyList<string> Validate()
    {
        var issues = new List<string>();
        var n = Variables.Count;
        if (n == 0)
            issues.Add("The problem declares no decision variables.");
        if (LinearObjective.Count != n)
            issues.Add($"Linear objective has {LinearObjective.Count} coefficients for {n} variables.");

        for (var j = 0; j < n; j++)
        {
            var v = Variables[j];
            if (double.IsNaN(v.Lower) || double.IsNaN(v.Upper))
                issues.Add($"Variable '{v.Name}' has a NaN bound.");
            else if (v.Lower > v.Upper)
                issues.Add($"Variable '{v.Name}' lower bound {v.Lower} exceeds upper bound {v.Upper}.");
            if (j < LinearObjective.Count && !double.IsFinite(LinearObjective[j]))
                issues.Add($"Objective coefficient for '{v.Name}' is not finite.");
        }

        if (!double.IsFinite(ObjectiveOffset))
            issues.Add("Objective offset is not finite.");

        foreach (var row in Constraints)
        {
            if (row.Coefficients.Count != n)
                issues.Add($"Constraint '{row.Name}' has {row.Coefficients.Count} coefficients for {n} variables.");
            else if (row.Coefficients.Any(static c => !double.IsFinite(c)))
                issues.Add($"Constraint '{row.Name}' has a non-finite coefficient.");
            if (double.IsNaN(row.Lower) || double.IsNaN(row.Upper))
                issues.Add($"Constraint '{row.Name}' has a NaN bound.");
            else if (row.Lower > row.Upper)
                issues.Add($"Constraint '{row.Name}' lower bound {row.Lower} exceeds upper bound {row.Upper}.");
        }

        if (Quadratic is not null)
        {
            if (Quadratic.GetLength(0) != n || Quadratic.GetLength(1) != n)
            {
                issues.Add($"Quadratic matrix is {Quadratic.GetLength(0)}x{Quadratic.GetLength(1)} for {n} variables.");
            }
            else
            {
                issues.AddRange(MatrixChecks.SymmetricPositiveSemidefiniteIssues(Quadratic, "Quadratic matrix"));
                if (HasIntegerVariables && HasQuadraticTerm)
                    issues.Add("Mixed-integer quadratic programs are not supported by the reviewed solver release.");
            }
        }

        return issues;
    }
}

internal static class MatrixChecks
{
    /// <summary>
    /// Checks symmetry and positive semidefiniteness. PSD is tested by attempting a Cholesky
    /// factorisation of Q + εI with ε = 1e-10·max(1, trace/n): a matrix that needs more than that
    /// regularisation is materially indefinite and the problem would be non-convex.
    /// </summary>
    internal static IEnumerable<string> SymmetricPositiveSemidefiniteIssues(double[,] q, string label)
    {
        var n = q.GetLength(0);
        var scale = 0.0;
        for (var i = 0; i < n; i++)
        {
            for (var j = 0; j < n; j++)
            {
                if (!double.IsFinite(q[i, j]))
                {
                    yield return $"{label} has a non-finite entry at ({i},{j}).";
                    yield break;
                }
                scale = Math.Max(scale, Math.Abs(q[i, j]));
            }
        }

        var symmetryTolerance = 1e-12 * Math.Max(1.0, scale);
        for (var i = 0; i < n; i++)
        {
            for (var j = i + 1; j < n; j++)
            {
                if (Math.Abs(q[i, j] - q[j, i]) > symmetryTolerance)
                {
                    yield return $"{label} is not symmetric at ({i},{j}).";
                    yield break;
                }
            }
        }

        var trace = 0.0;
        for (var i = 0; i < n; i++)
            trace += q[i, i];
        var epsilon = 1e-10 * Math.Max(1.0, trace / Math.Max(1, n));
        if (!TryCholesky(q, epsilon))
            yield return $"{label} is not positive semidefinite; the problem would be non-convex.";
    }

    private static bool TryCholesky(double[,] a, double shift)
    {
        var n = a.GetLength(0);
        var l = new double[n, n];
        for (var j = 0; j < n; j++)
        {
            var diagonal = a[j, j] + shift;
            for (var k = 0; k < j; k++)
                diagonal -= l[j, k] * l[j, k];
            if (diagonal <= 0.0 || !double.IsFinite(diagonal))
                return false;
            l[j, j] = Math.Sqrt(diagonal);
            for (var i = j + 1; i < n; i++)
            {
                var sum = a[i, j];
                for (var k = 0; k < j; k++)
                    sum -= l[i, k] * l[j, k];
                l[i, j] = sum / l[j, j];
            }
        }
        return true;
    }
}
