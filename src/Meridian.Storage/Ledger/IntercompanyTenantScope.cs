namespace Meridian.Storage.Ledger;

/// <summary>
/// The single tenant-scope guard for intercompany settings stores and services. Every intercompany
/// record is owned by exactly one tenant, so a blank scope or the cross-tenant <c>all</c> scope is
/// refused, and the accepted scope is normalized to its trimmed lower-case form used as the
/// persisted tenant key.
/// </summary>
public static class IntercompanyTenantScope
{
    /// <summary>
    /// Returns the normalized tenant key, or throws <see cref="UnauthorizedAccessException"/> when the
    /// caller is not scoped to a single tenant.
    /// </summary>
    public static string RequireSingle(string tenantId) =>
        string.IsNullOrWhiteSpace(tenantId) || tenantId.Trim().Equals("all", StringComparison.OrdinalIgnoreCase)
            ? throw new UnauthorizedAccessException("A single tenant scope is required.")
            : tenantId.Trim().ToLowerInvariant();
}
