using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.SecurityMaster;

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

        return payload;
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
