namespace Meridian.Optimization.Portfolio;

/// <summary>
/// Acquires HiGHS linear optimization through Meridian's existing governed engine. The
/// Rockafellar-Uryasev formulation minimizes t + sum(p_s*z_s)/(1-confidence), where
/// z_s >= -r_s*w-t and z_s >= 0. The independent financial check sorts actual decimal losses
/// and consumes exactly the required probability mass; it does not trust solver auxiliaries.
/// </summary>
public sealed class ExpectedShortfallPortfolio
{
    public const int MaximumAssets = 256;
    public const int MaximumScenarios = 2000;
    internal const string ProblemName = "expected-shortfall-portfolio";
    private readonly OptimizationEngine _engine;

    public ExpectedShortfallPortfolio(OptimizationEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _engine = engine;
    }

    public ExpectedShortfallResult Optimize(
        ExpectedShortfallRequest request,
        OptimizationTolerances? tolerances = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        tolerances ??= OptimizationTolerances.Default;
        string[] assumptions =
        [
            "Long-only, fully invested, single-currency analytical allocation; cash must be an explicit asset.",
            "Returns are simple return fractions over one declared horizon and income/price/fee basis; no compounding, annualization or basis conversion is inferred.",
            "Probabilities are supplied and sum to 1 without normalization; scenario expected shortfall and quantiles are not guaranteed future outcomes.",
            "Expected shortfall averages exactly 1-confidence probability mass of the largest losses, using fractional mass at the cutoff.",
            "Loss is negative return. Negative expected shortfall represents gains even in the selected tail; it is not floored at zero.",
            "Scenario dates, identities, version and provenance are caller declarations; this calculation does not certify their authenticity.",
            "No fees, taxes, transaction lots, leverage, liquidity, funding or FX conversion are inferred. No order or ledger posting is authorized.",
            "The current Meridian adapter bounds native solving by TimeLimit and discards results after cancellation; it does not invoke upstream cooperative interruption.",
        ];

        ExpectedShortfallResult Failure(OptimizationStatus status, IReadOnlyList<string> issues) =>
            new(new OptimizationResult(ProblemName, status, null, null, null, null, null, null,
                tolerances, issues, 0, TimeSpan.Zero), null, null, 1m, assumptions);

        if (cancellationToken.IsCancellationRequested)
            return Failure(OptimizationStatus.Cancelled, ["Cancelled before scenario admission."]);

        var snapshot = ExpectedShortfallModel.Snapshot(request, out var issues);
        if (snapshot is null)
            return Failure(OptimizationStatus.InvalidProblem, issues);

        OptimizationProblem problem;
        decimal lossScale;
        try
        { problem = ExpectedShortfallModel.Build(snapshot, out lossScale); }
        catch (OverflowException)
        {
            return Failure(OptimizationStatus.InvalidProblem, ["Scenario model arithmetic exceeded supported decimal precision."]);
        }
        var optimization = _engine.Solve(problem, tolerances, cancellationToken);
        if (!optimization.IsUsable)
            return new(optimization, snapshot, null, lossScale, assumptions);

        var plan = ExpectedShortfallVerifier.Verify(snapshot, optimization, lossScale, out issues);
        if (cancellationToken.IsCancellationRequested)
            return new(optimization with
            {
                Status = OptimizationStatus.Cancelled,
                Solution = null,
                Objective = null,
                Diagnostics = ["Cancelled during financial verification; the allocation was discarded."],
            }, snapshot, null, lossScale, assumptions);

        if (plan is null)
        {
            optimization = optimization with
            {
                Status = OptimizationStatus.VerificationFailed,
                RejectedCandidate = optimization.Solution,
                Solution = null,
                Objective = null,
                Diagnostics = [.. optimization.Diagnostics, .. issues],
                Verification = optimization.Verification! with
                {
                    Passed = false,
                    Issues = [.. optimization.Verification!.Issues, .. issues],
                },
            };
        }

        return new(optimization, snapshot, plan, lossScale, assumptions);
    }
}
