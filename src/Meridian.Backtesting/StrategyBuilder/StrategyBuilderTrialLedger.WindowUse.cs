using Meridian.Strategies.Interfaces;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>How many variants were run over one set of instruments between two dates.</summary>
/// <param name="Symbols">Instrument symbols, upper case and sorted.</param>
/// <param name="From">First day, inclusive.</param>
/// <param name="To">Last day, inclusive.</param>
/// <param name="Variants">Distinct variants first tried there.</param>
public sealed record StrategyBuilderTrialUse(IReadOnlyList<string> Symbols, DateOnly From, DateOnly To, int Variants)
{
    /// <summary>The instruments and dates a request reads, with no variants counted yet.</summary>
    public static StrategyBuilderTrialUse? Of(StrategyBuilderBacktestRequest? request) =>
        request?.Definition is not { } definition
            ? null
            : new(
                [.. definition.Instruments.Select(static instrument => (instrument.Symbol ?? string.Empty).Trim().ToUpperInvariant())
                    .Where(static symbol => symbol.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
                request.From, request.To, 0);
}

/// <summary>
/// How far other saved definitions have already used the same instruments over the same days. It is
/// information for the researcher: it stops nothing and changes no statistic.
/// </summary>
/// <param name="Definitions">Other definitions with a variant that shares an instrument and at least one day.</param>
/// <param name="Variants">Their distinct variants that do.</param>
/// <param name="DefinitionsWithoutWindow">Other definitions with variants counted before instruments and dates were noted.</param>
/// <param name="VariantsWithoutWindow">Those variants. Whether they used this window is unknown.</param>
/// <param name="UnreadableDefinitions">Other definitions whose count could not be read.</param>
public sealed record StrategyBuilderWindowUse(
    int Definitions,
    int Variants,
    int DefinitionsWithoutWindow,
    int VariantsWithoutWindow,
    int UnreadableDefinitions);

public sealed partial class StrategyBuilderTrialLedger : IStrategyBuilderTrialCounts
{
    /// <inheritdoc/>
    public async Task<int?> CountAsync(string tenantId, string companyId, string definitionId, CancellationToken ct = default) =>
        (await ReadAsync(tenantId, companyId, definitionId, ct).ConfigureAwait(false)).DistinctTrials;

    /// <summary>
    /// How far the scope's other definitions have used the instruments and days in <paramref name="use"/>.
    /// Null when no other definition has a count at all.
    /// </summary>
    public async Task<StrategyBuilderWindowUse?> ReadWindowUseAsync(
        string tenantId, string companyId, string definitionId, StrategyBuilderTrialUse use, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(use);
        var directory = Path.GetDirectoryName(FilePath(tenantId, companyId, definitionId))!;
        if (!Directory.Exists(directory))
            return null;

        int definitions = 0, withoutWindow = 0, unreadable = 0;
        long variants = 0, variantsWithoutWindow = 0;
        foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            var id = Path.GetFileNameWithoutExtension(path);
            if (string.Equals(id, definitionId, StringComparison.Ordinal))
                continue;

            // Counts are replaced atomically, so a read beside a write sees one whole version.
            var (file, readable) = await LoadAsync(path, id, ct).ConfigureAwait(false);
            if (!readable)
            {
                unreadable++;
                continue;
            }

            if (file is null)
                continue;
            var uses = file.Uses ?? [];
            var overlapping = uses.Where(other => Overlaps(other, use)).Sum(static other => (long)other.Variants);
            if (overlapping > 0)
                definitions++;
            variants += overlapping;
            var unknown = (long)file.Trials.Count + file.Unremembered - uses.Sum(static other => (long)other.Variants);
            if (unknown > 0)
            {
                withoutWindow++;
                variantsWithoutWindow += unknown;
            }
        }

        return definitions + withoutWindow + unreadable == 0
            ? null
            : new StrategyBuilderWindowUse(definitions, Cap(variants), withoutWindow, Cap(variantsWithoutWindow), unreadable);
    }

    private static int Cap(long value) => (int)Math.Min(value, int.MaxValue);

    private static bool Overlaps(StrategyBuilderTrialUse other, StrategyBuilderTrialUse use) =>
        other.From <= use.To && use.From <= other.To && other.Symbols.Intersect(use.Symbols, StringComparer.OrdinalIgnoreCase).Any();

    private static IReadOnlyList<StrategyBuilderTrialUse>? AddUse(
        IReadOnlyList<StrategyBuilderTrialUse>? existing, StrategyBuilderTrialUse? use, int added)
    {
        if (use is null)
            return existing;

        var uses = existing?.ToList() ?? [];
        var index = uses.FindIndex(other => other.From == use.From && other.To == use.To && other.Symbols.SequenceEqual(use.Symbols, StringComparer.Ordinal));
        if (index < 0)
            uses.Add(use with { Variants = added });
        else
            uses[index] = uses[index] with { Variants = Cap((long)uses[index].Variants + added) };
        return uses;
    }
}
