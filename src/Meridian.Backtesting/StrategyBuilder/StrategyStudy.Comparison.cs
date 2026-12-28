namespace Meridian.Backtesting.StrategyBuilder;

public static partial class StrategyStudy
{
    /// <summary>
    /// Compare net close-to-close returns against a shared baseline. Declare the entire family
    /// before looking at results. Percentile intervals are pointwise, decisions are Holm-adjusted.
    /// </summary>
    public static StrategyComparison Compare(StrategyStudyRun baseline, IReadOnlyList<StrategyStudyRun> alternatives,
        StrategyComparisonSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(alternatives);
        ArgumentNullException.ThrowIfNull(settings);
        ct.ThrowIfCancellationRequested();
        if (alternatives.Count == 0)
            throw new ArgumentException("Choose at least one alternative.", nameof(alternatives));
        if (settings.BlockLength < 1 || settings.Replications is < 2 or > 1_000_000
            || !(settings.Confidence > 0 && settings.Confidence < 1))
            throw new ArgumentOutOfRangeException(nameof(settings), "Invalid block length, replications or confidence.");

        var panel = new StrategyStudyPanel([baseline, .. alternatives], ct);
        var reference = panel.Returns[0];
        var n = reference.Length;
        var family = new PairedStrategyComparison[alternatives.Count];
        var alpha = 1d - settings.Confidence;
        for (var i = 0; i < family.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            // Difference first, while the two returns are still decimals. A shared seed
            // then draws identical circular blocks for all alternatives on this calendar.
            var paired = new double[n];
            for (var t = 0; t < n; t++)
                paired[t] = (double)(panel.Returns[i + 1][t] - reference[t]);

            var alternative = panel.Outcomes[i + 1];
            var change = alternative.Pnl - panel.Outcomes[0].Pnl;
            var status = Eligibility();
            PairedStrategyInference? inference = null;
            var mean = paired.Average();
            if (status == StrategyInferenceStatus.Measured)
            {
                var estimate = SelectionBiasStatistics.BootstrapMean(paired, settings.Confidence,
                    settings.Replications, settings.BlockLength, settings.Seed, ct);
                mean = estimate.Mean;
                // A few ulps of summation noise do not establish sampling variation.
                var roundoff = 4 * n * (Math.BitIncrement(1d) - 1d) * paired.Max(Math.Abs);
                if (estimate.Upper - estimate.Lower <= roundoff)
                    status = StrategyInferenceStatus.DegenerateResamples;
                else
                    inference = new(estimate.Lower, estimate.Upper, estimate.TwoSidedPValue, 1d, false);
            }
            family[i] = new(alternative, change, change.Net / panel.Coverage.InitialCapital, mean, status, inference);

            StrategyInferenceStatus Eligibility()
            {
                if (panel.HasWarnings[0] || panel.HasWarnings[i + 1])
                    return StrategyInferenceStatus.EvidenceWarning;
                if (n < SelectionBiasStatistics.MinimumObservations)
                    return StrategyInferenceStatus.InsufficientObservations;
                if (n / settings.BlockLength < 4)
                    return StrategyInferenceStatus.InsufficientBlocks;
                if (paired.Min() == paired.Max())
                    return StrategyInferenceStatus.ConstantDifferences;
                // Identical circular block sums when d[t] = d[t + block]. If
                // there is no truncated final block every replicate has the same mean.
                if (n % settings.BlockLength == 0 && paired.AsSpan(settings.BlockLength)
                    .SequenceEqual(paired.AsSpan(0, n - settings.BlockLength)))
                    return StrategyInferenceStatus.DegenerateResamples;
                if (1d / (settings.Replications + 1) > alpha / family.Length)
                    return StrategyInferenceStatus.InsufficientReplications;
                return StrategyInferenceStatus.Measured;
            }
        }

        // Holm step-down. Unmeasurable comparisons retain their place in the family
        // size, like p=1, without publishing a fictitious p-value for those rows.
        var rank = 0;
        var adjusted = 0d;
        foreach (var index in Enumerable.Range(0, family.Length).Where(i => family[i].Inference is not null)
            .OrderBy(i => family[i].Inference!.TwoSidedPValue))
        {
            var raw = family[index].Inference!;
            adjusted = Math.Min(1d, Math.Max(adjusted, raw.TwoSidedPValue * (family.Length - rank)));
            family[index] = family[index] with { Inference = raw with { HolmPValue = adjusted, RejectZero = adjusted <= alpha } };
            rank++;
        }
        return new(panel.Coverage, settings, panel.Outcomes[0], Array.AsReadOnly(family));
    }
}
