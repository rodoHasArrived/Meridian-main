using System.Diagnostics;

namespace Meridian.Optimization;

/// <summary>Raw termination state reported by a solver backend, before Meridian verification.</summary>
public enum BackendTermination
{
    Optimal,
    Infeasible,
    Unbounded,
    InfeasibleOrUnbounded,
    TimeLimit,
    IterationLimit,
    Error,
}

/// <summary>Unverified output of one backend run.</summary>
public sealed record BackendRun(
    BackendTermination Termination,
    IReadOnlyList<double>? Values,
    double? Objective,
    string NativeStatus,
    long Iterations)
{
    /// <summary>Continuous duals in original objective units. Never a MIP certificate.</summary>
    public ContinuousDuals? Duals { get; init; }
}

/// <summary>
/// Thin adapter over a concrete solver. Implementations translate the problem and report the raw
/// termination only; validation, cancellation, unavailability handling and independent verification
/// are owned by <see cref="OptimizationEngine"/> so every backend is held to the same rules.
/// </summary>
public interface IOptimizationBackend
{
    /// <summary>Returns the backend identity. May throw when the native runtime cannot be loaded.</summary>
    SolverIdentity Identify();

    BackendRun Run(OptimizationProblem problem, OptimizationTolerances tolerances);
}

/// <summary>
/// Shared optimisation entry point for Meridian workflows. It never returns a solution that has not
/// passed <see cref="SolutionVerifier"/>, never throws for solver-side failures, and reports an
/// unavailable native runtime as <see cref="OptimizationStatus.SolverUnavailable"/> so the calling
/// workflow stays usable.
/// </summary>
public sealed class OptimizationEngine
{
    private readonly IOptimizationBackend _backend;

    public OptimizationEngine(IOptimizationBackend backend)
    {
        ArgumentNullException.ThrowIfNull(backend);
        _backend = backend;
    }

    /// <summary>Engine backed by the reviewed HiGHS release.</summary>
    public static OptimizationEngine CreateDefault() => new(new Solvers.HighsOptimizationBackend());

    public SolverAvailability Probe()
    {
        try
        {
            return new SolverAvailability(true, _backend.Identify(), null);
        }
        catch (Exception ex) when (IsRuntimeLoadFailure(ex))
        {
            return new SolverAvailability(false, null, Describe(ex));
        }
    }

    public OptimizationResult Solve(
        OptimizationProblem problem,
        OptimizationTolerances? tolerances = null,
        CancellationToken cancellationToken = default) =>
        Solve(problem, tolerances, cancellationToken, null);

    // A domain check may only rule out a solution, after normal input, matrix and
    // tolerance validation. All candidate solutions still go through the verifier.
    internal OptimizationResult Solve(OptimizationProblem problem, OptimizationTolerances? tolerances,
        CancellationToken cancellationToken, Func<IReadOnlyList<string>>? findContradictions)
    {
        ArgumentNullException.ThrowIfNull(problem);
        tolerances ??= OptimizationTolerances.Default;
        var stopwatch = Stopwatch.StartNew();

        if (cancellationToken.IsCancellationRequested)
            return Result(problem, tolerances, OptimizationStatus.Cancelled, null, ["Cancelled before the solver was invoked."], stopwatch);

        var toleranceIssues = tolerances.Validate();
        if (toleranceIssues.Count > 0)
            return Result(problem, tolerances, OptimizationStatus.InvalidProblem, null, toleranceIssues, stopwatch);

        var issues = problem.Validate(out var matrixAnalysis);
        if (issues.Count > 0)
            return Result(problem, tolerances,
                matrixAnalysis?.Status switch
                {
                    QuadraticMatrixStatus.EngineUnavailable => OptimizationStatus.SolverUnavailable,
                    QuadraticMatrixStatus.NumericalFailure => OptimizationStatus.SolverFailed,
                    _ => OptimizationStatus.InvalidProblem,
                },
                null, issues, stopwatch) with
            { MatrixAnalysis = matrixAnalysis };

        if (cancellationToken.IsCancellationRequested)
            return Result(problem, tolerances, OptimizationStatus.Cancelled, null,
                ["Cancelled during numerical admission; the solver was not invoked."], stopwatch) with
            { MatrixAnalysis = matrixAnalysis };

        if (findContradictions is not null)
        {
            var contradictions = findContradictions();
            if (cancellationToken.IsCancellationRequested)
                return Result(problem, tolerances, OptimizationStatus.Cancelled, null,
                    ["Cancelled during feasibility checks."], stopwatch) with
                { MatrixAnalysis = matrixAnalysis };
            if (contradictions.Count > 0)
                return Result(problem, tolerances, OptimizationStatus.Infeasible, null, contradictions, stopwatch)
                    with
                { MatrixAnalysis = matrixAnalysis };
        }

        SolverIdentity identity;
        BackendRun run;
        try
        {
            identity = _backend.Identify();
            // A backend may scale its arrays in place. Keep the original constraints,
            // objective and matrix separate from the solver's working storage.
            var working = new OptimizationProblem(problem.Name, problem.Variables.ToArray(), problem.LinearObjective.ToArray(),
                problem.Constraints.Select(c => c with { Coefficients = c.Coefficients.ToArray() }).ToArray(),
                (double[,]?)problem.Quadratic?.Clone(), problem.ObjectiveOffset);
            run = _backend.Run(working, tolerances);
            if (run.Values is { } candidate)
                run = run with { Values = Array.AsReadOnly(candidate.ToArray()) };
        }
        catch (Exception ex) when (IsRuntimeLoadFailure(ex))
        {
            return Result(problem, tolerances, OptimizationStatus.SolverUnavailable, null, [Describe(ex)], stopwatch) with { MatrixAnalysis = matrixAnalysis };
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            return Result(problem, tolerances, OptimizationStatus.SolverFailed, null,
                [$"Solver backend raised {ex.GetType().Name}: {ex.Message}"], stopwatch) with
            { MatrixAnalysis = matrixAnalysis };
        }

        // This adapter does not forward cancellation to the reviewed wrapper's cooperative
        // overload. TimeLimit bounds run(); cancellation during it discards the returned result.
        if (cancellationToken.IsCancellationRequested)
            return Result(problem, tolerances, OptimizationStatus.Cancelled, identity,
                ["Cancelled while the solver was running; the result was discarded."], stopwatch, run) with
            { MatrixAnalysis = matrixAnalysis };

        switch (run.Termination)
        {
            case BackendTermination.Infeasible:
                return Result(problem, tolerances, OptimizationStatus.Infeasible, identity,
                    ["The constraints admit no feasible solution; no recommendation is produced."], stopwatch, run) with
                { MatrixAnalysis = matrixAnalysis };
            case BackendTermination.InfeasibleOrUnbounded:
                return Result(problem, tolerances, OptimizationStatus.InfeasibleOrUnbounded, identity,
                    [$"Solver reported {run.NativeStatus}. It could not distinguish infeasibility from an unbounded objective."],
                    stopwatch, run) with
                { MatrixAnalysis = matrixAnalysis };
            case BackendTermination.Unbounded:
                return Result(problem, tolerances, OptimizationStatus.Unbounded, identity,
                    [$"Solver reported {run.NativeStatus}; the objective is not bounded by the constraints as written."], stopwatch, run) with
                { MatrixAnalysis = matrixAnalysis };
            case BackendTermination.Optimal:
                break;
            default:
                return Result(problem, tolerances, OptimizationStatus.SolverFailed, identity,
                    [$"Solver stopped without a proven optimum ({run.NativeStatus})."], stopwatch, run) with
                { MatrixAnalysis = matrixAnalysis };
        }

        if (run.Values is null)
            return Result(problem, tolerances, OptimizationStatus.SolverFailed, identity,
                ["Solver reported optimal but returned no solution vector."], stopwatch, run) with
            { MatrixAnalysis = matrixAnalysis };

        var verification = SolutionVerifier.Verify(problem, run.Values, run.Objective, tolerances);
        if (verification.Passed && !problem.HasIntegerVariables)
            verification = ContinuousOptimality.Verify(problem, run.Values, run.Duals, tolerances, verification);
        if (!verification.Passed)
        {
            return new OptimizationResult(problem.Name, OptimizationStatus.VerificationFailed, null, null,
                run.Values, run.NativeStatus, identity, verification, tolerances,
                ["Solver claimed optimality but independent verification rejected the candidate.", .. verification.Issues],
                run.Iterations, stopwatch.Elapsed)
            { MatrixAnalysis = matrixAnalysis };
        }

        return new OptimizationResult(problem.Name, OptimizationStatus.Optimal, run.Values, verification.RecomputedObjective,
            null, run.NativeStatus, identity, verification, tolerances, [], run.Iterations, stopwatch.Elapsed)
        { MatrixAnalysis = matrixAnalysis };
    }

    private static OptimizationResult Result(
        OptimizationProblem problem,
        OptimizationTolerances tolerances,
        OptimizationStatus status,
        SolverIdentity? identity,
        IReadOnlyList<string> diagnostics,
        Stopwatch stopwatch,
        BackendRun? run = null) =>
        new(problem.Name, status, null, null, run?.Values, run?.NativeStatus, identity, null, tolerances,
            diagnostics, run?.Iterations ?? 0, stopwatch.Elapsed);

    internal static bool IsRuntimeLoadFailure(Exception ex) => ex switch
    {
        DllNotFoundException or EntryPointNotFoundException or BadImageFormatException => true,
        TypeInitializationException { InnerException: { } inner } => IsRuntimeLoadFailure(inner),
        _ => false,
    };

    private static string Describe(Exception ex) =>
        $"Optimisation solver runtime is unavailable on this machine ({ex.GetType().Name}: {ex.Message}). " +
        "Restore the Highs.Native package for this platform; other Meridian workflows are unaffected.";
}
