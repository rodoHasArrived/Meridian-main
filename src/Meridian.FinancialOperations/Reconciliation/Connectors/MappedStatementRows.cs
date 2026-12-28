using Meridian.Contracts.Integrity;

namespace Meridian.FinancialOperations.Reconciliation.Connectors;

/// <summary>
/// One mapping execution over physical CSV columns or flattened OFX tags. The parser
/// owns syntax, row identity and exclusions. Only the import workflow can commit.
/// </summary>
internal sealed class MappedStatementRows(
    string connectorId,
    StatementSourceDocument document,
    StatementMappingProfileDocument profile,
    IReadOnlyList<string> columns,
    string delimiter,
    StatementIngressLimits limits,
    List<StatementParseIssue> issues)
{
    private readonly IReadOnlyDictionary<string, string> _activityCodes = StatementRecordMapper.BuildActivityCodeMap(profile);
    private readonly HashSet<string> _unknownCodes = new(StringComparer.OrdinalIgnoreCase);
    private readonly StatementFormatFingerprint _fingerprint = new(
        Sha256Digest.Compute(document.Content.Span),
        columns.Select(static column => column.Trim().ToLowerInvariant()).ToArray(),
        delimiter);

    public IReadOnlyList<StatementColumnMapping> Mappings { get; } = StatementColumnConfidenceScorer.MapColumns(columns, profile);

    /// <summary>Use the live catalog exactly once before decoding. Keep that revision for the full parse.</summary>
    public static async Task<(string ProfileId, StatementMappingProfileDocument? Profile)> ResolveProfileAsync(
        StatementSourceDocument document, StatementConnectorDescriptor descriptor,
        string format, StatementMappingProfileCatalog catalog,
        StatementIngressLimits limits, List<StatementParseIssue> issues, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var id = string.IsNullOrWhiteSpace(document.MappingProfileId)
            ? descriptor.DefaultProfileId!
            : document.MappingProfileId.Trim();

        // Direct in-process callers have no upload gate. Enforce the cap before the
        // profile lookup and before allocating a decoded copy of the source.
        if (document.Content.Length > limits.MaxDocumentBytes)
        {
            issues.Add(limits.DocumentTooLarge(document.Content.Length));
            return (id, null);
        }

        var mapping = await catalog.FindAsync(id, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (mapping is null)
        {
            issues.Add(StatementParseIssue.Error("PROFILE_NOT_FOUND", $"Mapping profile '{id}' is not registered."));
            return (id, null);
        }

        if (!string.Equals(mapping.Format, format, StringComparison.OrdinalIgnoreCase))
        {
            issues.Add(StatementParseIssue.Error("PROFILE_FORMAT_MISMATCH",
                $"Mapping profile '{mapping.ProfileId}' targets format '{mapping.Format}', not {format.ToUpperInvariant()}."));
            return (id, null);
        }

        return (id, mapping);
    }

    public StatementCanonicalRecord? Map(
        IReadOnlyDictionary<StatementCanonicalField, string> values,
        int rowNumber,
        bool requireInvariantNumbers = false,
        bool retainedReplay = false) =>
        StatementRecordMapper.MapRecord(values, profile, _activityCodes, rowNumber, issues, _unknownCodes, requireInvariantNumbers, retainedReplay);

    // Count what the parser retains, including duplicate evidence, rather than
    // charging each rejected input as a canonical record. Diagnostics have a separate bound.
    public bool CanRetain(int retainedRows)
    {
        if (retainedRows < limits.MaxRecords)
            return true;
        issues.Add(limits.TooManyRecords());
        return false;
    }

    public bool WithinDiagnosticLimit()
    {
        if (issues.Count <= limits.MaxDiagnostics)
            return true;
        issues.Add(limits.TooManyDiagnostics());
        return false;
    }

    public StatementParseResult Complete(IReadOnlyList<StatementCanonicalRecord> records) =>
        new(connectorId, profile.ProfileId, columns, Mappings, records, issues, _fingerprint)
        {
            ExecutedMappingFingerprint = StatementMappingExecutionEvidence.ForProfile(connectorId, profile)
        };
}
