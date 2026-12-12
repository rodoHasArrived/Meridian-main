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

    /// <summary>Recomputes the stated objective from the original coefficients in binary64, independent of any solver.</summary>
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
    public IReadOnlyList<string> Validate() => Validate(out _);

    internal IReadOnlyList<string> Validate(out QuadraticMatrixAnalysis? matrixAnalysis)
    {
        matrixAnalysis = null;
        var issues = new List<string>();
        var n = Variables.Count;
        if (n == 0)
            issues.Add("The problem declares no decision variables.");
        if (LinearObjective.Count != n)
            issues.Add($"Linear objective has {LinearObjective.Count} coefficients for {n} variables.");

        for (var j = 0; j < n; j++)
        {
            var v = Variables[j];
            if (double.IsNaN(v.Lower) || double.IsNaN(v.Upper)
                || double.IsPositiveInfinity(v.Lower) || double.IsNegativeInfinity(v.Upper))
                issues.Add($"Variable '{v.Name}' has an invalid bound (NaN or an infinity on the wrong side).");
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
            if (double.IsNaN(row.Lower) || double.IsNaN(row.Upper)
                || double.IsPositiveInfinity(row.Lower) || double.IsNegativeInfinity(row.Upper))
                issues.Add($"Constraint '{row.Name}' has an invalid bound (NaN or an infinity on the wrong side).");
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
                matrixAnalysis = QuadraticMatrixAnalyzer.Analyze(Quadratic);
                issues.AddRange(matrixAnalysis.Issues);
                if (HasIntegerVariables && HasQuadraticTerm)
                    issues.Add("Mixed-integer quadratic programs are not supported by the reviewed solver release.");
            }
        }

        return issues;
    }
}
