using Meridian.Contracts.Workstation;
using Meridian.Strategies.Services;

namespace Meridian.Ui.Shared.Endpoints;

public static partial class WorkstationEndpoints
{
    /// <summary>
    /// Groups authorized cross-strategy exposure by one classification revision. Every contribution
    /// is valued exactly as <see cref="BuildExposureReport"/> values it, so the grouped totals equal
    /// the ungrouped report; a classification only partitions, never revalues.
    /// </summary>
    internal static ClassifiedExposureReportDto BuildClassifiedExposureReport(
        IReadOnlyList<AggregatedPosition> positions,
        AnalyticalClassificationSchemeDto scheme,
        AnalyticalClassificationRevisionDto revision,
        DateTimeOffset asOf)
    {
        ArgumentNullException.ThrowIfNull(positions);
        ArgumentNullException.ThrowIfNull(scheme);
        ArgumentNullException.ThrowIfNull(revision);

        var bucketBySymbol = revision.Assignments.ToDictionary(
            static assignment => assignment.Symbol, static assignment => assignment.Bucket, StringComparer.OrdinalIgnoreCase);
        var totals = new Dictionary<string, (decimal Long, decimal Short, SortedSet<string> Symbols)>(StringComparer.Ordinal);
        foreach (var bucket in revision.Buckets.Append(AnalyticalClassificationStore.UnclassifiedBucket))
            totals[bucket] = (0m, 0m, new SortedSet<string>(StringComparer.Ordinal));

        var heldSymbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var position in positions)
        {
            if (position.Contributions.Count == 0)
                continue;
            heldSymbols.Add(position.Symbol);
            var bucket = bucketBySymbol.TryGetValue(position.Symbol, out var assigned) && totals.ContainsKey(assigned)
                ? assigned
                : AnalyticalClassificationStore.UnclassifiedBucket;
            var (longExposure, shortExposure, symbols) = totals[bucket];
            foreach (var contribution in position.Contributions)
            {
                var value = ContributionGross(contribution);
                if (contribution.Quantity >= 0m)
                    longExposure += value;
                else
                    shortExposure += value;
            }

            symbols.Add(position.Symbol.ToUpperInvariant());
            totals[bucket] = (longExposure, shortExposure, symbols);
        }

        var gross = totals.Values.Sum(static entry => entry.Long + entry.Short);
        var net = totals.Values.Sum(static entry => entry.Long - entry.Short);
        var buckets = totals
            .Select(pair => new ClassifiedExposureBucketDto(
                pair.Key,
                pair.Key == AnalyticalClassificationStore.UnclassifiedBucket,
                pair.Value.Long,
                pair.Value.Short,
                pair.Value.Long + pair.Value.Short,
                pair.Value.Long - pair.Value.Short,
                gross == 0m ? 0m : decimal.Round((pair.Value.Long + pair.Value.Short) / gross, 6, MidpointRounding.ToEven),
                pair.Value.Symbols.ToArray()))
            .ToArray();

        return new ClassifiedExposureReportDto(
            scheme.SchemeId,
            revision.Name,
            scheme.Scope,
            revision.Revision,
            asOf,
            gross,
            net,
            buckets,
            revision.Assignments
                .Where(assignment => !heldSymbols.Contains(assignment.Symbol))
                .Select(static assignment => assignment.Symbol)
                .ToArray(),
            AnalyticalClassificationStore.Basis);
    }

    /// <summary>
    /// Compares the current revision with proposed content over the same authorized positions.
    /// Nothing is saved; consequences the evidence cannot establish are listed, not guessed.
    /// </summary>
    internal static ClassificationChangePreviewDto BuildClassificationChangePreview(
        IReadOnlyList<AggregatedPosition> positions,
        AnalyticalClassificationSchemeDto scheme,
        AnalyticalClassificationContent proposed,
        int expectedRevision,
        DateTimeOffset asOf)
    {
        var current = scheme.Current;
        var proposedRevision = current with
        {
            Revision = current.Revision + 1,
            Name = proposed.Name,
            Description = proposed.Description,
            Buckets = proposed.Buckets,
            Assignments = proposed.Assignments,
            Change = "Proposed"
        };
        var before = BuildClassifiedExposureReport(positions, scheme, current, asOf);
        var after = BuildClassifiedExposureReport(positions, scheme, proposedRevision, asOf);

        var beforeBucket = BucketBySymbol(before);
        var afterBucket = BucketBySymbol(after);
        var grossBySymbol = SymbolGrossExposure(positions)
            .GroupBy(static entry => entry.Symbol.ToUpperInvariant(), StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.Sum(static entry => entry.Gross), StringComparer.Ordinal);
        var moves = beforeBucket
            .Where(pair => afterBucket.TryGetValue(pair.Key, out var next) && !string.Equals(next, pair.Value, StringComparison.Ordinal))
            .OrderBy(static pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new ClassificationSymbolMoveDto(
                pair.Key, pair.Value, afterBucket[pair.Key], grossBySymbol.GetValueOrDefault(pair.Key)))
            .ToArray();

        var unresolved = new List<string>
        {
            "Covers only the positions you can read now. Positions opened later are grouped when they appear."
        };
        if (scheme.Scope == AnalyticalClassificationScopes.Shared)
            unresolved.Add("Everyone who reads this shared classification sees the new grouping over their own account scope, which this preview cannot show.");
        if (after.AssignedSymbolsNotHeld.Count > 0)
            unresolved.Add($"{after.AssignedSymbolsNotHeld.Count} assigned symbol(s) have no exposure you can read, so their effect cannot be shown.");

        return new ClassificationChangePreviewDto(
            scheme.SchemeId,
            current.Revision,
            expectedRevision != current.Revision,
            before,
            after,
            moves,
            unresolved);
    }

    private static Dictionary<string, string> BucketBySymbol(ClassifiedExposureReportDto report) =>
        report.Buckets
            .SelectMany(static bucket => bucket.Symbols.Select(symbol => (symbol, bucket.Bucket)))
            .ToDictionary(static entry => entry.symbol, static entry => entry.Bucket, StringComparer.Ordinal);
}
