using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;

namespace Meridian.Application.SecurityMaster;

/// <summary>
/// Which mastered securities own an identifier a new row or proposal states. The import plan and governed
/// creation both ask here, so the plan cannot send a row to a security the creation would not name.
/// </summary>
internal static class SecurityIdentifierOwnership
{
    /// <summary>
    /// The securities that own <paramref name="identifier"/>. Tickers and provider symbols are reassigned
    /// over time, so only an active security that holds one now owns it; every other kind keeps its owner
    /// after its window ends and after the security matures.
    /// </summary>
    public static async Task<IReadOnlyList<SecurityIdentityClaim>> FindOwnersAsync(
        ISecurityMasterStore store, SecurityIdentifierDto identifier, DateTimeOffset asOf, CancellationToken ct)
    {
        var reassigned = SecurityIdentifierNormalizer.IsReassigned(identifier.Kind);
        var claims = await store
            .FindIdentityClaimsAsync(identifier.Kind, identifier.Value, identifier.Provider, asOf, ignoreValidityWindow: !reassigned, ct)
            .ConfigureAwait(false) ?? [];
        return reassigned ? claims.Where(static claim => claim.IsActive).ToArray() : claims;
    }

    /// <summary>
    /// The security that no longer trades under <paramref name="primary"/> but still records it as its
    /// primary identifier, or null. A primary identifier is unique across the master, so a second security
    /// cannot be created with it until the old one is given another primary. A former holder that cannot be
    /// read is returned without its record, because it may be that security.
    /// </summary>
    public static async Task<FormerHolder?> FindFormerPrimaryHolderAsync(
        ISecurityMasterStore store, SecurityIdentifierDto? primary, DateTimeOffset asOf, CancellationToken ct)
    {
        if (primary is null || string.IsNullOrWhiteSpace(primary.Value) || !SecurityIdentifierNormalizer.IsReassigned(primary.Kind))
            return null;

        var normalized = SecurityIdentifierNormalizer.NormalizeValue(primary.Kind, primary.Value);
        var claims = await store
            .FindIdentityClaimsAsync(primary.Kind, primary.Value, primary.Provider, asOf, ignoreValidityWindow: true, ct)
            .ConfigureAwait(false) ?? [];
        foreach (var claim in claims)
        {
            var holder = await store.GetProjectionAsync(claim.SecurityId, ct).ConfigureAwait(false);
            if (holder is null
                || (string.Equals(holder.PrimaryIdentifierKind, primary.Kind.ToString(), StringComparison.OrdinalIgnoreCase)
                    && SecurityIdentifierNormalizer.NormalizeValue(primary.Kind, holder.PrimaryIdentifierValue) == normalized))
            {
                return new(claim.SecurityId, holder);
            }
        }

        return null;
    }

    /// <summary>The security that once traded under an identifier; <paramref name="Record"/> is null when it cannot be read.</summary>
    public sealed record FormerHolder(Guid SecurityId, SecurityProjectionRecord? Record)
    {
        /// <summary>What an operator is told when the holder stands in the way of a new security.</summary>
        public string Describe(SecurityIdentifierDto primary) => Record is null
            ? $"Security '{SecurityId:D}' once held {primary.Kind} '{primary.Value}' but could not be read, so nothing was created. Inspect it and try again."
            : $"Security '{SecurityId:D}' ({Record.DisplayName}) no longer trades as {primary.Kind} '{primary.Value}' but still records it as its primary identifier, "
              + "and two securities cannot share one. Give the new security another primary identifier such as its ISIN, or change the old security's primary first.";
    }
}
