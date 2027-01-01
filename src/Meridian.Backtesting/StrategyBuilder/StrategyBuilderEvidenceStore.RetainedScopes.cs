using System.Text.Json;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>
/// The stored market data one retained Strategy Builder research record read: the definition's
/// instruments over its assumptions' dates.
/// </summary>
/// <param name="Symbols">Instrument symbols as stored in market data; null when the record does not
/// name them all, so it may have read any stored symbol.</param>
/// <param name="From">First day whose prices were read, including any warm-up before the studied window.</param>
public sealed record StrategyBuilderRetainedEvidenceScope(
    string EvidenceId,
    string DefinitionId,
    StrategyBuilderEvidenceKind Kind,
    DateTimeOffset RecordedAt,
    IReadOnlyList<string>? Symbols,
    DateOnly From,
    DateOnly To)
{
    public string? WorkingSetId { get; init; }
    public string? DatasetIdentity { get; init; }
}

/// <summary>Every retained research record's data scope, and how many records could not be vouched for.</summary>
public sealed record StrategyBuilderRetainedEvidenceScan(
    IReadOnlyList<StrategyBuilderRetainedEvidenceScope> Records,
    int Unreadable)
{
    /// <summary>Why these records alone cannot establish the full set of dependencies.</summary>
    public string? CoverageProblem { get; init; }
}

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
        ct.ThrowIfCancellationRequested();
        var records = new List<StrategyBuilderRetainedEvidenceScope>();
        var members = new HashSet<string>(StringComparer.Ordinal);
        var unreadable = 0;
        var reading = EntryExists(Path.GetDirectoryName(MembershipDirectory)!, directory: true) &&
            EntryExists(MembershipDirectory, directory: true) && HasReaders();
        foreach (var file in EvidencePaths(ct))
        {
            var definitionId = Path.GetFileName(Path.GetDirectoryName(file)!)!;
            var json = await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false);
            members.Add(Membership(file, json));
            try
            {
                var preamble = System.Text.Encoding.UTF8.Preamble;
                var offset = json.AsSpan().StartsWith(preamble) ? preamble.Length : 0;
                var record = StrategyDefinitionStore.IsValidId(definitionId)
                    ? JsonSerializer.Deserialize(json.AsSpan(offset), StrategyBuilderJsonContext.Default.StrategyBuilderEvidenceRecord)
                    : null;
                if (record is null || !IsIntact(record, definitionId) ||
                    record.Assumptions.From > record.Assumptions.To ||
                    !string.Equals(Path.GetFileName(file), $"{EvidencePrefix}{record.EvidenceId}.json", StringComparison.Ordinal))
                {
                    unreadable++;
                    continue;
                }

                records.Add(new StrategyBuilderRetainedEvidenceScope(
                    record.EvidenceId, definitionId, record.Kind, record.RecordedAt, SymbolsOf(record),
                    EarliestDayRead(record), record.Assumptions.To)
                {
                    WorkingSetId = string.IsNullOrWhiteSpace(record.Assumptions.WorkingSetId)
                        ? null : record.Assumptions.WorkingSetId.Trim(),
                    DatasetIdentity = record.Kind switch
                    {
                        StrategyBuilderEvidenceKind.Backtest => record.Backtest?.DatasetIdentity,
                        StrategyBuilderEvidenceKind.WalkForward => record.WalkForward?.Diagnostics?.DatasetIdentity,
                        StrategyBuilderEvidenceKind.SourceAgreement => record.SourceAgreement?.DatasetIdentity,
                        _ => null
                    }
                });
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or NotSupportedException)
            {
                unreadable++;
            }
        }

        var matches = await MembershipMatchesAsync(members, ct).ConfigureAwait(false);
        return new StrategyBuilderRetainedEvidenceScan(records, unreadable)
        {
            CoverageProblem = !matches
                ? "Retained Strategy Builder evidence differs from its membership index. Verify the original records and index together."
                : reading ? "Strategy Builder is reading market data for research that has not yet been recorded." : null
        };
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

    /// <summary>
    /// The first day whose stored prices the research read. A run may replay earlier history to its rules
    /// before the window opens, and a recorded walk-forward study always replays one training period more
    /// (the default of <see cref="StrategyBuilderWalkForwardRequest.EffectiveWarmupDays"/>).
    /// </summary>
    private static DateOnly EarliestDayRead(StrategyBuilderEvidenceRecord record)
    {
        var start = record.Assumptions.WarmupFrom is { } warmup && warmup < record.Assumptions.From ? warmup : record.Assumptions.From;
        var replayed = Math.Clamp(record.WalkForward?.TrainingDays ?? 0, 0, start.DayNumber);
        return start.AddDays(-replayed);
    }
}
