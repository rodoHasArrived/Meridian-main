using Meridian.Contracts.SecurityMaster;

namespace Meridian.Storage.SecurityMaster;

/// <summary>
/// Maintains Security Master projections and exposes persisted reference data for lookup.
/// </summary>
public interface ISecurityMasterStore
{
    /// <summary>
    /// True when the indexed claim query covers identifiers, enabled aliases and legacy
    /// primaries, including exact-provider searches and requests to ignore validity windows.
    /// </summary>
    bool HasCompleteIdentityClaims => false;

    /// <summary>
    /// Distinct securities claiming a ticker at any instant in the inclusive UTC range,
    /// using current knowledge of half-open identifier and enabled alias windows across feeds.
    /// Includes inactive owners until they ended, and counts merged duplicates once
    /// (<see cref="SecurityIdentityClaims.InWindow"/>). Null means this reader supports only point lookups.
    /// </summary>
    Task<IReadOnlyList<SecurityIdentityClaim>?> FindTickerOwnersAsync(
        string ticker, DateTimeOffset from, DateTimeOffset through, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<SecurityIdentityClaim>?>(null);

    Task UpsertProjectionAsync(SecurityProjectionRecord record, CancellationToken ct = default);
    Task PersistProjectionBatchAsync(
        string projectionName,
        long lastGlobalSequence,
        IReadOnlyList<SecurityProjectionRecord> records,
        CancellationToken ct = default);
    /// <summary>
    /// Inserts or corrects an alias, returning the row as persisted. <c>created_at</c>/<c>created_by</c>
    /// are immutable recording facts: for an existing alias ID the stored values are retained, so the
    /// returned DTO can differ from <paramref name="alias"/> in those two members. Callers must surface
    /// the returned value rather than the one they passed — as-of rebuilds filter on <c>CreatedAt</c>,
    /// so a caller that echoes a freshly stamped creation time would report an identifier as newer than
    /// it is. An identical replay records nothing; a material change appends an alias revision recorded
    /// by <see cref="SecurityAliasDto.CreatedBy"/> and then updates the current row without replacing
    /// earlier revisions. Timestamp-eligible views can change when an in-flight write commits.
    /// Re-pointing an alias
    /// ID at a different security throws <see cref="SecurityAliasHistoryConflictException"/>.
    /// Returns <c>null</c> only when the store cannot read the row back.
    /// </summary>
    Task<SecurityAliasDto?> UpsertAliasAsync(SecurityAliasDto alias, CancellationToken ct = default);

    /// <summary>
    /// Returns each alias's latest retained revision whose stored recording timestamp is at or
    /// before <paramref name="recordedAsOfUtc"/>, omitting eligible retirement revisions.
    /// <c>CreatedBy</c>/<c>CreatedAt</c>
    /// carry the alias's original creation facts. Valid-time filtering is left to the caller.
    /// Pre-existing aliases whose revision history began at migration 038 are omitted for earlier
    /// cutoffs: their prior values are unavailable, and an empty result cannot certify no aliases existed.
    /// Initial recording timestamps preserve caller creation stamps; subsequent timestamps use
    /// transaction-start time with monotonic revision ordering. Neither these timestamps nor the
    /// migration availability marker prove commit visibility. A later commit can change the result
    /// for the same cutoff; this query observes rows when it executes.
    /// </summary>
    Task<IReadOnlyList<SecurityAliasDto>> GetAliasesRecordedAsOfAsync(
        Guid securityId,
        DateTimeOffset recordedAsOfUtc,
        CancellationToken ct = default);
    Task DeactivateProjectionAsync(Guid securityId, DateTimeOffset effectiveTo, long version, CancellationToken ct = default);
    Task<SecurityDetailDto?> GetDetailAsync(Guid securityId, CancellationToken ct = default);
    Task<SecurityProjectionRecord?> GetProjectionAsync(Guid securityId, CancellationToken ct = default);

    /// <summary>
    /// Compatibility read for one ranked projection. PostgreSQL prefers identifiers to aliases,
    /// then primary status, latest effective start and lowest security ID. A result does not
    /// establish uniqueness. Resolvers use <see cref="FindIdentityClaimsAsync"/> or
    /// <see cref="FindExactIdentityClaimsAsync"/> to check every eligible owner.
    /// </summary>
    Task<SecurityProjectionRecord?> GetByIdentifierAsync(SecurityIdentifierKind kind, string value, string? provider, DateTimeOffset asOfUtc, bool includeInactive, CancellationToken ct = default);

    /// <summary>
    /// Returns every security that claims <paramref name="value"/> as an identifier, alias, or legacy
    /// primary identifier of <paramref name="kind"/>. Provider participates in identity only for
    /// provider-scoped kinds (<see cref="SecurityIdentifierNormalizer.IsProviderScoped"/>); on every
    /// other kind it is provenance and is ignored. The result distinguishes a missing claim
    /// from multiple claimants. With
    /// <paramref name="ignoreValidityWindow"/> the identifier and alias validity windows are not applied.
    /// A retired security claims nothing after it ended once another is recorded with the value, and merged duplicates
    /// count once, as the survivor (<see cref="SecurityIdentityClaims"/>).
    /// </summary>
    /// <remarks>
    /// The default wraps <see cref="GetByIdentifierAsync"/> for stores that predate this member and
    /// therefore reports at most one claim; the PostgreSQL store overrides it.
    /// </remarks>
    Task<IReadOnlyList<SecurityIdentityClaim>> FindIdentityClaimsAsync(
        SecurityIdentifierKind kind,
        string value,
        string? provider,
        DateTimeOffset asOfUtc,
        bool ignoreValidityWindow = false,
        CancellationToken ct = default)
        => FindExactIdentityClaimsAsync(kind, value,
            SecurityIdentifierNormalizer.IsProviderScoped(kind) ? provider : null, asOfUtc, ignoreValidityWindow, ct);

    /// <summary>
    /// Match the supplied provider even on globally identifiable instruments. An explicit vendor
    /// lookup must not return another vendor's assertion. Complete stores include every claimant.
    /// </summary>
    async Task<IReadOnlyList<SecurityIdentityClaim>> FindExactIdentityClaimsAsync(
        SecurityIdentifierKind kind,
        string value,
        string? provider,
        DateTimeOffset asOfUtc,
        bool ignoreValidityWindow = false,
        CancellationToken ct = default)
    {
        var record = await GetByIdentifierAsync(
                kind,
                value,
                provider,
                asOfUtc,
                includeInactive: true,
                ct)
            .ConfigureAwait(false);
        return record is null
            ? []
            : [new SecurityIdentityClaim(record.SecurityId, record.Status == SecurityStatusDto.Active)];
    }

    /// <summary>
    /// Every recorded window behind <see cref="FindIdentityClaimsAsync"/>, for a caller that needs many dates
    /// or has to say from when an identifier is recorded. Null means this store cannot list them.
    /// </summary>
    Task<IReadOnlyList<SecurityIdentityClaimWindow>?> FindIdentityClaimWindowsAsync(
        SecurityIdentifierKind kind, string value, string? provider, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<SecurityIdentityClaimWindow>?>(null);

    /// <summary>
    /// Every other id of the same security after merges (<see cref="ISecurityMasterRedirectStore"/>): the
    /// survivor and whatever was merged into it, in id order. Empty when this store does not know merges.
    /// </summary>
    Task<IReadOnlyList<Guid>> FindMergedSecurityIdsAsync(Guid securityId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<Guid>>([]);

    /// <summary>
    /// Returns every distinct security that claims <paramref name="value"/> at
    /// <paramref name="asOfUtc"/> through an identifier, an enabled alias or a primary identifier,
    /// across all providers. Used for canonical resolution, which must report ambiguity rather
    /// than pick one. The default implementation can only return the provider-less first match.
    /// </summary>
    async Task<IReadOnlyList<Guid>> FindSecurityIdsByIdentifierAsync(
        SecurityIdentifierKind kind,
        string value,
        DateTimeOffset asOfUtc,
        bool includeInactive,
        CancellationToken ct = default)
    {
        var record = await GetByIdentifierAsync(kind, value, provider: null, asOfUtc, includeInactive, ct).ConfigureAwait(false);
        return record is null ? [] : [record.SecurityId];
    }
    /// <summary>
    /// Returns projections outside <paramref name="excludedSecurityIds"/> that claim at least one
    /// normalized kind/value pair in <paramref name="identifiers"/>. The caller applies validity-
    /// window overlap because each returned projection carries the complete identifier history.
    /// </summary>
    Task<IReadOnlyList<SecurityProjectionRecord>> FindIdentifierCandidatesAsync(
        IReadOnlyList<SecurityIdentifierDto> identifiers,
        IReadOnlyCollection<Guid> excludedSecurityIds,
        CancellationToken ct = default);
    /// <summary>
    /// Returns an offset page in deterministic order, using the unique security ID to break
    /// equal relevance and display-name ties. Repeated pages over unchanged projections must
    /// neither omit nor repeat a security. Separate requests do not share a database snapshot.
    /// </summary>
    Task<IReadOnlyList<SecuritySummaryDto>> SearchAsync(SecuritySearchRequest request, CancellationToken ct = default);
    Task<IReadOnlyList<SecurityProjectionRecord>> LoadAllAsync(CancellationToken ct = default);
    Task<IReadOnlyList<SecurityProjectionRecord>> LoadActiveAsync(CancellationToken ct = default);

    /// <summary>
    /// The ADR-024 decision-5 retirement-gate count: stored securities rows, active and inactive,
    /// whose asset-specific terms declare no string <c>termsFormat</c> tag. A single aggregate —
    /// never a projection load — with the same semantics as
    /// <c>SecurityTermsEnvelope.GetDeclaredFormat</c>: a non-object payload or a missing or
    /// non-string tag counts as untagged.
    /// </summary>
    Task<int> CountUntaggedAssetSpecificTermsAsync(CancellationToken ct = default);
    Task<long?> GetCheckpointAsync(string projectionName, CancellationToken ct = default);
    Task SaveCheckpointAsync(string projectionName, long lastGlobalSequence, CancellationToken ct = default);
}
