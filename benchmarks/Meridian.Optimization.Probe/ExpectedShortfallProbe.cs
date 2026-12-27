using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Optimization;
using Meridian.Optimization.Portfolio;
using Meridian.Optimization.Solvers;

/// <summary>Reproducible full-path measurement; financial correctness remains enforced by production verification.</summary>
internal static class ExpectedShortfallProbe
{
    private const int Seed = 20261220;
    private const int Warmups = 3;
    private const int Repetitions = 9;
    private static readonly DateTimeOffset Cutoff = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    internal static int Run()
    {
        var optimizer = new ExpectedShortfallPortfolio(OptimizationEngine.CreateDefault());
        var tolerances = OptimizationTolerances.Default with { TimeLimit = TimeSpan.FromSeconds(5) };
        var small = CreateRequest(8, 64);
        var large = CreateRequest(32, 256);
        var first = Measure(optimizer, small, tolerances, out var firstResult);
        var measurements = new List<object>();
        var allUsable = first.IsUsable;

        foreach (var request in new[] { small, large })
        {
            var warmupResults = new List<Sample>();
            for (var repeat = 0; repeat < Warmups; repeat++)
                warmupResults.Add(Measure(optimizer, request, tolerances, out _));

            var samples = new List<Sample>();
            for (var repeat = 0; repeat < Repetitions; repeat++)
                samples.Add(Measure(optimizer, request, tolerances, out _));

            var durations = samples.Select(static s => s.ElapsedMilliseconds).Order().ToArray();
            var allocations = samples.Select(static s => s.CurrentThreadManagedAllocatedBytes).Order().ToArray();
            allUsable &= warmupResults.All(static s => s.IsUsable) && samples.All(static s => s.IsUsable);
            measurements.Add(new
            {
                Assets = request.Assets.Count,
                Scenarios = request.Scenarios.Count,
                DerivedSeed = Seed + request.Assets.Count * 1000 + request.Scenarios.Count,
                DecisionVariables = request.Assets.Count + request.Scenarios.Count + 1,
                LinearRows = request.Scenarios.Count + 1 + request.GroupLimits!.Count,
                MedianMilliseconds = durations[Repetitions / 2],
                MinimumMilliseconds = durations[0],
                MaximumMilliseconds = durations[^1],
                MedianCurrentThreadManagedAllocatedBytes = allocations[Repetitions / 2],
                WarmupStatuses = warmupResults.Select(static s => s.Status).ToArray(),
                MeasuredStatuses = samples.GroupBy(static s => s.Status).ToDictionary(static g => g.Key, static g => g.Count()),
                Samples = samples,
            });
        }

        Console.WriteLine(JsonSerializer.Serialize(new
        {
            EvidenceScope = "Synthetic local full expected-shortfall integration including native solving and independent financial verification; no comparative speedup claim",
            Included = "Input snapshot, model construction, admission, native creation/solve, original primal/objective/KKT checks, decimal financial verification and retained result construction",
            Excluded = "Process startup, fixture generation, dataset acquisition, UI rendering, native/unmanaged allocations and allocations on other threads",
            Framework = RuntimeInformation.FrameworkDescription,
            OS = RuntimeInformation.OSDescription,
            Architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            ProcessorCount = Environment.ProcessorCount,
            GeneratorVersion = "seeded-common-plus-idiosyncratic-return-grid-v1",
            Seed,
            InformationAsOf = Cutoff,
            Currency = small.Currency,
            PortfolioValue = small.PortfolioValue,
            ConfidenceLevel = small.ConfidenceLevel,
            ReturnHorizon = small.Evidence.ReturnHorizon,
            ReturnBasis = small.Evidence.ReturnBasis,
            Probability = "Uniform explicit decimal probabilities; 64 and 256 divide one exactly",
            AssetBounds = "0 <= weight <= 0.35; total weight = 1",
            GroupBounds = "First half of asset identities has aggregate weight between 0.25 and 0.75",
            small.VerificationTolerance,
            small.MonetaryTolerance,
            Tolerances = tolerances,
            CalculationVersion = ExpectedShortfallResult.CalculationVersion,
            Solver = firstResult.Optimization.Solver,
            ColdFirstCall = new { Assets = small.Assets.Count, Scenarios = small.Scenarios.Count, Measurement = first },
            Warmups,
            Repetitions,
            AllResultsUsable = allUsable,
            Measurements = measurements,
        }, new JsonSerializerOptions { WriteIndented = true }));
        return allUsable ? 0 : 1;
    }

    /// <summary>Retains the original synthetic LP and native dual evidence without changing any solver or verifier budget.</summary>
    internal static int RunDiagnostics()
    {
        var backend = new RecordingBackend();
        var optimizer = new ExpectedShortfallPortfolio(new OptimizationEngine(backend));
        var tolerances = OptimizationTolerances.Default with { TimeLimit = TimeSpan.FromSeconds(5) };
        var request = CreateRequest(32, 256);
        var result = optimizer.Optimize(request, tolerances);
        var problem = backend.Problem ?? throw new InvalidOperationException("The native backend was not reached.");
        var run = backend.Result ?? throw new InvalidOperationException("The native backend did not return evidence.");
        var duals = run.Duals ?? throw new InvalidOperationException("The native solve returned no continuous duals.");
        const double epsilon = 2.2204460492503131e-16;
        var globalCostScale = problem.LinearObjective.Max(Math.Abs);
        var details = new List<object>();
        for (var column = 0; column < problem.Variables.Count; column++)
        {
            var gradient = new CompensatedSum();
            gradient.Add(duals.Columns[column]);
            var localMagnitude = Math.Abs(duals.Columns[column]);
            var nonzeroTerms = duals.Columns[column] == 0 ? 0 : 1;
            for (var row = 0; row < problem.Constraints.Count; row++)
            {
                var term = problem.Constraints[row].Coefficients[column] * duals.Rows[row];
                gradient.Add(term);
                localMagnitude += Math.Abs(term);
                if (term != 0)
                    nonzeroTerms++;
            }
            var cost = problem.LinearObjective[column];
            var residual = cost - gradient.Value;
            var allowance = cost == 0 ? 8 * epsilon * Math.Min(globalCostScale, localMagnitude) : 0;
            details.Add(new
            {
                Column = column,
                Variable = problem.Variables[column].Name,
                Cost = cost,
                CompensatedDualGradient = gradient.Value,
                Residual = residual,
                AbsoluteResidual = Math.Abs(residual),
                SumAbsoluteDualTerms = localMagnitude,
                GlobalCostScale = globalCostScale,
                NonzeroDualTerms = nonzeroTerms,
                EightUlpAllowance = allowance,
                ExceedsEightUlpAllowance = cost == 0 && Math.Abs(residual) > allowance,
            });
        }
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            EvidenceScope = "Synthetic diagnostic capture of the original LP and native duals; no tolerance or allocation changes",
            DiagnosticAllowanceDefinition = "EightUlpAllowance is the historical comparison budget 8*epsilon*min(global cost scale, local dual-term magnitude); current production verification determines Status",
            Seed,
            DerivedSeed = Seed + request.Assets.Count * 1000 + request.Scenarios.Count,
            Tolerances = tolerances,
            Status = result.Status.ToString(),
            result.Optimization.Diagnostics,
            result.Optimization.Solver,
            result.LossScale,
            OriginalInputs = request,
            OriginalLinearProgram = new
            {
                problem.Name,
                problem.Variables,
                problem.LinearObjective,
                problem.ObjectiveOffset,
                problem.Constraints,
            },
            NativeResult = run,
            CoordinateResiduals = details,
        }, new JsonSerializerOptions
        {
            WriteIndented = true,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        }));
        return result.IsUsable ? 0 : 1;
    }

    private static Sample Measure(ExpectedShortfallPortfolio optimizer, ExpectedShortfallRequest request,
        OptimizationTolerances tolerances, out ExpectedShortfallResult result)
    {
        var bytes = GC.GetAllocatedBytesForCurrentThread();
        var start = Stopwatch.GetTimestamp();
        result = optimizer.Optimize(request, tolerances);
        var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
        return new Sample(elapsed, allocated, result.Status.ToString(), result.IsUsable,
            result.Plan?.Allocations.Count ?? 0, result.Plan?.ScenarioLosses.Count ?? 0,
            result.Plan?.ExpectedReturn, result.Plan?.ExpectedShortfall, result.Plan?.ExpectedShortfallAmount,
            result.Optimization.Objective, result.LossScale, result.Optimization.Iterations,
            result.Optimization.Verification?.Checks.Count ?? 0, result.Plan?.Checks.Count ?? 0,
            result.Optimization.Diagnostics);
    }

    private static ExpectedShortfallRequest CreateRequest(int assetCount, int scenarioCount)
    {
        var random = new Random(Seed + assetCount * 1000 + scenarioCount);
        var assets = Enumerable.Range(0, assetCount).Select(i => new ScenarioPortfolioAsset($"SYNTHETIC-{i:D3}", "USD", 0, 0.35m)).ToArray();
        var scenarios = new List<PortfolioReturnScenario>();
        for (var row = 0; row < scenarioCount; row++)
        {
            var common = random.Next(-500, 501) / 10_000m;
            var returns = assets.ToDictionary(static a => a.AssetId,
                _ => common + random.Next(-300, 301) / 10_000m + 0.005m, StringComparer.Ordinal);
            scenarios.Add(new PortfolioReturnScenario($"SYNTHETIC-SCENARIO-{row:D4}", 1m / scenarioCount,
                returns, Cutoff.AddDays(-1)));
        }
        return new ExpectedShortfallRequest("USD", 1_000_000m, assets, scenarios, 0.95m,
            new PortfolioScenarioEvidence($"synthetic-probe-{assetCount}x{scenarioCount}", "1",
                $"Meridian.Optimization.Probe seed={Seed}; derived-seed={Seed + assetCount * 1000 + scenarioCount}",
                Cutoff, "one synthetic period", "simple price returns; income excluded; no fees", PortfolioScenarioKind.Synthetic))
        {
            GroupLimits = [new ScenarioPortfolioGroupLimit("first-half", assets.Take(assetCount / 2).Select(static a => a.AssetId).ToArray(), 0.25m, 0.75m)],
        };
    }

    private sealed record Sample(double ElapsedMilliseconds, long CurrentThreadManagedAllocatedBytes,
        string Status, bool IsUsable, int AllocationCount, int ScenarioCount, decimal? ExpectedReturn,
        decimal? ExpectedShortfall, decimal? ExpectedShortfallAmount, double? ScaledSolverObjective,
        decimal LossScale, long SolverIterations, int PrimalCheckCount, int FinancialCheckCount,
        IReadOnlyList<string> Diagnostics);

    private sealed class RecordingBackend : IOptimizationBackend
    {
        private readonly HighsOptimizationBackend _native = new();
        internal OptimizationProblem? Problem { get; private set; }
        internal BackendRun? Result { get; private set; }
        public SolverIdentity Identify() => _native.Identify();
        public BackendRun Run(OptimizationProblem problem, OptimizationTolerances tolerances)
        {
            Problem = problem;
            return Result = _native.Run(problem, tolerances);
        }
    }

    private struct CompensatedSum
    {
        private double _sum;
        private double _correction;
        internal readonly double Value => _sum + _correction;
        internal void Add(double term)
        {
            var next = _sum + term;
            _correction += Math.Abs(_sum) >= Math.Abs(term) ? (_sum - next) + term : (term - next) + _sum;
            _sum = next;
        }
    }
}
