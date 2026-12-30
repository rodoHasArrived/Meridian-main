namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>One retained backtest that read terms from a given security version.</summary>
public sealed record StrategyRevisionUse(string DefinitionId, string EvidenceId, DateTimeOffset RecordedAt);

/// <param name="Complete">False when the scan stopped at its limit or met a record it could not verify.</param>
/// <param name="Unrecorded">Verified research that recorded no security versions, so its use of this one is unknown.</param>
public sealed record StrategyRevisionUseSearch(IReadOnlyList<StrategyRevisionUse> Matches, bool Complete, int Unrecorded = 0);

public sealed partial class StrategyBuilderEvidenceStore
{
    /// <summary>
    /// Finds the caller's retained backtests that read terms from one security version. Read-only, and
    /// bounded like the term-lineage scan. Research that recorded no term inputs is counted, not matched.
    /// </summary>
    public async Task<StrategyRevisionUseSearch> FindRevisionUsesAsync(string tenantId, string companyId,
        Guid securityId, long streamVersion, int maxScanned, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(companyId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxScanned);
        var root = Path.Combine(_root, StrategyDefinitionStore.ScopeKey(tenantId, companyId));
        if (!Directory.Exists(root))
            return new([], Complete: true);
        var options = new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint };
        var files = Directory.EnumerateDirectories(root, "*", options)
            .Where(static directory => StrategyDefinitionStore.IsValidId(Path.GetFileName(directory)))
            .Order(StringComparer.Ordinal)
            .SelectMany(directory => Directory.EnumerateFiles(directory, $"{EvidencePrefix}*.json", options).Order(StringComparer.Ordinal))
            .Take(maxScanned + 1).ToArray();
        var matches = new List<StrategyRevisionUse>();
        var complete = files.Length <= maxScanned;
        var unrecorded = 0;
        foreach (var file in files.Take(maxScanned))
        {
            ct.ThrowIfCancellationRequested();
            var definitionId = Path.GetFileName(Path.GetDirectoryName(file)!);
            var record = await ReadFileAsync(file, StrategyBuilderJsonContext.Default.StrategyBuilderEvidenceRecord, ct).ConfigureAwait(false);
            if (record is null || !IsIntact(record, definitionId))
                complete = false;
            else if (record.Kind != StrategyBuilderEvidenceKind.Backtest || record.Backtest?.SecurityTermInputs is not { } inputs)
                unrecorded++;
            else if (inputs.Any(input => input.SecurityId == securityId && input.StreamVersion == streamVersion))
                matches.Add(new(definitionId, record.EvidenceId, record.RecordedAt));
        }

        return new(matches, complete, unrecorded);
    }
}
