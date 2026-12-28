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

    private const double QpRegularization = 1e-10;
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
        var budgetRow = ConstantQuadraticBudget(problem);
        var passQuadratic = budgetRow < 0 && problem.HasQuadraticTerm;
        // The default QP regularization can dominate small gradient components after scaling.
        // Keep the solver perturbation below the verification budget and check the original Q.
        if (passQuadratic)
            Require(solver.setDoubleOptionValue("qp_regularization_value", QpRegularization), "qp_regularization_value");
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

        if (passQuadratic)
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

        if (budgetRow >= 0)
            nativeStatus += " (constant quadratic on unit budget reduced to LP)";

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
        var curvature = budgetRow < 0 ? 0 : problem.Quadratic![0, 0];
        var run = new BackendRun(termination, solution.colvalue, objective + 0.5 * curvature, nativeStatus, iterations)
        {
            Duals = problem.HasIntegerVariables || solution.rowdual is null || solution.coldual is null
                ? null : new ContinuousDuals(
                    solution.rowdual.Select((d, i) => d * objectiveScale + (i == budgetRow ? curvature : 0)).ToArray(),
                    solution.coldual.Select(d => d * objectiveScale).ToArray())
        };
        return PolishExactHedge(problem, run, tolerances);
    }

    // Regularization perturbs both weights and the budget multiplier. At a zero optimum
    // even that tiny multiplier can give a unit relative gap. For a two-variable pure
    // quadratic, intersect the null direction with the budget, then prove Qx = 0.
    // Zero multipliers then satisfy stationarity and complementarity for every row.
    // The engine still checks the native objective, all constraints and the full KKT system.
    internal static BackendRun PolishExactHedge(OptimizationProblem problem, BackendRun run, OptimizationTolerances tolerances)
    {
        if (problem.Quadratic is not { } q || problem.Variables.Count != 2 || problem.LinearObjective.Any(c => c != 0) ||
            q[0, 1] >= 0 || q[0, 1] != q[1, 0] || q[0, 0] <= 0 || q[1, 1] <= 0 ||
            run.Values is not { Count: 2 } x || run.Duals is not { } duals ||
            duals.Columns is not [0, 0] || duals.Rows.Count != problem.Constraints.Count)
            return run;

        // Only the budget multiplier may need correction, within the scaled perturbation.
        var budget = -1;
        for (var i = 0; i < duals.Rows.Count; i++)
        {
            if (duals.Rows[i] == 0)
                continue;
            if (budget >= 0 || problem.Constraints[i] is not { Lower: 1, Upper: 1, Coefficients: [1, 1] } ||
                !double.IsFinite(duals.Rows[i]) || Math.Abs(duals.Rows[i]) > QpRegularization * ObjectiveScale(problem))
                return run;
            budget = i;
        }
        if (budget < 0)
            return run;

        var ratio = -q[0, 1] / q[1, 1];
        double[] weights = [1 / (1 + ratio), ratio / (1 + ratio)];
        if (weights.Sum() != 1 || !Cancels(q[0, 0], -q[0, 1]) || !Cancels(-q[1, 0], q[1, 1]))
            return run;

        // Only refine a nearby native solution. A binding limit can exclude the hedge.
        if (Math.Abs(weights[0] - x[0]) > tolerances.SolverPrimalFeasibility ||
            Math.Abs(weights[1] - x[1]) > tolerances.SolverPrimalFeasibility ||
            !SolutionVerifier.Verify(problem, x, run.Objective, tolerances).Passed ||
            SolutionVerifier.Verify(problem, weights, run.Objective, tolerances) is not { Passed: true, MaxScaledViolation: 0 })
            return run;

        return run with
        {
            Values = weights,
            Duals = duals with { Rows = new double[duals.Rows.Count] },
            NativeStatus = run.NativeStatus + " (polished zero-variance hedge)"
        };

        bool Cancels(double a, double b)
        {
            // Compare the product roundoff too, so a near hedge cannot round to a perfect one.
            var product = a * weights[0];
            // A product has up to 106 significant bits. Keep its low bits above underflow.
            return product >= Math.ScaleB(1d, -968) && product == b * weights[1] &&
                Math.FusedMultiplyAdd(a, weights[0], -product) == Math.FusedMultiplyAdd(b, weights[1], -product);
        }
    }

    // Identical histories produce Q = k·11ᵀ. With 1ᵀx = 1, the quadratic is exactly
    // k/2 and its gradient k·1 can be restored by adding k to the budget multiplier.
    // Solve the unperturbed feasibility LP: regularization of a flat QP can otherwise
    // create a nonzero reduced cost pointing at an inactive bound. Never infer this
    // identity from a tolerance. The engine still verifies the original QP and duals.
    internal static int ConstantQuadraticBudget(OptimizationProblem problem)
    {
        if (problem.Quadratic is not { Length: > 0 } q || q[0, 0] <= 0
            || problem.HasIntegerVariables || problem.LinearObjective.Any(c => c != 0))
            return -1;
        foreach (var value in q)
            if (value != q[0, 0])
                return -1;
        for (var i = 0; i < problem.Constraints.Count; i++)
        {
            var row = problem.Constraints[i];
            if (row.Lower == 1 && row.Upper == 1 && row.Coefficients.All(v => v == 1))
                return i;
        }
        return -1;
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
