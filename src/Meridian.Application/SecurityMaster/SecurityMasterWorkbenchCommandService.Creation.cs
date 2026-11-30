using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.SecurityMaster;

/// <summary>
/// Governed security creation (Security Master review Priority 3). A new security is staged as a Draft
/// revision on the reserved <see cref="SecurityMasterSecurityCreation.FieldPath"/>; the existing
/// submit → approve → publish lifecycle governs it (with an independent reviewer whenever the governance
/// requirements ask for one, as under the Institutional profile), and
/// <see cref="ApprovedSecurityCreationHandler"/> creates the security on publish.
/// </summary>
public sealed partial class SecurityMasterWorkbenchCommandService
{
    private const string SecurityCreationProposedEventType = "security-creation-proposed";

    private readonly ISecurityMasterCreateValidator? _createValidator;

    public async Task<SecurityMasterEditResultDto> ProposeSecurityCreationAsync(
        ProposeSecurityCreationRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Security);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Actor);
        if (string.IsNullOrWhiteSpace(request.Justification))
        {
            throw new ArgumentException("Security creation refused: a justification is required.", nameof(request));
        }

        var securityId = request.Security.SecurityId == Guid.Empty ? Guid.NewGuid() : request.Security.SecurityId;
        var security = request.Security with { SecurityId = securityId, UpdatedBy = request.Actor.Trim() };

        if (await GetCurrentVersionAsync(securityId, ct).ConfigureAwait(false) != 0
            || (_projectionStore is not null
                && await _projectionStore.GetProjectionAsync(securityId, ct).ConfigureAwait(false) is not null))
        {
            throw new ArgumentException(
                $"Security creation refused: security '{securityId:D}' already exists; edit it through the passport instead.",
                nameof(request));
        }

        var staged = (await _revisions.ListBySecurityAsync(securityId, ct).ConfigureAwait(false))
            .FirstOrDefault(static revision => revision.State is SecurityMasterRevisionStateDto.Draft
                or SecurityMasterRevisionStateDto.Submitted or SecurityMasterRevisionStateDto.Approved);
        if (staged is not null)
        {
            throw new ArgumentException(
                $"Security creation refused: revision '{staged.RevisionId:D}' is already staged for security '{securityId:D}'.",
                nameof(request));
        }

        // Validate as the create itself would, so an operator is not asked to approve a security that
        // publish would refuse.
        if (_createValidator is not null)
        {
            var blocking = (await _createValidator.ValidateAsync(security, ct).ConfigureAwait(false))
                .Where(static issue => issue.Severity is SecurityValidationSeverityDto.Error or SecurityValidationSeverityDto.Critical)
                .ToArray();
            if (blocking.Length > 0)
            {
                throw new ArgumentException(
                    "Security creation refused: " + string.Join("; ", blocking.Select(static issue => $"[{issue.Code}] {issue.Message}")),
                    nameof(request));
            }
        }

        var payload = new SecurityMasterSecurityCreationPayload(
            security,
            string.IsNullOrWhiteSpace(request.EvidenceReference) ? null : request.EvidenceReference.Trim(),
            request.Justification.Trim(),
            request.Actor.Trim());

        var gate = await AcquireFieldEditGateAsync(securityId, ct).ConfigureAwait(false);
        SecurityMasterRevisionRecord revision;
        try
        {
            revision = await ExecuteMutationAsync(securityId, () => _revisions.CreateDraftAsync(
                    securityId,
                    request.Actor,
                    SecurityMasterSecurityCreation.FieldPath,
                    security.EffectiveFrom,
                    payload.Justification,
                    request.FundProfileId,
                    new SecurityMasterRevisionFieldValue(SecurityMasterSecurityCreation.Serialize(payload)),
                    ct), ct)
                .ConfigureAwait(false);
        }
        finally
        {
            gate.Dispose();
        }

        // The proposer is recorded on the revision; it is not repeated in the log.
        _logger.LogInformation(
            "Security creation {AssetClass} proposed for {SecurityId} as draft revision {RevisionId}",
            security.AssetClass, securityId, revision.RevisionId);

        var changeEntry = BuildChangeEntry(
            0,
            eventType: SecurityCreationProposedEventType,
            actor: request.Actor,
            effectiveFrom: security.EffectiveFrom,
            sourceRecordId: payload.EvidenceReference,
            reason: payload.Justification,
            summary: $"Proposed new {security.AssetClass} security.",
            changedFields: [SecurityMasterSecurityCreation.FieldPath]);

        return new SecurityMasterEditResultDto(securityId, revision.RevisionId, 0, SecurityMasterRevisionStateDto.Draft, changeEntry);
    }

    /// <summary>The creation path is reserved for <see cref="ProposeSecurityCreationAsync"/>.</summary>
    private static void EnsureFieldEditDoesNotTargetCreationPath(UpdateSecurityFieldRequest request)
    {
        if (SecurityMasterSecurityCreation.IsCreationPath(request.FieldPath))
        {
            throw new ArgumentException(
                $"'{SecurityMasterSecurityCreation.FieldPath}' is reserved for governed security creation; " +
                "propose the new security instead of a field edit.",
                nameof(request));
        }
    }
}
