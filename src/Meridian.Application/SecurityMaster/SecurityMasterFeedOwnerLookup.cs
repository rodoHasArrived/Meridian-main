using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;

namespace Meridian.Application.SecurityMaster;

/// <summary>What the mastered records already say about one provider-feed row.</summary>
/// <param name="OwnerId">The one active security that holds the row's identity, or null.</param>
/// <param name="Conflict">Why the row's owner is not certain, or null.</param>
internal sealed record SecurityMasterFeedOwner(Guid? OwnerId, string? Conflict)
{
    public static SecurityMasterFeedOwner None { get; } = new(null, null);
}

/// <summary>
/// Tells a feed row that was loaded before from a new one, before a create is attempted. A rerun gives
/// each row a fresh security id, so the stream check cannot recognise it, and the database would report
/// only a uniqueness failure.
/// <para>Only identifiers in force now count, so a ticker an old security has released stays free. An
/// owner that currently holds a different value for a security-level identifier the row carries (a FIGI)
/// is reported as a conflict: that is ticker reuse to review, not a rerun.</para>
/// </summary>
internal static class SecurityMasterFeedOwnerLookup
{
    public static async Task<SecurityMasterFeedOwner> FindAsync(
        ISecurityMasterStore store, CreateSecurityRequest request, DateTimeOffset asOf, CancellationToken ct)
    {
        var identifiers = request.Identifiers
            .Where(static identifier => !string.IsNullOrWhiteSpace(identifier.Value)
                && !SecurityIdentifierNormalizer.IsExcludedFromAmbiguityPairing(identifier.Kind))
            .ToArray();
        var owners = new HashSet<Guid>();
        foreach (var identifier in identifiers)
        {
            var claims = await store
                .FindIdentityClaimsAsync(identifier.Kind, identifier.Value, identifier.Provider, asOf, ignoreValidityWindow: false, ct)
                .ConfigureAwait(false);
            owners.UnionWith(claims.Where(static claim => claim.IsActive).Select(static claim => claim.SecurityId));
        }

        if (owners.Count == 0)
            return SecurityMasterFeedOwner.None;
        if (owners.Count > 1)
            return new(null, $"its identifiers belong to {owners.Count} securities ({string.Join(", ", owners.Order())}); resolve the duplicate first");

        var ownerId = owners.Single();
        var owner = await store.GetProjectionAsync(ownerId, ct).ConfigureAwait(false);
        if (owner is null)
            return new(null, $"security '{ownerId:D}' holds its identifier but could not be read");

        var held = owner.Identifiers.Where(identifier => identifier.ValidFrom <= asOf && (identifier.ValidTo is null || identifier.ValidTo > asOf)).ToArray();
        var contradicted = ContradictedIdentifier(identifiers, held);
        return contradicted is null
            ? new(ownerId, null)
            : new(null, $"security '{ownerId:D}' holds the ticker with a different {contradicted.Kind}; review ticker reuse");
    }
    /// <summary>
    /// The security-level identifier (FIGI, ISIN, CUSIP or SEDOL) of <paramref name="offered"/> that
    /// <paramref name="held"/> carries with only other values, or null. It means the two are different
    /// securities even though they share a ticker.
    /// </summary>
    internal static SecurityIdentifierDto? ContradictedIdentifier(
        IEnumerable<SecurityIdentifierDto> offered, IReadOnlyCollection<SecurityIdentifierDto> held)
        => offered.FirstOrDefault(identifier => identifier.Kind is SecurityIdentifierKind.Figi
                or SecurityIdentifierKind.Isin or SecurityIdentifierKind.Cusip or SecurityIdentifierKind.Sedol
            && held.Any(existing => existing.Kind == identifier.Kind)
            && !held.Any(existing => existing.Kind == identifier.Kind
                && SecurityIdentifierNormalizer.NormalizeValue(existing.Kind, existing.Value)
                    == SecurityIdentifierNormalizer.NormalizeValue(identifier.Kind, identifier.Value)));
}
