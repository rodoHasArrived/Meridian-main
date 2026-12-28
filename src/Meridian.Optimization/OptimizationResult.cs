namespace Meridian.Optimization;

/// <summary>
/// Governed outcome of an optimisation. Only <see cref="Optimal"/> carries a usable solution, and only
/// after Meridian's independent verifier has re-checked every bound and constraint.
/// </summary>
public enum OptimizationStatus
{
    /// <summary>Solver reported optimal and the independent verifier accepted the solution.</summary>
    Optimal,

    /// <summary>The constraints admit no solution. No recommendation may be produced.</summary>
    Infeasible,

    /// <summary>The objective is unbounded.</summary>
    Unbounded,

    /// <summary>The problem failed structural validation before reaching a solver.</summary>
    InvalidProblem,

    /// <summary>The solver runtime (native library) could not be loaded on this machine.</summary>
    SolverUnavailable,

    /// <summary>The solver stopped without a proven optimum (error, time or iteration limit).</summary>
    SolverFailed,

    /// <summary>The solver claimed optimality but the candidate violates the original constraints.</summary>
    VerificationFailed,

    /// <summary>The caller cancelled before a result was accepted.</summary>
    Cancelled,

    /// <summary>The solver did not distinguish infeasibility from an unbounded objective.</summary>
    InfeasibleOrUnbounded,
}

/// <summary>Identity and provenance of the solver that produced (or failed to produce) a result.</summary>
public sealed record SolverIdentity(
    string Name,
    string RuntimeVersion,
    string? RuntimeGitHash,
    string PackageId,
    string PackageVersion,
    string License,
    string UpstreamRepository,
    string UpstreamCommit);

/// <summary>Result of probing whether a solver backend can run in this process.</summary>
public sealed record SolverAvailability(bool IsAvailable, SolverIdentity? Identity, string? Reason);

/// <summary>
/// Tolerances used for solving and for independent verification. Verification tolerances are
/// absolute and scaled by <c>max(1, |bound|)</c> so that large notionals are not held to an
/// unreachable absolute standard while small ones are not hidden behind a relative one.
/// </summary>
public sealed record OptimizationTolerances
{
    public static OptimizationTolerances Default { get; } = new();

    /// <summary>Primal feasibility tolerance passed to the solver.</summary>
    public double SolverPrimalFeasibility { get; init; } = 1e-9;

    /// <summary>Maximum scaled violation the independent verifier accepts.</summary>
    public double VerificationFeasibility { get; init; } = 1e-6;

    /// <summary>Maximum relative disagreement between recomputed and solver-reported objective.</summary>
    public double ObjectiveRelative { get; init; } = 1e-6;

    /// <summary>Relative MIP gap at which the solver may declare optimality.</summary>
    public double MipRelativeGap { get; init; } = 1e-9;

    /// <summary>Wall-clock limit handed to the solver; exceeding it yields <see cref="OptimizationStatus.SolverFailed"/>.</summary>
    public TimeSpan TimeLimit { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Rejects non-finite or negative budgets before numerical work or a solver runs.</summary>
    public IReadOnlyList<string> Validate()
    {
        var issues = new List<string>();
        if (!double.IsFinite(SolverPrimalFeasibility) || SolverPrimalFeasibility <= 0)
            issues.Add("SolverPrimalFeasibility must be finite and positive.");
        if (!double.IsFinite(VerificationFeasibility) || VerificationFeasibility < 0)
            issues.Add("VerificationFeasibility must be finite and nonnegative.");
        if (!double.IsFinite(ObjectiveRelative) || ObjectiveRelative < 0)
            issues.Add("ObjectiveRelative must be finite and nonnegative.");
        if (!double.IsFinite(MipRelativeGap) || MipRelativeGap < 0)
            issues.Add("MipRelativeGap must be finite and nonnegative.");
        if (TimeLimit <= TimeSpan.Zero)
            issues.Add("TimeLimit must be positive.");
        return issues;
    }
}

/// <summary>One verified bound or constraint row.</summary>
public sealed record ConstraintCheck(string Name, double Value, double Lower, double Upper, double ScaledViolation, bool Satisfied);

/// <summary>Independent re-evaluation of a candidate solution against the original problem.</summary>
public sealed record VerificationReport(
    bool Passed,
    double MaxScaledViolation,
    double RecomputedObjective,
    double? SolverObjective,
    double ObjectiveDiscrepancy,
    IReadOnlyList<ConstraintCheck> Checks,
    IReadOnlyList<string> Issues)
{
    /// <summary>Numerical KKT evidence when continuous verification reached the dual checks.</summary>
    public OptimalityReport? Optimality { get; init; }

    public IEnumerable<ConstraintCheck> Violations => Checks.Where(static c => !c.Satisfied);
}

/// <summary>The governed result of solving an <see cref="OptimizationProblem"/>.</summary>
public sealed record OptimizationResult(
    string ProblemName,
    OptimizationStatus Status,
    IReadOnlyList<double>? Solution,
    double? Objective,
    IReadOnlyList<double>? RejectedCandidate,
    string? SolverModelStatus,
    SolverIdentity? Solver,
    VerificationReport? Verification,
    OptimizationTolerances Tolerances,
    IReadOnlyList<string> Diagnostics,
    long Iterations,
    TimeSpan Elapsed)
{
    /// <summary>Scale, spectral tolerance and pinned numerical-engine evidence for quadratic admission.</summary>
    public QuadraticMatrixAnalysis? MatrixAnalysis { get; init; }

    /// <summary>Only continuous LP and convex QP results can carry numerical KKT evidence.</summary>
    public string VerificationScope => Verification?.Optimality switch
    {
        { Passed: true } => "Independent primal feasibility, objective and numerical KKT optimality checks for a continuous model.",
        { Passed: false } => "Continuous optimality verification failed. No solution is certified.",
        _ when Verification?.Passed == true => "Independent bound, row, integrality and objective checks. Integer optimality is solver-reported.",
        _ => "No independently verified solution."
    };

    /// <summary>True only for a solver-optimal solution that passed independent verification.</summary>
    public bool IsUsable => Status == OptimizationStatus.Optimal && Solution is not null;
}
