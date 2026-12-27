namespace Meridian.Contracts.SecurityMaster;

/// <summary>
/// Reads security identity and status without requiring the full Security Master query surface.
/// </summary>
public interface ISecurityIdentityQueryService
{
    /// <summary>
    /// Distinct securities claiming a ticker at any instant in the inclusive UTC range,
    /// using current knowledge of half-open identifier and enabled alias windows across feeds.
    /// Includes inactive owners until they ended, and counts merged duplicates once
    /// (<see cref="SecurityIdentityClaims.InWindow"/>). Null means this reader supports only point lookups.
    /// </summary>
    Task<IReadOnlyList<SecurityIdentityClaim>?> FindTickerOwnersAsync(
        string ticker, DateTimeOffset from, DateTimeOffset through, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<SecurityIdentityClaim>?>(null);

    /// <summary>
    /// Every recorded window in which any security carried the identifier, for reading with
    /// <see cref="SecurityIdentityClaims"/>. Null means this reader cannot list them.
    /// </summary>
    Task<IReadOnlyList<SecurityIdentityClaimWindow>?> FindClaimWindowsAsync(
        SecurityIdentifierKind kind, string value, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<SecurityIdentityClaimWindow>?>(null);

    /// <summary>
    /// Resolves identifiers and aliases using current knowledge of their valid-time windows.
    /// An explicit <paramref name="asOfUtc"/> selects terms by stored event-timestamp eligibility, but
    /// identity resolution can use later corrections and the legacy stable-identity fallback.
    /// This compatibility API does not establish what identifier the system knew at that time.
    /// </summary>
    Task<SecurityDetailDto?> GetByIdentifierAsync(SecurityIdentifierKind identifierKind, string identifierValue, string? provider, CancellationToken ct = default, DateTimeOffset? asOfUtc = null);
}
