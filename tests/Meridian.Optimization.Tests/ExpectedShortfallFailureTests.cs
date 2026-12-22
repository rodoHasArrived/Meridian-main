using Meridian.Optimization;
using Meridian.Optimization.Portfolio;
using Meridian.Optimization.Solvers;

namespace Meridian.Optimization.Tests;

public sealed class ExpectedShortfallFailureTests
{
    private static ExpectedShortfallRequest Request() => ExpectedShortfallPortfolioTests.Request();

    [Theory]
    [InlineData("mixed-currency")]
    [InlineData("missing-return")]
    [InlineData("unknown-asset")]
    [InlineData("duplicate-asset")]
    [InlineData("duplicate-scenario")]
    [InlineData("probability-total")]
    [InlineData("zero-probability")]
    [InlineData("negative-probability")]
    [InlineData("confidence-one")]
    [InlineData("confidence-negative")]
    [InlineData("short-weight")]
    [InlineData("levered-loss")]
    [InlineData("unknown-group-member")]
    [InlineData("duplicate-group-member")]
    [InlineData("future-availability")]
    [InlineData("historical-without-date")]
    [InlineData("observation-after-availability")]
    [InlineData("missing-source")]
    [InlineData("missing-return-basis")]
    [InlineData("unsupported-origin")]
    [InlineData("zero-portfolio")]
    [InlineData("currency-overflow")]
    [InlineData("inflated-tolerance")]
    [InlineData("inflated-money-tolerance")]
    [InlineData("missing-assets")]
    [InlineData("null-scenario")]
    [InlineData("too-many-scenarios")]
    public void Optimize_InvalidFinancialEvidence_RefusesBeforeLoadingSolver(string scenario)
    {
        var request = Request();
        var first = request.Scenarios[0];
        var second = request.Scenarios[1];
        request = scenario switch
        {
            "mixed-currency" => request with { Assets = [new("A", "EUR"), request.Assets[1]] },
            "missing-return" => request with { Scenarios = [first with { Returns = new Dictionary<string, decimal> { ["A"] = 0 } }, second] },
            "unknown-asset" => request with { Scenarios = [first with { Returns = new Dictionary<string, decimal> { ["A"] = 0, ["C"] = 0 } }, second] },
            "duplicate-asset" => request with { Assets = [request.Assets[0], request.Assets[0]] },
            "duplicate-scenario" => request with { Scenarios = [first, first] },
            "probability-total" => request with { Scenarios = [first with { Probability = 0.49m }, second] },
            "zero-probability" => request with { Scenarios = [first with { Probability = 0 }, second with { Probability = 1 }] },
            "negative-probability" => request with { Scenarios = [first with { Probability = -0.1m }, second with { Probability = 1.1m }] },
            "confidence-one" => request with { ConfidenceLevel = 1 },
            "confidence-negative" => request with { ConfidenceLevel = -0.01m },
            "short-weight" => request with { Assets = [new("A", "USD", -0.1m), request.Assets[1]] },
            "levered-loss" => request with { Scenarios = [ExpectedShortfallPortfolioTests.Scenario("loss", 1, -1.01m, 0)] },
            "unknown-group-member" => request with { GroupLimits = [new("unknown", ["C"], 0, 1)] },
            "duplicate-group-member" => request with { GroupLimits = [new("duplicate", ["A", "A"], 0, 1)] },
            "future-availability" => request with { Scenarios = [first with { AvailableAt = request.Evidence.InformationAsOf.AddTicks(1) }, second] },
            "historical-without-date" => request with { Evidence = request.Evidence with { Kind = PortfolioScenarioKind.Historical } },
            "observation-after-availability" => request with { Scenarios = [first with { ObservationDate = new DateOnly(2027, 1, 1) }, second] },
            "missing-source" => request with { Evidence = request.Evidence with { SourceReference = "" } },
            "missing-return-basis" => request with { Evidence = request.Evidence with { ReturnBasis = "" } },
            "unsupported-origin" => request with { Evidence = request.Evidence with { Kind = (PortfolioScenarioKind)99 } },
            "zero-portfolio" => request with { PortfolioValue = 0 },
            "currency-overflow" => request with { PortfolioValue = decimal.MaxValue, Scenarios = [ExpectedShortfallPortfolioTests.Scenario("gain", 1, 2, 0)] },
            "inflated-tolerance" => request with { VerificationTolerance = 0.1m },
            "inflated-money-tolerance" => request with { MonetaryTolerance = 100m },
            "missing-assets" => request with { Assets = null! },
            "null-scenario" => request with { Scenarios = [null!] },
            _ => request with { Scenarios = Enumerable.Repeat(first, ExpectedShortfallPortfolio.MaximumScenarios + 1).ToArray() },
        };
        var backend = new NeverBackend();
        var result = new ExpectedShortfallPortfolio(new OptimizationEngine(backend)).Optimize(request);
        result.Status.Should().Be(OptimizationStatus.InvalidProblem, scenario);
        result.Plan.Should().BeNull();
        result.Optimization.Solution.Should().BeNull();
        result.Optimization.Diagnostics.Should().NotBeEmpty();
        backend.Calls.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Optimize_MissingOrIncompatibleRuntime_IsExplicitlyUnavailable(bool incompatible)
    {
        var result = new ExpectedShortfallPortfolio(new OptimizationEngine(new UnavailableBackend(incompatible))).Optimize(Request());
        result.Status.Should().Be(OptimizationStatus.SolverUnavailable);
        result.Plan.Should().BeNull();
        result.Inputs.Should().NotBeNull();
        result.Optimization.Diagnostics.Should().Contain(d => d.Contains("other Meridian workflows are unaffected"));
    }

    [Fact]
    public void Optimize_CancelledBeforeAdmission_DoesNotLoadRuntime()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var backend = new NeverBackend();
        var result = new ExpectedShortfallPortfolio(new OptimizationEngine(backend)).Optimize(Request(), cancellationToken: cancellation.Token);
        result.Status.Should().Be(OptimizationStatus.Cancelled);
        result.Plan.Should().BeNull();
        backend.Calls.Should().Be(0);
    }

    [Fact]
    public void Optimize_CancelledWhileBackendRuns_DiscardsTheCompletedSolution()
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var backend = new TransformBackend(run => { cancellation.Cancel(); return run; });
        var result = new ExpectedShortfallPortfolio(new OptimizationEngine(backend)).Optimize(Request(), cancellationToken: cancellation.Token);
        result.Status.Should().Be(OptimizationStatus.Cancelled);
        result.Plan.Should().BeNull();
        result.Optimization.Solution.Should().BeNull();
    }

    [Fact]
    public void Optimize_TimeLimitedBackend_NeverPublishesItsPartialCandidate()
    {
        var backend = new TransformBackend(run => run with { Termination = BackendTermination.TimeLimit });
        var result = new ExpectedShortfallPortfolio(new OptimizationEngine(backend)).Optimize(Request());
        result.Status.Should().Be(OptimizationStatus.SolverFailed);
        result.Plan.Should().BeNull();
    }

    [Fact]
    public void Optimize_CorruptedAllocation_EconomicCheckRejectsDespiteLooseSolverTolerances()
    {
        var backend = new TransformBackend(run =>
        {
            var values = run.Values!.ToArray();
            values[0] += 0.02;
            values[1] -= 0.02;
            return run with { Values = values };
        });
        var result = new ExpectedShortfallPortfolio(new OptimizationEngine(backend)).Optimize(Request(),
            new OptimizationTolerances { VerificationFeasibility = 1, ObjectiveRelative = 1 });
        result.Status.Should().Be(OptimizationStatus.VerificationFailed);
        result.Plan.Should().BeNull();
        result.Optimization.Diagnostics.Should().Contain(d => d.Contains("scenario-tail-objective"),
            "the independent original-scenario calculation must detect incorrect published losses");
    }

    [Fact]
    public void Optimize_CurrencyBudgetCannotHideBehindRelativeWeightTolerance()
    {
        var backend = new TransformBackend(run =>
        {
            var values = run.Values!.ToArray();
            values[0] += 0.000000001;
            return run with { Values = values };
        });
        var result = new ExpectedShortfallPortfolio(new OptimizationEngine(backend)).Optimize(Request() with { PortfolioValue = 1_000_000_000m },
            new OptimizationTolerances { VerificationFeasibility = 1, ObjectiveRelative = 1 });
        result.Status.Should().Be(OptimizationStatus.VerificationFailed);
        result.Plan.Should().BeNull();
        result.Optimization.Diagnostics.Should().Contain(d => d.Contains("allocated-value-conservation"));
    }

    [Fact]
    public void Optimize_SubprecisionReturnWithMaterialCurrencyLoss_CannotCertifyZeroRisk()
    {
        // .25 * 1e-28 is below decimal's return quantum, but .25 * 1e28 * 1e-28 is $0.25.
        var request = Request() with
        {
            PortfolioValue = 10_000_000_000_000_000_000_000_000_000m,
            Assets = [new("A", "USD", 0.25m, 0.25m), new("B", "USD", 0.75m, 0.75m)],
            Scenarios = [ExpectedShortfallPortfolioTests.Scenario("subprecision", 1, -0.0000000000000000000000000001m, 0)],
        };
        var result = new ExpectedShortfallPortfolio(OptimizationEngine.CreateDefault()).Optimize(request);
        result.Status.Should().Be(OptimizationStatus.VerificationFailed);
        result.Plan.Should().BeNull();
        result.Optimization.Diagnostics.Should().Contain(d => d.Contains("return-to-currency-loss-consistency"));
    }

    [Theory]
    [InlineData("asset")]
    [InlineData("group")]
    [InlineData("minimum-expected-return")]
    [InlineData("maximum-expected-shortfall")]
    public void Optimize_FractionallySmallConstraintViolation_IsMaterialInCurrency(string constraint)
    {
        var request = Request() with { PortfolioValue = 1_000_000_000m };
        request = constraint switch
        {
            "asset" => request with { Assets = [new("A", "USD", 0, 1m / 3m), request.Assets[1]] },
            "group" => request with { GroupLimits = [new("A-group", ["A"], 0, 1m / 3m)] },
            "minimum-expected-return" => request with { MinimumExpectedReturn = -1m / 30m },
            _ => request with { MaximumExpectedShortfall = 1m / 30m },
        };
        var backend = new TransformBackend(run =>
        {
            var values = run.Values!.ToArray();
            values[0] += 0.000000001;
            values[1] -= 0.000000001;
            return run with { Values = values };
        });
        var result = new ExpectedShortfallPortfolio(new OptimizationEngine(backend)).Optimize(request,
            new OptimizationTolerances { VerificationFeasibility = 1, ObjectiveRelative = 1 });
        var expectedCheck = constraint switch
        {
            "asset" => "asset-value:A",
            "group" => "group-value:A-group",
            _ => constraint + "-amount",
        };
        result.Status.Should().Be(OptimizationStatus.VerificationFailed);
        result.Plan.Should().BeNull();
        result.Optimization.Diagnostics.Should().Contain(d => d.Contains(expectedCheck),
            "a small fractional violation can exceed the separately declared currency budget");
    }

    [Fact]
    public void Optimize_CallerMutatesSourceWhileSolving_RetainsAndChecksFrozenInputs()
    {
        var request = Request();
        var mutableReturns = (Dictionary<string, decimal>)request.Scenarios[0].Returns;
        var backend = new TransformBackend(run => { mutableReturns["A"] = 0.9m; return run; });
        var result = new ExpectedShortfallPortfolio(new OptimizationEngine(backend)).Optimize(request);
        result.Status.Should().Be(OptimizationStatus.Optimal, string.Join("; ", result.Optimization.Diagnostics));
        result.Inputs!.Scenarios[0].Returns["A"].Should().Be(-0.2m);
        result.Plan!.ExpectedShortfall.Should().BeApproximately(1m / 30m, 0.0000000001m);
        Action mutateRetained = () => ((IDictionary<string, decimal>)result.Inputs.Scenarios[0].Returns)["A"] = 0;
        mutateRetained.Should().Throw<NotSupportedException>();
    }

    [Fact]
    public void Optimize_RuntimeVersionDifference_RemainsVisibleInEvidence()
    {
        var backend = new TransformBackend(static run => run, "synthetic-version-drift");
        var result = new ExpectedShortfallPortfolio(new OptimizationEngine(backend)).Optimize(Request());
        result.IsUsable.Should().BeTrue(string.Join("; ", result.Optimization.Diagnostics));
        result.Optimization.Solver!.RuntimeVersion.Should().Be("synthetic-version-drift");
        result.Optimization.Solver.PackageVersion.Should().Be(HighsOptimizationBackend.PackageVersion);
    }

    private sealed class NeverBackend : IOptimizationBackend
    {
        internal int Calls { get; private set; }
        public SolverIdentity Identify() { Calls++; throw new InvalidOperationException("Solver must not load for invalid evidence."); }
        public BackendRun Run(OptimizationProblem problem, OptimizationTolerances tolerances) => throw new InvalidOperationException();
    }

    private sealed class UnavailableBackend(bool incompatible) : IOptimizationBackend
    {
        public SolverIdentity Identify() => incompatible ? throw new EntryPointNotFoundException("synthetic incompatible runtime")
            : throw new DllNotFoundException("synthetic missing runtime");
        public BackendRun Run(OptimizationProblem problem, OptimizationTolerances tolerances) => throw new InvalidOperationException();
    }

    private sealed class TransformBackend(Func<BackendRun, BackendRun> transform, string? version = null) : IOptimizationBackend
    {
        private readonly HighsOptimizationBackend _native = new();
        public SolverIdentity Identify() => version is null ? _native.Identify() : _native.Identify() with { RuntimeVersion = version };
        public BackendRun Run(OptimizationProblem problem, OptimizationTolerances tolerances) => transform(_native.Run(problem, tolerances));
    }
}
