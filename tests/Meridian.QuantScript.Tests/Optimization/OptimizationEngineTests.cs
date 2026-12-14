using Meridian.Optimization;
using Meridian.Optimization.Solvers;

namespace Meridian.QuantScript.Tests.Optimization;

/// <summary>
/// Solver-level conformance for the HiGHS backend and the governed <see cref="OptimizationEngine"/>.
/// Every expected optimum is derived by hand (or by an independent brute-force / KKT computation in
/// the test), never read back from the solver under test.
/// </summary>
public sealed class OptimizationEngineTests
{
    private static readonly OptimizationEngine Engine = OptimizationEngine.CreateDefault();

    [Fact]
    public void Probe_ReportsReviewedHighsRuntimeVersionAndProvenance()
    {
        var availability = Engine.Probe();

        availability.IsAvailable.Should().BeTrue(availability.Reason);
        var identity = availability.Identity!;
        identity.Name.Should().Be("HiGHS");
        identity.License.Should().Be("MIT");
        identity.PackageId.Should().Be("Highs.Native");
        // Version-drift guard: the native runtime actually loaded must be the reviewed release.
        // Bumping Directory.Packages.props without re-reviewing (and updating the constants and
        // THIRD-PARTY-NOTICES.md) fails here.
        identity.RuntimeVersion.Should().Be(HighsOptimizationBackend.PackageVersion);
        identity.UpstreamCommit.Should().Be(HighsOptimizationBackend.UpstreamCommit);
    }

    [Fact]
    public void LinearProgram_TextbookVertex_MatchesHandDerivedOptimum()
    {
        // min −x − y  s.t.  x + 2y ≤ 4,  3x + y ≤ 6,  x, y ≥ 0.
        // Both rows bind at the optimum: x = 8/5, y = 6/5, objective = −14/5.
        var problem = new OptimizationProblem(
            "textbook-lp",
            [new DecisionVariable("x", 0, double.PositiveInfinity), new DecisionVariable("y", 0, double.PositiveInfinity)],
            [-1.0, -1.0],
            [LinearConstraint.AtMost("r1", [1.0, 2.0], 4.0), LinearConstraint.AtMost("r2", [3.0, 1.0], 6.0)]);

        var result = Engine.Solve(problem);

        result.Status.Should().Be(OptimizationStatus.Optimal, string.Join("; ", result.Diagnostics));
        result.Solution![0].Should().BeApproximately(1.6, 1e-9);
        result.Solution[1].Should().BeApproximately(1.2, 1e-9);
        result.Objective.Should().BeApproximately(-2.8, 1e-9);
        result.Verification!.Passed.Should().BeTrue();
        result.Solver!.Name.Should().Be("HiGHS");
    }

    [Fact]
    public void QuadraticProgram_TwoAssetMinimumVariance_MatchesClosedForm()
    {
        // σ1 = 0.20, σ2 = 0.10, ρ = 0.3 → cov = 0.006. Closed form:
        // w1* = (σ2² − cov) / (σ1² + σ2² − 2·cov) = 0.004 / 0.038.
        const double s11 = 0.04, s22 = 0.01, s12 = 0.006;
        var expectedW1 = (s22 - s12) / (s11 + s22 - 2 * s12);
        var expectedVariance = expectedW1 * expectedW1 * s11 + (1 - expectedW1) * (1 - expectedW1) * s22 + 2 * expectedW1 * (1 - expectedW1) * s12;

        var problem = new OptimizationProblem(
            "two-asset-mv",
            [new DecisionVariable("A", 0, 1), new DecisionVariable("B", 0, 1)],
            [0.0, 0.0],
            [LinearConstraint.Equal("budget", [1.0, 1.0], 1.0)],
            new double[,] { { 2 * s11, 2 * s12 }, { 2 * s12, 2 * s22 } });

        var result = Engine.Solve(problem);

        result.Status.Should().Be(OptimizationStatus.Optimal, string.Join("; ", result.Diagnostics));
        result.Solution![0].Should().BeApproximately(expectedW1, 1e-7);
        result.Objective.Should().BeApproximately(expectedVariance, 1e-10);
    }

    [Fact]
    public void QuadraticProgram_BindingReturnTarget_MatchesIndependentKktSolution()
    {
        // Diagonal covariance, bounds wide enough to stay inactive, target return binding.
        // KKT: 2Σw − λ·1 − γ·μ = 0, 1ᵀw = 1, μᵀw = r*. Solved here by plain Gaussian elimination.
        double[] variance = [0.04, 0.09, 0.0225];
        double[] mu = [0.05, 0.10, 0.07];
        const double target = 0.085;
        var expected = SolveKkt(variance, mu, target);
        expected.Should().OnlyContain(w => w > -0.5 && w < 1.5, "the box bounds must stay inactive for the KKT reference to apply");

        var q = new double[3, 3];
        for (var i = 0; i < 3; i++)
            q[i, i] = 2 * variance[i];
        var problem = new OptimizationProblem(
            "target-return-mv",
            [new DecisionVariable("A", -0.5, 1.5), new DecisionVariable("B", -0.5, 1.5), new DecisionVariable("C", -0.5, 1.5)],
            [0.0, 0.0, 0.0],
            [LinearConstraint.Equal("budget", [1.0, 1.0, 1.0], 1.0), LinearConstraint.AtLeast("target-return", mu, target)],
            q);

        var result = Engine.Solve(problem);

        result.Status.Should().Be(OptimizationStatus.Optimal, string.Join("; ", result.Diagnostics));
        for (var i = 0; i < 3; i++)
            result.Solution![i].Should().BeApproximately(expected[i], 1e-6);
        mu.Zip(result.Solution!, static (m, w) => m * w).Sum().Should().BeApproximately(target, 1e-8);
    }

    [Fact]
    public void MixedIntegerProgram_SmallKnapsack_MatchesBruteForce()
    {
        // max 5a + 4b + 3c  s.t. 2a + 3b + c ≤ 5, 4a + b + 2c ≤ 11, 3a + 4b + 2c ≤ 8, a,b,c ∈ {0..3}.
        double[] value = [5, 4, 3];
        double[][] rows = [[2, 3, 1], [4, 1, 2], [3, 4, 2]];
        double[] capacity = [5, 11, 8];
        var best = double.NegativeInfinity;
        for (var a = 0; a <= 3; a++)
            for (var b = 0; b <= 3; b++)
                for (var c = 0; c <= 3; c++)
                {
                    double[] x = [a, b, c];
                    if (rows.Select((r, i) => r.Zip(x, static (p, q) => p * q).Sum() <= capacity[i]).All(static ok => ok))
                        best = Math.Max(best, value.Zip(x, static (p, q) => p * q).Sum());
                }

        var problem = new OptimizationProblem(
            "knapsack",
            [new DecisionVariable("a", 0, 3, true), new DecisionVariable("b", 0, 3, true), new DecisionVariable("c", 0, 3, true)],
            value.Select(static v => -v).ToArray(),
            rows.Select((r, i) => LinearConstraint.AtMost($"cap{i}", r, capacity[i])).ToArray());

        var result = Engine.Solve(problem);

        result.Status.Should().Be(OptimizationStatus.Optimal, string.Join("; ", result.Diagnostics));
        (-result.Objective!.Value).Should().BeApproximately(best, 1e-9);
        result.Solution!.Should().OnlyContain(static x => Math.Abs(x - Math.Round(x)) < 1e-9);
    }

    [Fact]
    public void InfeasibleBudget_ReportsInfeasibleWithoutAnySolution()
    {
        // Three assets capped at 20% cannot be fully invested.
        var problem = new OptimizationProblem(
            "infeasible-budget",
            Enumerable.Range(0, 3).Select(static i => new DecisionVariable($"w{i}", 0, 0.2)).ToArray(),
            [0.0, 0.0, 0.0],
            [LinearConstraint.Equal("budget", [1.0, 1.0, 1.0], 1.0)],
            new double[,] { { 0.02, 0, 0 }, { 0, 0.03, 0 }, { 0, 0, 0.04 } });

        var result = Engine.Solve(problem);

        result.Status.Should().Be(OptimizationStatus.Infeasible);
        result.IsUsable.Should().BeFalse();
        result.Solution.Should().BeNull();
        result.Diagnostics.Should().ContainSingle(d => d.Contains("no recommendation", StringComparison.Ordinal));
    }

    [Fact]
    public void UnboundedObjective_IsReportedExplicitly()
    {
        var problem = new OptimizationProblem(
            "unbounded",
            [new DecisionVariable("x", 0, double.PositiveInfinity)],
            [-1.0],
            []);

        var result = Engine.Solve(problem);

        result.Status.Should().Be(OptimizationStatus.Unbounded);
        result.Solution.Should().BeNull();
    }

    [Fact]
    public void NonConvexQuadratic_IsRejectedBeforeTheSolverRuns()
    {
        var backend = new ScriptedBackend(_ => throw new InvalidOperationException("must not run"));
        var engine = new OptimizationEngine(backend);
        var problem = new OptimizationProblem(
            "indefinite",
            [new DecisionVariable("x", -1, 1), new DecisionVariable("y", -1, 1)],
            [0.0, 0.0],
            [],
            new double[,] { { 1, 2 }, { 2, 1 } });

        var result = engine.Solve(problem);

        result.Status.Should().Be(OptimizationStatus.InvalidProblem);
        result.Diagnostics.Should().Contain(d => d.Contains("not positive semidefinite", StringComparison.Ordinal));
        backend.Runs.Should().Be(0);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void NonFiniteCoefficient_IsInvalidProblem(double coefficient)
    {
        var problem = new OptimizationProblem(
            "non-finite",
            [new DecisionVariable("x", 0, 1)],
            [1.0],
            [LinearConstraint.AtMost("row", [coefficient], 1.0)]);

        Engine.Solve(problem).Status.Should().Be(OptimizationStatus.InvalidProblem);
    }

    [Fact]
    public void SolverClaimingOptimalForInfeasibleCandidate_IsRejectedByIndependentVerification()
    {
        // A defective backend returns weights that break the budget by 0.1% — material for a portfolio.
        var engine = new OptimizationEngine(new ScriptedBackend(_ =>
            new BackendRun(BackendTermination.Optimal, [0.5, 0.501], 0.0, "scripted-optimal", 1)));
        var problem = new OptimizationProblem(
            "lying-solver",
            [new DecisionVariable("A", 0, 1), new DecisionVariable("B", 0, 1)],
            [0.0, 0.0],
            [LinearConstraint.Equal("budget", [1.0, 1.0], 1.0)]);

        var result = engine.Solve(problem);

        result.Status.Should().Be(OptimizationStatus.VerificationFailed);
        result.Solution.Should().BeNull();
        result.RejectedCandidate.Should().Equal(0.5, 0.501);
        result.Verification!.Violations.Should().ContainSingle(c => c.Name == "budget");
    }

    [Fact]
    public void SolverReportingWrongObjective_IsRejected()
    {
        var engine = new OptimizationEngine(new ScriptedBackend(_ =>
            new BackendRun(BackendTermination.Optimal, [1.0], 5.0, "scripted-optimal", 1)));
        var problem = new OptimizationProblem("wrong-objective", [new DecisionVariable("x", 0, 2)], [2.0], []);

        var result = engine.Solve(problem);

        result.Status.Should().Be(OptimizationStatus.VerificationFailed);
        result.Verification!.RecomputedObjective.Should().Be(2.0);
    }

    [Fact]
    public void ToleranceWithinVerificationBudget_IsAccepted()
    {
        var engine = new OptimizationEngine(new ScriptedBackend(_ =>
            new BackendRun(BackendTermination.Optimal, [0.5, 0.5 + 1e-9], 0.0, "scripted-optimal", 1) { Duals = new([0], [0, 0]) }));
        var problem = new OptimizationProblem(
            "within-tolerance",
            [new DecisionVariable("A", 0, 1), new DecisionVariable("B", 0, 1)],
            [0.0, 0.0],
            [LinearConstraint.Equal("budget", [1.0, 1.0], 1.0)]);

        engine.Solve(problem).Status.Should().Be(OptimizationStatus.Optimal);
    }

    [Fact]
    public void MissingNativeRuntime_IsReportedAsSolverUnavailable()
    {
        var engine = new OptimizationEngine(new ScriptedBackend(
            _ => throw new InvalidOperationException("unused"),
            identify: () => throw new DllNotFoundException("Unable to load shared library 'highs'")));

        engine.Probe().IsAvailable.Should().BeFalse();
        engine.Probe().Reason.Should().Contain("Highs.Native");

        var result = engine.Solve(SimpleLp());
        result.Status.Should().Be(OptimizationStatus.SolverUnavailable);
        result.Diagnostics.Single().Should().Contain("other Meridian workflows are unaffected");
    }

    [Fact]
    public void HighsBackend_NativeLoadFailureDuringSolve_IsSolverUnavailable()
    {
        var engine = new OptimizationEngine(new HighsOptimizationBackend(() => throw new DllNotFoundException("highs")));

        engine.Solve(SimpleLp()).Status.Should().Be(OptimizationStatus.SolverUnavailable);
    }

    [Fact]
    public void BackendException_IsSolverFailedNotAThrow()
    {
        var engine = new OptimizationEngine(new ScriptedBackend(_ => throw new InvalidOperationException("native crash")));

        var result = engine.Solve(SimpleLp());

        result.Status.Should().Be(OptimizationStatus.SolverFailed);
        result.Diagnostics.Single().Should().Contain("native crash");
    }

    [Theory]
    [InlineData(BackendTermination.TimeLimit)]
    [InlineData(BackendTermination.IterationLimit)]
    [InlineData(BackendTermination.Error)]
    public void NonOptimalTermination_IsSolverFailed(BackendTermination termination)
    {
        var engine = new OptimizationEngine(new ScriptedBackend(_ => new BackendRun(termination, [0.3], 0.3, termination.ToString(), 7)));

        var result = engine.Solve(SimpleLp());

        result.Status.Should().Be(OptimizationStatus.SolverFailed);
        result.Solution.Should().BeNull();
    }

    [Fact]
    public void PreCancelledToken_DoesNotInvokeSolver()
    {
        var backend = new ScriptedBackend(_ => throw new InvalidOperationException("must not run"));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = new OptimizationEngine(backend).Solve(SimpleLp(), cancellationToken: cts.Token);

        result.Status.Should().Be(OptimizationStatus.Cancelled);
        backend.Runs.Should().Be(0);
    }

    [Fact]
    public void LargeAndTinyScales_AreBothVerifiedWithScaledTolerance()
    {
        // min x + y s.t. x ≥ 2.5e9, y ≥ 1e-7: optimum sits exactly on both bounds.
        var problem = new OptimizationProblem(
            "scales",
            [new DecisionVariable("x", 0, double.PositiveInfinity), new DecisionVariable("y", 0, double.PositiveInfinity)],
            [1.0, 1.0],
            [LinearConstraint.AtLeast("big", [1.0, 0.0], 2.5e9), LinearConstraint.AtLeast("tiny", [0.0, 1.0], 1e-7)]);

        var result = Engine.Solve(problem);

        result.Status.Should().Be(OptimizationStatus.Optimal);
        result.Solution![0].Should().BeApproximately(2.5e9, 1e-3);
        result.Solution[1].Should().BeApproximately(1e-7, 1e-12);
    }

    private static OptimizationProblem SimpleLp() =>
        new("simple", [new DecisionVariable("x", 0, 1)], [1.0], []);

    private static double[] SolveKkt(double[] variance, double[] mu, double target)
    {
        var n = variance.Length;
        var size = n + 2;
        var a = new double[size, size + 1];
        for (var i = 0; i < n; i++)
        {
            a[i, i] = 2 * variance[i];
            a[i, n] = -1;
            a[i, n + 1] = -mu[i];
            a[n, i] = 1;
            a[n + 1, i] = mu[i];
        }
        a[n, size] = 1;
        a[n + 1, size] = target;

        for (var col = 0; col < size; col++)
        {
            var pivot = Enumerable.Range(col, size - col).MaxBy(r => Math.Abs(a[r, col]));
            for (var k = 0; k <= size; k++)
                (a[col, k], a[pivot, k]) = (a[pivot, k], a[col, k]);
            for (var r = 0; r < size; r++)
            {
                if (r == col)
                    continue;
                var factor = a[r, col] / a[col, col];
                for (var k = col; k <= size; k++)
                    a[r, k] -= factor * a[col, k];
            }
        }
        return Enumerable.Range(0, n).Select(i => a[i, size] / a[i, i]).ToArray();
    }

    internal sealed class ScriptedBackend(Func<OptimizationProblem, BackendRun> run, Func<SolverIdentity>? identify = null) : IOptimizationBackend
    {
        public int Runs { get; private set; }

        public SolverIdentity Identify() =>
            identify?.Invoke() ?? new SolverIdentity("Scripted", "0.0.0", null, "none", "0.0.0", "n/a", "n/a", "n/a");

        public BackendRun Run(OptimizationProblem problem, OptimizationTolerances tolerances)
        {
            Runs++;
            return run(problem);
        }
    }
}
