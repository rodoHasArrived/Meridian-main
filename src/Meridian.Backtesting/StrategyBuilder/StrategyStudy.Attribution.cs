using System.Numerics;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>Read-only attribution and paired comparison of retained, controlled backtests.</summary>
public static partial class StrategyStudy
{
    /// <summary>At most 1,024 full runs in an exhaustive factorial experiment.</summary>
    public const int MaximumFactors = 10;

    /// <summary>
    /// Decomposes full minus baseline using every subset of the declared factors exactly once.
    /// Factor labels identify caller-controlled interventions, not inferred causes.
    /// </summary>
    public static StrategyAttribution Attribute(IReadOnlyList<string> factors,
        IReadOnlyList<StrategyCounterfactual> experiments, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(factors);
        ArgumentNullException.ThrowIfNull(experiments);
        ct.ThrowIfCancellationRequested();
        if (factors.Count is < 1 or > MaximumFactors)
            throw new ArgumentOutOfRangeException(nameof(factors), $"Choose between 1 and {MaximumFactors} factors.");
        var names = factors.ToArray();
        var bits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < names.Length; i++)
            if (string.IsNullOrWhiteSpace(names[i]) || names[i].Trim() != names[i] || !bits.TryAdd(names[i], 1 << i))
                throw new ArgumentException("Factor names must be nonempty, trimmed and distinct.", nameof(factors));

        var size = 1 << names.Length;
        if (experiments.Count != size)
            throw new ArgumentException($"These factors require exactly {size} counterfactual runs.", nameof(experiments));
        var runs = new StrategyStudyRun[size];
        foreach (var experiment in experiments)
        {
            if (experiment?.Run is null || experiment.EnabledFactors is null)
                throw new ArgumentException("Every subset needs its retained run.", nameof(experiments));
            var mask = 0;
            foreach (var enabled in experiment.EnabledFactors)
            {
                if (enabled is null || !bits.TryGetValue(enabled, out var bit) || (mask & bit) != 0)
                    throw new ArgumentException("Every enabled factor must be declared and appear once.", nameof(experiments));
                mask |= bit;
            }
            if (runs[mask] is not null)
                throw new ArgumentException("Duplicate factor subset. The experiment is incomplete.", nameof(experiments));
            runs[mask] = experiment.Run;
        }

        var panel = new StrategyStudyPanel(runs, ct);
        var dividends = panel.Outcomes.Select(o => o.Pnl).ToArray();
        // Möbius inversion on the subset lattice. Remove every lower-order effect once.
        for (var bit = 1; bit < size; bit <<= 1)
        {
            ct.ThrowIfCancellationRequested();
            for (var mask = 0; mask < size; mask++)
                if ((mask & bit) != 0)
                    dividends[mask] -= dividends[mask ^ bit];
        }

        var capital = panel.Coverage.InitialCapital;
        var coalitions = new StrategyCoalition[size];
        var shares = Enumerable.Repeat(StrategyPnl.Zero, names.Length).ToArray();
        var reconstructed = StrategyPnl.Zero;
        for (var mask = 0; mask < size; mask++)
        {
            var dividend = dividends[mask];
            reconstructed += dividend;
            var members = names.Where((_, i) => (mask & (1 << i)) != 0).ToArray();
            coalitions[mask] = new(Array.AsReadOnly(members), panel.Outcomes[mask], dividend, dividend.Net / capital);
            if (mask == 0)
                continue;
            // Each interaction contributes equally to its members' Shapley values.
            var part = dividend.Divide(BitOperations.PopCount((uint)mask));
            for (var i = 0; i < shares.Length; i++)
                if ((mask & (1 << i)) != 0)
                    shares[i] += part;
        }

        var full = panel.Outcomes[^1].Pnl;
        if (reconstructed.Trading != full.Trading || reconstructed.Commissions != full.Commissions
            || reconstructed.Funding != full.Funding || reconstructed.ExecutionPrice is { } price && price != full.ExecutionPrice)
            throw new ArithmeticException("The interaction components did not reconstruct the full outcome.");
        var change = full - panel.Outcomes[0].Pnl;
        var allocated = shares.Aggregate(StrategyPnl.Zero, (sum, x) => sum + x);
        var contributions = shares.Select((x, i) => new StrategyFactorShare(names[i], x, x.Net / capital)).ToArray();
        return new(panel.Coverage, Array.AsReadOnly(coalitions), change, change.Net / capital,
            Array.AsReadOnly(contributions), change - allocated);
    }
}
