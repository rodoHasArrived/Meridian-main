using System.Text.Json.Serialization;

namespace Meridian.Contracts.SecurityMaster;

/// <summary>All entries share the same retained event cutoff and identifier validity instant.</summary>
public sealed record RecordedIdentifierBatchRequest(
    [property: JsonRequired] DateTimeOffset RecordedAsOfUtc,
    IReadOnlyList<RecordedIdentifierLookup> Identifiers,
    DateTimeOffset? EffectiveAsOfUtc = null);

public sealed record RecordedIdentifierLookup(
    [property: JsonRequired] SecurityIdentifierKind IdentifierKind, string IdentifierValue, string? Provider = null);

[JsonConverter(typeof(JsonStringEnumConverter<RecordedIdentifierStatus>))]
public enum RecordedIdentifierStatus { NoMatch, Unique, Ambiguous }

public sealed record RecordedIdentifierCandidate(Guid SecurityId, long StreamVersion);

/// <summary>
/// One result per requested row, in request order. Only a unique owner supplies detail from
/// the highest stream version eligible at the recorded cutoff. The effective instant filters
/// identifier claims. Use the valid-time terms reader to establish contractual economics.
/// </summary>
public sealed record RecordedIdentifierResult(RecordedIdentifierLookup Lookup, RecordedIdentifierStatus Status,
    IReadOnlyList<RecordedIdentifierCandidate> Candidates, SecurityDetailDto? Security);

public sealed record RecordedIdentifierBatch(DateTimeOffset RecordedAsOfUtc, DateTimeOffset EffectiveAsOfUtc,
    IReadOnlyList<RecordedIdentifierResult> Results);

/// <summary>
/// Reads one consistent snapshot of retained rows available today. Stored timestamps decide
/// eligibility. A delayed commit can change a later read at the same cutoff. This does not
/// reconstruct historical transaction visibility or alias corrections before migration 038.
/// </summary>
public interface IRecordedIdentifierBatchReader
{
    const int MaxBatchSize = 128;

    Task<RecordedIdentifierBatch> ResolveRecordedIdentifiersAsync(RecordedIdentifierBatchRequest request,
        CancellationToken ct = default);
}
