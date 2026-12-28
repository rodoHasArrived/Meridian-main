using System.Text.Json;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Application.SecurityMaster;

/// <summary>
/// Source-system identifiers that name an operator surface rather than a provider or system feed.
/// The system-ingest path (<c>ISecurityMasterAmender</c>) refuses them so operator edits stay on the
/// operator-direct path (governed by <see cref="SecurityMasterWorkbenchOptions.RequireGovernedTermAmendments"/>)
/// or the governed publication path.
/// </summary>
public static class SecurityMasterWriteAuthority
{
    /// <summary>Source system the governed workbench publication stamps on its merged amendment.</summary>
    public const string WorkbenchSourceSystem = "operator-workbench";

    /// <summary>Source system the WPF Security Master editor stamps on a direct amendment.</summary>
    public const string DesktopEditorSourceSystem = "WPF-UI";

    /// <summary>Source system the workstation HTTP surface stamps on writes it originates.</summary>
    public const string WorkstationHttpSourceSystem = "workstation-http";

    private static readonly HashSet<string> OperatorSourceSystems = new(StringComparer.OrdinalIgnoreCase)
    {
        WorkbenchSourceSystem,
        DesktopEditorSourceSystem,
        WorkstationHttpSourceSystem
    };

    /// <summary>True when <paramref name="sourceSystem"/> names an operator surface.</summary>
    public static bool IsOperatorSourceSystem(string? sourceSystem)
        => sourceSystem is not null && OperatorSourceSystems.Contains(sourceSystem.Trim());

    internal static bool BelongsToRevision(SecurityMasterEventEnvelope e, Guid revisionId)
    {
        if (e.EventType is "SecurityDeactivated" or "SecurityRestored")
            return e.Metadata.ValueKind == JsonValueKind.Object
                && SecurityMasterEventPayloads.ApprovedRevisionId(e.Metadata) == revisionId;
        if (e.EventType is not ("SecurityCreated" or "TermsAmended"))
            return false;

        if (e.Metadata.ValueKind != JsonValueKind.Object)
            return false;
        if (e.Metadata.TryGetProperty(SecurityMasterEventPayloads.ApprovedRevisionIdMetadataKey, out _))
            return SecurityMasterEventPayloads.ApprovedRevisionId(e.Metadata) == revisionId;

        // Publications committed by older nodes retained both the operator source and the
        // revision in the economic record. Do not infer ownership from a matching value.
        if (!e.Metadata.TryGetProperty("sourceSystem", out var source)
            || source.ValueKind != JsonValueKind.String || source.GetString() != WorkbenchSourceSystem)
            return false;
        var record = SecurityMasterMapping.FromEventEnvelope(e);
        var provenance = record.Provenance;
        return record.SecurityId == e.SecurityId && record.Version == e.StreamVersion
            && provenance.ValueKind == JsonValueKind.Object
            && provenance.TryGetProperty("sourceRecordId", out var sourceId) && sourceId.ValueKind == JsonValueKind.String
            && sourceId.TryGetGuid(out var id) && id == revisionId;
    }
}
