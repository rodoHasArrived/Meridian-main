using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Domain.Reconciliation;

namespace Meridian.DataIntegration.Reconciliation;

/// <summary>Combines the upstream connector mapping and retained statement parser revision.</summary>
public static class StatementExecutedMappingEvidence
{
    internal const string CanonicalCsvParserRevision = "canonical-csv-parser-v1";

    /// <summary>The proof retained after rendering a connector result through the canonical CSV parser.</summary>
    public static string ForCanonicalSource(string mappingProfileId, string upstreamFingerprint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mappingProfileId);
        if (!Sha256Digest.IsWellFormed(upstreamFingerprint))
            throw new InvalidDataException("Executed statement mapping evidence must be a SHA-256 digest.");
        return Compute(CanonicalCsvParserRevision, mappingProfileId, upstreamFingerprint);
    }

    internal static string? Capture(BrokerStatementImportRequest request, string parserRevision)
    {
        if (request.ExecutedMappingFingerprint is { } proof && !Sha256Digest.IsWellFormed(proof))
            throw new InvalidDataException("Executed statement mapping evidence must be a SHA-256 digest.");
        if (!string.IsNullOrWhiteSpace(request.CanonicalSourcePath) && request.ExecutedMappingFingerprint is null)
            return null;
        return Compute(parserRevision, request.MappingProfileId, request.ExecutedMappingFingerprint);
    }

    private static string Compute(string parserRevision, string mappingProfileId, string? upstream) =>
        Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new
        {
            ParserRevision = parserRevision,
            MappingProfileId = mappingProfileId,
            Upstream = upstream?.ToLowerInvariant()
        }));
}
