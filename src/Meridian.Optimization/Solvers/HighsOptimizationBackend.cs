using System.Runtime.InteropServices;
using Highs;

namespace Meridian.Optimization.Solvers;

/// <summary>
/// <see cref="IOptimizationBackend"/> over the official HiGHS .NET wrapper (<c>Highs.Native</c>,
/// MIT, ERGO-Code). HiGHS solves LPs (dual simplex / IPM / PDLP), MIPs (branch-and-cut) and convex
/// QPs (active set). Meridian supplies problem translation only; the solving algorithms are reused
/// unchanged from upstream.
/// </summary>
public sealed class HighsOptimizationBackend : IOptimizationBackend
{
    public const string PackageId = "Highs.Native";
    public const string PackageVersion = "1.16.1";
    public const string UpstreamRepository = "https://github.com/ERGO-Code/HiGHS";
    public const string UpstreamCommit = "ae2dc9ee986af5687dc9c0bf2759f3d5e8b558da";
    public const string License = "MIT";

    private readonly Func<HighsLpSolver> _solverFactory;

    public HighsOptimizationBackend()
        : this(static () => new HighsLpSolver())
    {
    }

    /// <summary>Test seam: lets tests simulate a missing or failing native runtime.</summary>
    internal HighsOptimizationBackend(Func<HighsLpSolver> solverFactory)
    {
        _solverFactory = solverFactory;
    }

    public SolverIdentity Identify()
    {
        var version = $"{NativeMethods.Highs_versionMajor()}.{NativeMethods.Highs_versionMinor()}.{NativeMethods.Highs_versionPatch()}";
        string? gitHash = null;
        var hashPointer = NativeMethods.Highs_githash();
        if (hashPointer != IntPtr.Zero)
            gitHash = Marshal.PtrToStringAnsi(hashPointer);
        if (string.IsNullOrWhiteSpace(gitHash))
            gitHash = null;
        return new SolverIdentity("HiGHS", version, gitHash, PackageId, PackageVersion, License, UpstreamRepository, UpstreamCommit);
    }

    public BackendRun Run(OptimizationProblem problem, OptimizationTolerances tolerances)
    {
        ArgumentNullException.ThrowIfNull(problem);
        ArgumentNullException.ThrowIfNull(tolerances);

        using var solver = _solverFactory();
        Require(solver.setBoolOptionValue("output_flag", 0), "output_flag");
        Require(solver.setDoubleOptionValue("time_limit", Math.Max(0.001, tolerances.TimeLimit.TotalSeconds)), "time_limit");
        Require(solver.setDoubleOptionValue("primal_feasibility_tolerance", tolerances.SolverPrimalFeasibility), "primal_feasibility_tolerance");
        // The default QP regularization can dominate small gradient components after scaling.
        // Keep the solver perturbation below the verification budget and check the original Q.
        if (problem.HasQuadraticTerm)
            Require(solver.setDoubleOptionValue("qp_regularization_value", 1e-10), "qp_regularization_value");
        if (problem.HasIntegerVariables)
        {
            Require(solver.setDoubleOptionValue("mip_rel_gap", tolerances.MipRelativeGap), "mip_rel_gap");
            // HiGHS otherwise accepts integers within 1e-6, looser than the primal tolerance above. A 0/1 switch that far
            // from zero can carry real quantity past a fixed charge. HiGHS accepts no value below 1e-10.
            Require(solver.setDoubleOptionValue("mip_feasibility_tolerance", Math.Clamp(tolerances.SolverPrimalFeasibility, 1e-10, 1e-6)), "mip_feasibility_tolerance");
        }

        // Objective scaling: covariance entries are often ~1e-4, which leaves HiGHS' QP solver working
        // against absolute dual tolerances. Scaling c and Q by one positive constant does not move
        // the minimiser; the objective is un-scaled below and independently recomputed by the engine.
        var objectiveScale = ObjectiveScale(problem);
        var infinity = solver.getInfinity();
        var model = BuildModel(problem, infinity, objectiveScale);
        var passStatus = problem.HasIntegerVariables ? solver.passMip(model) : solver.passLp(model);
        if (passStatus == HighsStatus.kError)
            return new BackendRun(BackendTermination.Error, null, null, "passModel returned kError", 0);

        if (problem.HasQuadraticTerm)
        {
            var hessianStatus = solver.passHessian(BuildLowerTriangularHessian(problem.Quadratic!, objectiveScale));
            if (hessianStatus == HighsStatus.kError)
                return new BackendRun(BackendTermination.Error, null, null, "passHessian returned kError", 0);
        }

        var runStatus = solver.run();
        var modelStatus = solver.GetModelStatus();
        var info = solver.getInfo();
        // HiGHS reports -1 for counters that do not apply to the solved model class.
        long iterations = Math.Max(0, info.SimplexIterationCount) + Math.Max(0, info.IpmIterationCount)
            + Math.Max(0, info.PdlpIterationCount) + Math.Max(0L, info.NodeCount);
        var nativeStatus = $"{modelStatus} (run={runStatus})";

        if (runStatus == HighsStatus.kError)
            return new BackendRun(BackendTermination.Error, null, null, nativeStatus, iterations);

        var termination = modelStatus switch
        {
            HighsModelStatus.kOptimal => BackendTermination.Optimal,
            HighsModelStatus.kInfeasible => BackendTermination.Infeasible,
            HighsModelStatus.kUnbounded => BackendTermination.Unbounded,
            HighsModelStatus.kUnboundedOrInfeasible => BackendTermination.InfeasibleOrUnbounded,
            HighsModelStatus.kTimeLimit => BackendTermination.TimeLimit,
            HighsModelStatus.kIterationLimit => BackendTermination.IterationLimit,
            _ => BackendTermination.Error,
        };

        if (termination != BackendTermination.Optimal)
            return new BackendRun(termination, null, null, nativeStatus, iterations);

        var solution = solver.getSolution();
        var objective = (solver.getObjectiveValue() - problem.ObjectiveOffset) * objectiveScale + problem.ObjectiveOffset;
        // HiGHS minimises (c·x + ½ xᵀQx) / scale + offset. Both kinds of marginal
        // value therefore need the same multiplier. Copy before disposing the native solver.
        return new BackendRun(termination, solution.colvalue, objective, nativeStatus, iterations)
        {
            Duals = problem.HasIntegerVariables || solution.rowdual is null || solution.coldual is null
                ? null : new ContinuousDuals(
                    solution.rowdual.Select(d => d * objectiveScale).ToArray(),
                    solution.coldual.Select(d => d * objectiveScale).ToArray())
        };
    }

    /// <summary>Largest absolute linear or quadratic objective coefficient (1 when the objective is zero).</summary>
    internal static double ObjectiveScale(OptimizationProblem problem)
    {
        var scale = problem.LinearObjective.Select(Math.Abs).DefaultIfEmpty(0.0).Max();
        if (problem.Quadratic is { } q)
        {
            foreach (var value in q)
                scale = Math.Max(scale, Math.Abs(value));
        }
        return scale > 0.0 ? scale : 1.0;
    }

    internal static HighsModel BuildModel(OptimizationProblem problem, double infinity, double objectiveScale = 1.0)
    {
        var n = problem.Variables.Count;
        var m = problem.Constraints.Count;
        var cost = new double[n];
        var lower = new double[n];
        var upper = new double[n];
        var integrality = problem.HasIntegerVariables ? new int[n] : null;
        for (var j = 0; j < n; j++)
        {
            var v = problem.Variables[j];
            cost[j] = problem.LinearObjective[j] / objectiveScale;
            lower[j] = Clamp(v.Lower, infinity);
            upper[j] = Clamp(v.Upper, infinity);
            if (integrality is not null)
                integrality[j] = v.IsInteger ? (int)HighsIntegrality.kInteger : (int)HighsIntegrality.kContinuous;
        }

        var rowLower = new double[m];
        var rowUpper = new double[m];
        for (var i = 0; i < m; i++)
        {
            rowLower[i] = Clamp(problem.Constraints[i].Lower, infinity);
            rowUpper[i] = Clamp(problem.Constraints[i].Upper, infinity);
        }

        // Column-wise sparse matrix (CSC) of the constraint coefficients.
        var starts = new int[n];
        var indices = new List<int>();
        var values = new List<double>();
        for (var j = 0; j < n; j++)
        {
            starts[j] = indices.Count;
            for (var i = 0; i < m; i++)
            {
                var a = problem.Constraints[i].Coefficients[j];
                if (a != 0.0)
                {
                    indices.Add(i);
                    values.Add(a);
                }
            }
        }

        return new HighsModel(cost, lower, upper, rowLower, rowUpper, starts, [.. indices], [.. values],
            integrality, problem.ObjectiveOffset, HighsMatrixFormat.kColwise, HighsObjectiveSense.kMinimize);
    }

    /// <summary>HiGHS triangular Hessian format: lower triangle, stored column-wise.</summary>
    internal static HighsHessian BuildLowerTriangularHessian(double[,] q, double objectiveScale = 1.0)
    {
        var n = q.GetLength(0);
        var starts = new int[n];
        var indices = new List<int>();
        var values = new List<double>();
        for (var j = 0; j < n; j++)
        {
            starts[j] = indices.Count;
            for (var i = j; i < n; i++)
            {
                // Use the symmetric average so tiny asymmetries accepted by validation are not lost.
                // Scale before averaging: adding two large finite entries can overflow even when
                // the normalized Hessian and its symmetric average are representable.
                var value = i == j ? q[i, j] / objectiveScale
                    : 0.5 * (q[i, j] / objectiveScale) + 0.5 * (q[j, i] / objectiveScale);
                if (value != 0.0)
                {
                    indices.Add(i);
                    values.Add(value);
                }
            }
        }
        return new HighsHessian(n, starts, [.. indices], [.. values], HessianFormat.kTriangular);
    }

    private static double Clamp(double bound, double infinity) =>
        double.IsPositiveInfinity(bound) ? infinity : double.IsNegativeInfinity(bound) ? -infinity : bound;

    private static void Require(HighsStatus status, string option)
    {
        if (status == HighsStatus.kError)
            throw new InvalidOperationException($"HiGHS rejected option '{option}'.");
    }

    private static class NativeMethods
    {
        private const string Library = "highs";

        [DllImport(Library)]
        internal static extern int Highs_versionMajor();

        [DllImport(Library)]
        internal static extern int Highs_versionMinor();

        [DllImport(Library)]
        internal static extern int Highs_versionPatch();

        [DllImport(Library)]
        internal static extern IntPtr Highs_githash();
    }
}
