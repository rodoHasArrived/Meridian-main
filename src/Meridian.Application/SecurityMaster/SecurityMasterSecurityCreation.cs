using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;

namespace Meridian.Application.SecurityMaster;

/// <summary>
/// The governed creation proposal carried by a workbench revision (Security Master review Priority 3).
/// A revision whose <c>FieldPath</c> is <see cref="FieldPath"/> stages a security that does not exist yet:
/// its <c>FieldValue</c> is the serialized <see cref="SecurityMasterSecurityCreationPayload"/>, and
/// <see cref="ApprovedSecurityCreationHandler"/> creates the security on publish. The path is reserved: the
/// generic field-edit route refuses it, so a creation can only be staged through the proposal command,
/// which validates the terms first and requires a justification.
/// </summary>
public static class SecurityMasterSecurityCreation
{
    /// <summary>Reserved revision field path for a creation proposal.</summary>
    public const string FieldPath = "security.create";

    /// <summary>True when <paramref name="fieldPath"/> names the reserved creation path.</summary>
    public static bool IsCreationPath(string? fieldPath)
        => fieldPath is not null && string.Equals(fieldPath.Trim(), FieldPath, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="revision"/> is a creation proposal.</summary>
    public static bool IsCreationRevision(SecurityMasterRevisionRecord? revision)
        => revision is not null && IsCreationPath(revision.FieldPath);

    internal static string Serialize(SecurityMasterSecurityCreationPayload payload)
        => JsonSerializer.Serialize(payload, SecurityMasterSecurityCreationJsonContext.Default.SecurityMasterSecurityCreationPayload);

    /// <summary>One line naming the proposed security, or null when the revision is not a readable creation.</summary>
    public static string? Describe(SecurityMasterRevisionRecord revision)
    {
        if (!IsCreationRevision(revision) || TryRead(revision) is not { } security)
        {
            return null;
        }

        var name = security.CommonTerms.ValueKind == JsonValueKind.Object
            && security.CommonTerms.TryGetProperty("displayName", out var displayName)
            && displayName.ValueKind == JsonValueKind.String ? displayName.GetString() : null;
        var identifiers = string.Join(", ", (security.Identifiers ?? []).Select(static identifier => $"{identifier.Kind} {identifier.Value}"));
        var advisories = revision.ImportMember?.Advisories is { Length: > 0 } issues
            ? " · " + string.Join(" · ", issues) : string.Empty;
        return $"New {security.AssetClass}: {(string.IsNullOrWhiteSpace(name) ? "unnamed" : name)} ({identifiers}){advisories}";
    }

    /// <summary>The proposed security, or null when the recorded payload cannot be read.</summary>
    internal static CreateSecurityRequest? TryRead(SecurityMasterRevisionRecord revision)
        => revision.FieldValueRecorded ? TryRead(revision.RevisionId, revision.FieldValue) : null;

    internal static CreateSecurityRequest? TryRead(Guid revisionId, string? recorded)
    {
        try
        {
            return Parse(revisionId, recorded).Security;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// True when the two requests propose the same security with the same content, whatever security id,
    /// start dates or proposer each run gave them. A rejected proposal stands until this is false, so every
    /// stated identifier counts here, the ones that cannot name a security included: a corrected CIK is a
    /// changed row.
    /// </summary>
    internal static bool ProposesTheSame(CreateSecurityRequest earlier, CreateSecurityRequest later)
        => string.Equals(SecurityAssetClassCatalog.Canonicalize(earlier.AssetClass), SecurityAssetClassCatalog.Canonicalize(later.AssetClass), StringComparison.OrdinalIgnoreCase)
           && StatedIdentifiers(earlier).SetEquals(StatedIdentifiers(later))
           && SecurityStatedTerms.Changed(earlier, later).Count == 0
           && SecurityStatedTerms.Changed(later, earlier).Count == 0;

    // A feed stamps ValidFrom with the time it ran, so it says nothing about the row.
    private static HashSet<(SecurityIdentifierKind Kind, string Value, string Scope, bool IsPrimary, DateTimeOffset? ValidTo)> StatedIdentifiers(
        CreateSecurityRequest request)
        => (request.Identifiers ?? [])
            .Where(static identifier => !string.IsNullOrWhiteSpace(identifier.Value))
            .Select(static identifier => (identifier.Kind,
                SecurityIdentifierNormalizer.NormalizeValue(identifier.Kind, identifier.Value),
                SecurityIdentifierNormalizer.GetIdentityScope(identifier),
                identifier.IsPrimary,
                identifier.ValidTo))
            .ToHashSet();

    /// <summary>The identifiers that name one security, normalized as the proposal's own duplicate check does.</summary>
    internal static IEnumerable<(SecurityIdentifierKind Kind, string Value, string Scope)> IdentityKeys(CreateSecurityRequest request)
        => (request.Identifiers ?? [])
            .Where(static identifier => !string.IsNullOrWhiteSpace(identifier.Value)
                && !SecurityIdentifierNormalizer.IsExcludedFromAmbiguityPairing(identifier.Kind))
            .Select(static identifier => (identifier.Kind,
                SecurityIdentifierNormalizer.NormalizeValue(identifier.Kind, identifier.Value),
                SecurityIdentifierNormalizer.GetIdentityScope(identifier)))
            .Distinct();

    /// <summary>Parses a recorded payload; a missing or unreadable one is refused.</summary>
    internal static SecurityMasterSecurityCreationPayload Parse(Guid revisionId, string? recorded)
    {
        SecurityMasterSecurityCreationPayload? payload = null;
        if (!string.IsNullOrWhiteSpace(recorded))
        {
            try
            {
                payload = JsonSerializer.Deserialize(
                    recorded,
                    SecurityMasterSecurityCreationJsonContext.Default.SecurityMasterSecurityCreationPayload);
            }
            catch (JsonException)
            {
                payload = null;
            }
        }

        if (payload?.Security is null || payload.Security.SecurityId == Guid.Empty || string.IsNullOrWhiteSpace(payload.Justification))
        {
            throw new InvalidOperationException($"Revision '{revisionId:D}' does not carry a readable security creation proposal.");
        }

        // A draft staged before pence was read may still say "GBp".
        return payload with { Security = SecurityMasterService.WithStatedCurrency(payload.Security) };
    }
}

/// <summary>
/// One sequential file plan can reuse the identifier comparisons for unchanged proposals.
/// Only known nonmatches can be omitted. The store rechecks all possible matches, new rows and
/// changed versions on each call, including drafts submitted or discarded during the import.
/// </summary>
internal sealed class OpenCreationChecks
{
    private readonly record struct Key(SecurityIdentifierKind Kind, string Value, string Scope)
    {
        internal static Key From(SecurityIdentifierDto identifier) => new(identifier.Kind,
            SecurityIdentifierNormalizer.NormalizeValue(identifier.Kind, identifier.Value),
            SecurityIdentifierNormalizer.IsProviderScoped(identifier.Kind)
                ? SecurityIdentifierNormalizer.NormalizeProvider(identifier.Provider) : string.Empty);
    }

    private readonly Dictionary<Guid, (string Stamp, HashSet<Key> Keys)> _seen = [];

    internal static async Task CheckAsync(ISecurityMasterRevisionStore revisions, SecurityIdentifierDto[] identifiers,
        OpenCreationChecks? plan, CancellationToken ct)
    {
        var requested = identifiers.Select(Key.From).ToHashSet();
        if (revisions is PostgresSecurityMasterRevisionStore postgres)
        {
            var distinct = plan?._seen.Where(pair => !pair.Value.Keys.Overlaps(requested))
                .Select(pair => (pair.Key, pair.Value.Stamp)).ToArray() ?? [];
            await foreach (var (id, stamp, proposal, scoped) in postgres.ReadOpenCreationsAsync(distinct, ct).ConfigureAwait(false))
            {
                if (proposal.Identifiers is not { } proposed)
                    continue;

                Check(id, proposed, scoped);
                if (plan is not null)
                    plan._seen[id] = (stamp, proposed.Select(Key.From).ToHashSet());
            }
            return;
        }

        // A display limit on the inbox must never limit a duplicate check.
        var open = await revisions.ListByStatesAsync(
            [SecurityMasterRevisionStateDto.Draft, SecurityMasterRevisionStateDto.Submitted, SecurityMasterRevisionStateDto.Approved],
            int.MaxValue, ct).ConfigureAwait(false);
        foreach (var revision in open.Where(SecurityMasterSecurityCreation.IsCreationRevision))
            Check(revision.RevisionId, SecurityMasterSecurityCreation.TryRead(revision)?.Identifiers ?? [],
                revision.FundProfileId is not null || revision.ImportMember is not null);

        void Check(Guid revisionId, IEnumerable<SecurityIdentifierDto> staged, bool scoped)
        {
            var clash = staged.FirstOrDefault(identifier => requested.Contains(Key.From(identifier)));
            if (clash is not null)
            {
                // A global identity check must not disclose another fund's draft via the row error.
                var reference = scoped ? "an open creation revision" : $"open creation revision '{revisionId:D}'";
                throw SecurityCreationRefusedException.For(
                    SecurityCreationRefusedException.IdentifierProposed,
                    $"The {clash.Kind} matches {reference}. Review pending listings first.",
                    ["identifiers", $"identifiers.{clash.Kind}"], "Review or discard the open draft.", nameof(identifiers));
            }
        }
    }
}

/// <summary>
/// The security a creation revision governs, recorded verbatim in the revision's field value so the
/// approved terms, their justification and evidence, and the proposer are durable with the revision.
/// </summary>
public sealed record SecurityMasterSecurityCreationPayload(
    CreateSecurityRequest Security,
    string? EvidenceReference,
    string Justification,
    string ProposedBy);

[JsonSourceGenerationOptions(UseStringEnumConverter = true)]
[JsonSerializable(typeof(SecurityMasterSecurityCreationPayload))]
internal sealed partial class SecurityMasterSecurityCreationJsonContext : JsonSerializerContext;
