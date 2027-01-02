using Meridian.Backtesting.StrategyBuilder;
using Meridian.Execution.PaperMatching;
using static Meridian.Backtesting.Research.ExecutionArm;
using static Meridian.Backtesting.StrategyBuilder.StrategyInferenceStatus;

namespace Meridian.Backtesting.Research;

internal static class ExecutionExperimentStatistics
{
    internal static ExecutionExperimentResult Summarize(IReadOnlyList<ExecutionSessionResult> rows,
        ExecutionDesign design, ConformalCalibration calibration, ExecutionAssumptions assumptions, CancellationToken ct)
    {
        var summary = Enum.GetValues<ExecutionArm>().ToDictionary(arm => arm, arm => SummarizeArm(rows, arm));
        decimal[] Savings(ExecutionArm baseline, ExecutionArm alternative) =>
            rows.Select(r => r.Trials[baseline].ShortfallBps - r.Trials[alternative].ShortfallBps).ToArray();
        SessionEstimate Estimate(decimal[] sample) => Infer(sample, design.Inference, ct);

        var balance = new ExecutionBalance(rows.Count(r => r.PointBps is null), rows.Count(r => r.PlaceboPointBps is null),
            rows.Count(r => Math.Abs(r.Trials[ShiftedPlacebo].FirstRequested - Math.Abs(r.Shares) / 2)
                != Math.Abs(r.Trials[Adaptive].FirstRequested - Math.Abs(r.Shares) / 2)),
            rows.Count(r => r.Trials[ShiftedPlacebo].Filled != r.Trials[Adaptive].Filled),
            rows.Count(r => r.Trials[MatchedControl].Filled != r.Trials[Adaptive].Filled));
        SessionEstimate Against(ExecutionArm arm, bool compromised)
        {
            var savings = Savings(arm, Adaptive);
            return compromised ? new(ReportedMean(savings), EvidenceWarning, null, null) : Estimate(savings);
        }

        // Two-factor Möbius inversion in cost savings. Difference within session before resampling.
        var activity = Savings(Twap, MatchedControl);
        var signal = Savings(Twap, ReferenceWithSignal);
        var total = Savings(Twap, Adaptive);
        var interaction = total.Select((value, i) => value - activity[i] - signal[i]).ToArray();
        var a = Estimate(activity);
        var b = Estimate(signal);
        var full = Estimate(total);
        // Assign any decimal division residual to the interaction, not to either main effect.
        var cross = Estimate(interaction) with { Mean = full.Mean - (a.Mean + b.Mean) };
        var attribution = new ExecutionAttribution(a, b, cross, full,
            Against(MatchedControl, balance.MatchedFillDiscrepancies > 0 || balance.MissingPoints > 0),
            Against(ShiftedPlacebo, balance.PlaceboFillDiscrepancies > 0 || balance.PlaceboSizeDiscrepancies > 0
                || balance.MissingPlaceboPoints > 0 || balance.MissingPoints > 0),
            Estimate(Savings(Adaptive, Conformal)));
        if (a.Mean + b.Mean + cross.Mean != full.Mean || attribution.ActivityShare + attribution.SignalShare != full.Mean)
            throw new ArithmeticException("Execution attribution does not reconcile at reporting precision.");

        var eligible = rows.Where(r => r.Gate.Interval is not null).ToArray();
        var covered = eligible.Select(r => r.Gate.Interval!.Contains(r.ActualBps) ? 1m : 0m).ToArray();
        // Compressing gaps would make non-adjacent sessions neighbors in a block.
        SessionEstimate? coverage = eligible.Length == 0 ? null : eligible.Length == rows.Count
            ? Estimate(covered) : new(covered.Average(), EvidenceWarning, null, null);
        var intervals = new IntervalDiagnostics(eligible.Length, (int)covered.Sum(), rows.Count(r => r.Gate.Accepted),
            MeanWidth(eligible), coverage);
        return new(design, calibration, assumptions, rows, summary.AsReadOnly(), attribution, intervals,
            balance, TimeSpan.Zero);
    }

    // Both endpoints can fit even if their distance or the sum of widths cannot.
    // Keep coverage in that case and withhold an out-of-range summary.
    private static decimal? MeanWidth(ExecutionSessionResult[] eligible)
    {
        if (eligible.Length == 0)
            return null;
        const decimal largestHalf = (decimal.MaxValue - 1m) / 2m;
        if (eligible.All(r => r.Gate.Interval!.HalfWidth <= largestHalf / eligible.Length))
            return 2m * eligible.Average(r => r.Gate.Interval!.HalfWidth);
        decimal mean = 0;
        for (var i = 0; i < eligible.Length; i++)
            mean += (eligible[i].Gate.Interval!.HalfWidth - mean) / (i + 1);
        return mean <= largestHalf ? 2m * mean : null;
    }

    private static ExecutionArmSummary SummarizeArm(IReadOnlyList<ExecutionSessionResult> rows, ExecutionArm arm)
    {
        var costs = rows.Select(r => r.Trials[arm].ShortfallBps).Order().ToArray();
        var mean = costs.Average();
        decimal? variance = costs.Length < 2 ? null :
            costs.Sum(cost => (cost - mean) * (cost - mean)) / (costs.Length - 1);
        return new(mean, variance, costs[(int)decimal.Ceiling(costs.Length * 0.95m) - 1],
            rows.Sum(r => r.Trials[arm].Turnover),
            (decimal)rows.Count(r => r.Trials[arm].Filled == Math.Abs(r.Shares)) / rows.Count,
            rows.Sum(r => (decimal)r.Trials[arm].Filled) / rows.Sum(r => (decimal)Math.Abs(r.Shares)));
    }

    // Retain unrounded paired observations for inference. Bound reported precision so repeating
    // decimals cannot leave a spurious residual after allocating the interaction.
    private static decimal ReportedMean(decimal[] sample) => decimal.Round(sample.Average(), 12);

    private static SessionEstimate Infer(decimal[] sample, StrategyComparisonSettings settings, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var mean = ReportedMean(sample);
        if (sample.Length < SelectionBiasStatistics.MinimumObservations)
            return new(mean, InsufficientObservations, null, null);
        if (sample.Length / settings.BlockLength < 4)
            return new(mean, InsufficientBlocks, null, null);
        if (sample.Min() == sample.Max())
            return new(mean, ConstantDifferences, null, null);
        if ((1 - settings.Confidence) * (settings.Replications + 1) < 2)
            return new(mean, InsufficientReplications, null, null);

        var values = Array.ConvertAll(sample, decimal.ToDouble);
        var estimate = SelectionBiasStatistics.BootstrapMean(values, settings.Confidence, settings.Replications,
            settings.BlockLength, settings.Seed, ct);
        var roundoff = 4 * values.Length * (Math.BitIncrement(1d) - 1d) * values.Max(Math.Abs);
        return estimate.Upper - estimate.Lower <= roundoff
            ? new(mean, DegenerateResamples, null, null)
            : new(mean, Measured, estimate.Lower, estimate.Upper);
    }
}
