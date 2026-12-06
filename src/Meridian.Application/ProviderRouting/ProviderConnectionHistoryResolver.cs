using Meridian.Contracts.Operations;
using Meridian.Core.Config;

namespace Meridian.Application.ProviderRouting;

/// <summary>A provider connection as it was recorded, whether it is still active or retired.</summary>
public sealed record ProviderConnectionHistoryEntry(
    string ConnectionId,
    string ProviderFamilyId,
    string TenantId,
    string? ExternalAccountId,
    string? CredentialEnvironment,
    bool Retired,
    DateTimeOffset? RetiredAt);

/// <summary>
/// Resolves the opaque connection label stored on a provenance receipt back to the connection it
/// named, including connections retired since the receipt was written.
/// </summary>
public static class ProviderConnectionHistoryResolver
{
    /// <summary>
    /// Returns the connection whose receipt label matches <paramref name="receiptConnectionId"/> for
    /// <paramref name="providerId"/>, or <see langword="null"/> when no retained connection produces
    /// that label. Only tenant-owned connections can match, because only they are labelled.
    /// </summary>
    public static ProviderConnectionHistoryEntry? Resolve(ProviderConnectionsConfig? section, string providerId, string receiptConnectionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        if (section is null || string.IsNullOrWhiteSpace(receiptConnectionId))
            return null;

        // Active connections win: a retired identity is never reused, so at most one of each matches.
        var candidates = (section.Connections ?? []).Concat(section.RetiredConnections ?? []);
        foreach (var connection in candidates)
        {
            if (string.IsNullOrWhiteSpace(connection.TenantId) ||
                ProviderProvenanceLabels.ConnectionId(providerId, connection.TenantId, connection.ConnectionId) != receiptConnectionId)
                continue;
            return new ProviderConnectionHistoryEntry(connection.ConnectionId, connection.ProviderFamilyId, connection.TenantId,
                connection.ExternalAccountId, connection.CredentialEnvironment, connection.IsRetired, connection.RetiredAt);
        }
        return null;
    }
}
