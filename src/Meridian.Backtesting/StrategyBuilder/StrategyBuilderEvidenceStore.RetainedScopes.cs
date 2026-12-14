namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>
/// The stored market data one retained Strategy Builder research record read: the definition's
/// instruments over its assumptions' dates.
/// </summary>
/// <param name="Symbols">Instrument symbols as stored in market data; null when the record does not
/// name them all, so it may have read any stored symbol.</param>
public sealed record StrategyBuilderRetainedEvidenceScope(
    string EvidenceId,
    string DefinitionId,
    StrategyBuilderEvidenceKind Kind,
    DateTimeOffset RecordedAt,
    IReadOnlyList<string>? Symbols,
    DateOnly From,
    DateOnly To);

/// <summary>Every retained research record's data scope, and how many records could not be vouched for.</summary>
public sealed record StrategyBuilderRetainedEvidenceScan(
    IReadOnlyList<StrategyBuilderRetainedEvidenceScope> Records,
    int Unreadable);

public sealed partial class StrategyBuilderEvidenceStore
{
    /// <summary>
    /// Reads the data scope of every retained research record across every tenant and company,
    /// including those of deleted definitions. Read-only.
    /// </summary>
    /// <remarks>
    /// A record that fails to parse or its integrity check, or whose file name does not match its id,
    /// is counted as unreadable rather than skipped: its data scope is unknown, not empty. Errors
    /// enumerating the folders propagate so callers can report the scan as unavailable.
    /// </remarks>
    public async Task<StrategyBuilderRetainedEvidenceScan> ScanRetainedScopesAsync(CancellationToken ct = default)
    {
        var records = new List<StrategyBuilderRetainedEvidenceScope>();
        var unreadable = 0;
        if (!Directory.Exists(_root))
            return new StrategyBuilderRetainedEvidenceScan(records, unreadable);

        var options = new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var scopeDirectory in Directory.EnumerateDirectories(_root, "*", options).Order(StringComparer.Ordinal))
        {
            foreach (var definitionDirectory in Directory.EnumerateDirectories(scopeDirectory, "*", options).Order(StringComparer.Ordinal))
            {
                var definitionId = Path.GetFileName(definitionDirectory);
                foreach (var file in Directory.EnumerateFiles(definitionDirectory, $"{EvidencePrefix}*.json", options).Order(StringComparer.Ordinal))
                {
                    ct.ThrowIfCancellationRequested();
                    var record = StrategyDefinitionStore.IsValidId(definitionId)
                        ? await ReadFileAsync(file, StrategyBuilderJsonContext.Default.StrategyBuilderEvidenceRecord, ct).ConfigureAwait(false)
                        : null;
                    if (record is null || !IsIntact(record, definitionId) ||
                        !string.Equals(Path.GetFileName(file), $"{EvidencePrefix}{record.EvidenceId}.json", StringComparison.Ordinal))
                    {
                        unreadable++;
                        continue;
                    }

                    records.Add(new StrategyBuilderRetainedEvidenceScope(
                        record.EvidenceId,
                        definitionId,
                        record.Kind,
                        record.RecordedAt,
                        SymbolsOf(record),
                        record.Assumptions.From,
                        record.Assumptions.To));
                }
            }
        }

        return new StrategyBuilderRetainedEvidenceScan(records, unreadable);
    }

    private static IReadOnlyList<string>? SymbolsOf(StrategyBuilderEvidenceRecord record)
    {
        var instruments = record.Definition?.Instruments;
        if (instruments is not { Count: > 0 } || instruments.Any(static instrument => string.IsNullOrWhiteSpace(instrument?.Symbol)))
            return null;

        return instruments
            .Select(static instrument => instrument.Symbol.Trim().ToUpperInvariant())
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }
}
