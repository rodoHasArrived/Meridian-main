using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;

namespace Meridian.Application.SecurityMaster;

/// <summary>
/// The governed identifier-change proposal carried by a workbench revision (Security Master review
/// Priority 2 step 2). A revision whose <c>FieldPath</c> is <see cref="FieldPath"/> stages NO overlay
/// value: its <c>FieldValue</c> is the serialized <see cref="SecurityMasterIdentifierChangePayload"/>,
/// which <see cref="ApprovedIdentifierChangeHandler"/> applies on publish as a governed amendment that
/// closes the old identifier at <c>EffectiveAt</c> and opens the new one there with the same primacy
/// (a primary-identifier rotation, so a rename keeps the <c>SecurityId</c>). The path is reserved:
/// the generic field-edit route refuses it, so a change can only be staged through the proposal
/// command, which requires a justification and either evidence or a corporate-action reference.
/// </summary>
public static class SecurityMasterIdentifierChange
{
    /// <summary>Reserved revision field path for an identifier-change proposal.</summary>
    public const string FieldPath = "identifiers.change";

    /// <summary>True when <paramref name="fieldPath"/> names the reserved identifier-change path.</summary>
    public static bool IsChangePath(string? fieldPath)
        => fieldPath is not null && string.Equals(fieldPath.Trim(), FieldPath, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="revision"/> is an identifier-change proposal.</summary>
    public static bool IsChangeRevision(SecurityMasterRevisionRecord? revision)
        => revision is not null && IsChangePath(revision.FieldPath);

    internal static string Serialize(SecurityMasterIdentifierChangePayload payload)
        => JsonSerializer.Serialize(payload, SecurityMasterIdentifierChangeJsonContext.Default.SecurityMasterIdentifierChangePayload);

    /// <summary>
    /// Parses and re-validates a recorded payload. A payload that is missing, unparseable, or no
    /// longer satisfies the proposal invariants is refused: publish applies only what the proposal
    /// command admitted.
    /// </summary>
    internal static SecurityMasterIdentifierChangePayload Parse(Guid revisionId, string? recorded)
    {
        SecurityMasterIdentifierChangePayload? payload = null;
        if (!string.IsNullOrWhiteSpace(recorded))
        {
            try
            {
                payload = JsonSerializer.Deserialize(
                    recorded,
                    SecurityMasterIdentifierChangeJsonContext.Default.SecurityMasterIdentifierChangePayload);
            }
            catch (JsonException)
            {
                payload = null;
            }
        }

        if (payload is null)
        {
            throw new InvalidOperationException(
                $"Revision '{revisionId:D}' does not carry a readable identifier-change proposal.");
        }

        var problem = Validate(payload.Kind, payload.OldValue, payload.NewValue, payload.Provider,
            payload.EvidenceReference, payload.CorporateActionId, payload.Justification);
        if (problem is not null)
        {
            throw new InvalidOperationException(
                $"Revision '{revisionId:D}' carries an invalid identifier-change proposal: {problem}");
        }

        return payload;
    }

    /// <summary>
    /// The proposal invariants, or null when they hold. Public so operator clients pre-check with the
    /// server's own rules; the server still re-validates every proposal.
    /// </summary>
    public static string? Validate(
        SecurityIdentifierKind kind,
        string? oldValue,
        string? newValue,
        string? provider,
        string? evidenceReference,
        Guid? corporateActionId,
        string? justification)
    {
        if (!Enum.IsDefined(kind) || kind == SecurityIdentifierKind.Unknown)
        {
            return $"identifier kind '{kind}' is not recognized.";
        }

        if (string.IsNullOrWhiteSpace(oldValue) || string.IsNullOrWhiteSpace(newValue))
        {
            return "both the current and the new identifier value are required.";
        }

        if (!SecurityIdentifierNormalizer.TryValidateFormat(kind, newValue, out var formatProblem))
            return formatProblem ?? "the new identifier has an invalid format.";

        if (string.Equals(
                SecurityIdentifierNormalizer.NormalizeValue(kind, oldValue),
                SecurityIdentifierNormalizer.NormalizeValue(kind, newValue),
                StringComparison.Ordinal))
        {
            return "the new identifier value must differ from the current one.";
        }

        if (kind == SecurityIdentifierKind.ProviderSymbol && string.IsNullOrWhiteSpace(provider))
        {
            return "a ProviderSymbol change must name its provider.";
        }

        if (string.IsNullOrWhiteSpace(evidenceReference) && (corporateActionId ?? Guid.Empty) == Guid.Empty)
        {
            return "an Evidence Vault reference or the corporate action that announced the change is required.";
        }

        if (string.IsNullOrWhiteSpace(justification))
        {
            return "a justification is required.";
        }

        return null;
    }

    /// <summary>Recheck the new claim when staging and again at publication.</summary>
    internal static async Task EnsureAvailableAsync(ISecurityMasterStore store, Guid securityId, SecurityIdentifierKind kind,
        string value, string? provider, DateTimeOffset effectiveAt, CancellationToken ct, DateTimeOffset? validTo = null)
    {
        if (await HasOtherClaimAsync(store, securityId, kind, value, provider, effectiveAt, ct, validTo).ConfigureAwait(false))
            throw new ArgumentException($"Another security already claims the proposed {kind}. Verify ownership before changing the assignment.");
    }

    internal static async Task<bool> HasOtherClaimAsync(ISecurityMasterStore store, Guid securityId,
        SecurityIdentifierKind kind, string value, string? provider, DateTimeOffset effectiveAt, CancellationToken ct,
        DateTimeOffset? validTo = null)
    {
        if (SecurityIdentifierNormalizer.IsExcludedFromAmbiguityPairing(kind))
            return false;
        var reassignable = kind == SecurityIdentifierKind.Ticker || SecurityIdentifierNormalizer.IsProviderScoped(kind);
        var claims = reassignable && store is ISecurityIdentityClaimGuard intervals
            ? await intervals.FindOverlappingClaimsAsync(kind, value, provider, effectiveAt, validTo, ct).ConfigureAwait(false)
            : kind == SecurityIdentifierKind.Ticker
                ? await store.FindTickerOwnersAsync(value, effectiveAt, validTo?.AddTicks(-1) ?? DateTimeOffset.MaxValue, ct).ConfigureAwait(false)
                : null;
        // Without an interval reader be conservative about scheduled claims.
        claims ??= await store.FindIdentityClaimsAsync(kind, value, provider, effectiveAt,
            ignoreValidityWindow: true, ct)
            .ConfigureAwait(false);
        return claims.Any(owner => owner.SecurityId != securityId && (owner.IsActive || !reassignable));
    }

    /// <summary>
    /// The identifier of <paramref name="kind"/> named <paramref name="value"/> (and
    /// <paramref name="provider"/>, when given) that is valid at <paramref name="asOf"/>, if any.
    /// </summary>
    internal static SecurityIdentifierDto? FindActive(
        IEnumerable<SecurityIdentifierDto> identifiers,
        SecurityIdentifierKind kind,
        string value,
        string? provider,
        DateTimeOffset asOf)
    {
        var normalizedValue = SecurityIdentifierNormalizer.NormalizeValue(kind, value);
        var normalizedProvider = string.IsNullOrWhiteSpace(provider) ? null : SecurityIdentifierNormalizer.NormalizeProvider(provider);
        return identifiers.FirstOrDefault(identifier =>
            identifier.Kind == kind
            && string.Equals(SecurityIdentifierNormalizer.NormalizeValue(identifier.Kind, identifier.Value), normalizedValue, StringComparison.Ordinal)
            && (normalizedProvider is null
                || string.Equals(SecurityIdentifierNormalizer.NormalizeProvider(identifier.Provider), normalizedProvider, StringComparison.Ordinal))
            && identifier.ValidFrom <= asOf
            && (identifier.ValidTo is null || identifier.ValidTo > asOf));
    }

    /// <summary>
    /// The identifier of <paramref name="kind"/> named <paramref name="value"/> (and
    /// <paramref name="provider"/>, when given) whose validity ended exactly at <paramref name="closedAt"/>.
    /// </summary>
    internal static SecurityIdentifierDto? FindClosedAt(
        IEnumerable<SecurityIdentifierDto> identifiers,
        SecurityIdentifierKind kind,
        string value,
        string? provider,
        DateTimeOffset closedAt)
    {
        var normalizedValue = SecurityIdentifierNormalizer.NormalizeValue(kind, value);
        var normalizedProvider = string.IsNullOrWhiteSpace(provider) ? null : SecurityIdentifierNormalizer.NormalizeProvider(provider);
        return identifiers.FirstOrDefault(identifier =>
            identifier.Kind == kind
            && string.Equals(SecurityIdentifierNormalizer.NormalizeValue(identifier.Kind, identifier.Value), normalizedValue, StringComparison.Ordinal)
            && (normalizedProvider is null
                || string.Equals(SecurityIdentifierNormalizer.NormalizeProvider(identifier.Provider), normalizedProvider, StringComparison.Ordinal))
            && identifier.ValidTo == closedAt);
    }

    /// <summary>The reason recorded on the published amendment, naming the case that drove it.</summary>
    internal static string AmendmentReason(SecurityMasterIdentifierChangePayload payload)
    {
        var source = payload.CorporateActionId is { } caseId
            ? $" [corporate action: {caseId:D}]"
            : string.Empty;
        var evidence = string.IsNullOrWhiteSpace(payload.EvidenceReference)
            ? string.Empty
            : $" [evidence: {payload.EvidenceReference}]";
        return $"{payload.Kind} change {payload.OldValue} -> {payload.NewValue}: {payload.Justification}{source}{evidence}";
    }
}

/// <summary>
/// The identifier change a proposal revision governs, recorded verbatim in the revision's field value
/// so the approved change, its source (evidence or corporate action), and its proposer are durable
/// with the revision.
/// </summary>
public sealed record SecurityMasterIdentifierChangePayload(
    SecurityIdentifierKind Kind,
    string OldValue,
    string NewValue,
    string? Provider,
    DateTimeOffset EffectiveAt,
    string? EvidenceReference,
    Guid? CorporateActionId,
    string Justification,
    string ProposedBy);

[JsonSourceGenerationOptions(UseStringEnumConverter = true)]
[JsonSerializable(typeof(SecurityMasterIdentifierChangePayload))]
internal sealed partial class SecurityMasterIdentifierChangeJsonContext : JsonSerializerContext;
