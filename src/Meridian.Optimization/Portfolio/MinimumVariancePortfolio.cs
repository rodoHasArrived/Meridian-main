namespace Meridian.Optimization.Portfolio;

/// <summary>An investable asset with its expected return (in the request's return unit) and weight bounds.</summary>
public sealed record PortfolioAsset(string Symbol, double ExpectedReturn, double MinWeight = 0.0, double MaxWeight = 1.0);

/// <summary>Aggregate weight limit across a group of assets (sector, issuer, liquidity bucket, …).</summary>
public sealed record PortfolioGroupLimit(string Name, IReadOnlyCollection<string> Symbols, double MinWeight, double MaxWeight);

/// <summary>
/// Fully-invested minimum-variance request. <see cref="Covariance"/> rows/columns follow
/// <see cref="Assets"/> order and must use the same return unit as <see cref="PortfolioAsset.ExpectedReturn"/>.
/// </summary>
public sealed record MinimumVarianceRequest(
    IReadOnlyList<PortfolioAsset> Assets,
    double[,] Covariance,
    double? TargetReturn = null,
    IReadOnlyList<PortfolioGroupLimit>? GroupLimits = null,
    string ReturnUnit = "per period");

public sealed record PortfolioAllocation(string Symbol, double Weight);

/// <summary>Governed minimum-variance outcome. Allocations are present only when <see cref="IsUsable"/>.</summary>
public sealed record MinimumVarianceResult(
    OptimizationResult Optimization,
    IReadOnlyList<PortfolioAllocation>? Allocations,
    double? ExpectedReturn,
    double? Variance,
    double? Volatility,
    IReadOnlyList<string> Assumptions)
{
    public OptimizationStatus Status => Optimization.Status;
    public bool IsUsable => Optimization.IsUsable && Allocations is not null;
}

/// <summary>
/// Long/short-bounded, fully-invested minimum-variance portfolio construction solved as a convex QP:
/// <c>min wᵀΣw</c> s.t. <c>Σw = 1</c>, <c>lᵢ ≤ wᵢ ≤ uᵢ</c>, optional <c>μᵀw ≥ target</c> and group limits.
/// The result is an analytical proposal only; it carries no order authority and does not touch
/// portfolio records.
/// </summary>
public sealed class MinimumVariancePortfolio
{
    private readonly OptimizationEngine _engine;

    public MinimumVariancePortfolio(OptimizationEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _engine = engine;
    }

    public MinimumVarianceResult Optimize(
        MinimumVarianceRequest request,
        OptimizationTolerances? tolerances = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var assumptions = new List<string>
        {
            "Objective: minimise portfolio variance wᵀΣw using the supplied covariance matrix as given.",
            "Budget: weights sum to exactly 1 (fully invested); cash must be modelled as an explicit asset.",
            $"Expected returns and covariance are interpreted in the same unit ({request.ReturnUnit}).",
            "Inputs are estimates; the allocation is an analytical proposal, not an order or a guaranteed outcome.",
        };

        var problem = BuildProblem(request, out var requestIssues);
        if (requestIssues.Count > 0)
        {
            var invalid = new OptimizationResult("minimum-variance-portfolio", OptimizationStatus.InvalidProblem, null, null, null,
                null, null, null, tolerances ?? OptimizationTolerances.Default, requestIssues, 0, TimeSpan.Zero);
            return new MinimumVarianceResult(invalid, null, null, null, null, assumptions);
        }

        var result = _engine.Solve(problem!, tolerances, cancellationToken,
            () => MinimumVarianceFeasibility.Contradictions(request));
        if (!result.IsUsable)
            return new MinimumVarianceResult(result, null, null, null, null, assumptions);

        var weights = result.Solution!;
        var n = request.Assets.Count;
        var returnSum = new CompensatedSum();
        var variance = 0.0;
        for (var i = 0; i < n; i++)
        {
            returnSum.AddProduct(request.Assets[i].ExpectedReturn, weights[i]);
            for (var j = 0; j < n; j++)
                variance += weights[i] * request.Covariance[i, j] * weights[j];
        }

        var expectedReturn = returnSum.Value;
        if (!double.IsFinite(expectedReturn) || !double.IsFinite(variance) || variance < 0)
        {
            const string reason = "Portfolio return or variance is non-finite, or the recomputed variance is negative; no allocation or zero-risk claim is published.";
            var rejected = result with
            {
                Status = OptimizationStatus.VerificationFailed,
                Solution = null,
                Objective = null,
                RejectedCandidate = weights,
                Diagnostics = [.. result.Diagnostics, reason],
                Verification = result.Verification! with { Passed = false, Issues = [.. result.Verification!.Issues, reason] },
            };
            return new MinimumVarianceResult(rejected, null, null, null, null, assumptions);
        }

        var allocations = request.Assets.Select((asset, i) => new PortfolioAllocation(asset.Symbol, weights[i])).ToArray();
        return new MinimumVarianceResult(result, allocations, expectedReturn, variance, Math.Sqrt(variance), assumptions);
    }

    internal static OptimizationProblem? BuildProblem(MinimumVarianceRequest request, out List<string> issues)
    {
        issues = [];
        var assets = request.Assets ?? [];
        var n = assets.Count;
        if (n == 0)
            issues.Add("At least one asset is required.");

        if (assets.Any(a => a is null || string.IsNullOrWhiteSpace(a.Symbol)))
        {
            issues.Add("Each portfolio asset must have a symbol.");
            return null;
        }

        var duplicates = assets.GroupBy(static a => a.Symbol, StringComparer.Ordinal).Where(static g => g.Count() > 1).Select(static g => g.Key).ToList();
        if (duplicates.Count > 0)
            issues.Add($"Duplicate symbols: {string.Join(", ", duplicates)}.");

        if (request.Covariance is null || request.Covariance.GetLength(0) != n || request.Covariance.GetLength(1) != n)
            issues.Add($"Covariance matrix must be {n}x{n} in asset order.");

        foreach (var asset in assets.Where(static a => !double.IsFinite(a.ExpectedReturn)))
            issues.Add($"Expected return for '{asset.Symbol}' is not finite.");

        if (request.TargetReturn is { } target && !double.IsFinite(target))
            issues.Add("Target return is not finite.");

        var index = assets.Select((a, i) => (a.Symbol, i)).GroupBy(static t => t.Symbol, StringComparer.Ordinal)
            .ToDictionary(static g => g.Key, static g => g.First().i, StringComparer.Ordinal);
        foreach (var group in request.GroupLimits ?? [])
        {
            if (group is null || string.IsNullOrWhiteSpace(group.Name) || group.Symbols is not { Count: > 0 })
            {
                issues.Add("Every group limit requires a name and at least one symbol.");
                continue;
            }
            var unknown = group.Symbols.Where(s => string.IsNullOrWhiteSpace(s) || !index.ContainsKey(s)).ToList();
            if (unknown.Count > 0)
                issues.Add($"Group '{group.Name}' references unknown symbols: {string.Join(", ", unknown)}.");
        }

        if (issues.Count > 0)
            return null;

        var variables = assets.Select(static a => new DecisionVariable(a.Symbol, a.MinWeight, a.MaxWeight)).ToArray();
        var constraints = new List<LinearConstraint>
        {
            LinearConstraint.Equal("budget", Enumerable.Repeat(1.0, n).ToArray(), 1.0),
        };
        if (request.TargetReturn is { } minimumReturn)
            constraints.Add(LinearConstraint.AtLeast("target-return", assets.Select(static a => a.ExpectedReturn).ToArray(), minimumReturn));

        foreach (var group in request.GroupLimits ?? [])
        {
            var row = new double[n];
            foreach (var symbol in group.Symbols)
                row[index[symbol]] = 1.0;
            constraints.Add(new LinearConstraint($"group:{group.Name}", row, group.MinWeight, group.MaxWeight));
        }

        // HiGHS minimises ½·wᵀQw, so Q = 2Σ makes the objective exactly the portfolio variance.
        var q = new double[n, n];
        for (var i = 0; i < n; i++)
            for (var j = 0; j < n; j++)
                q[i, j] = 2.0 * request.Covariance![i, j];

        return new OptimizationProblem("minimum-variance-portfolio", variables, new double[n], constraints, q);
    }
}
