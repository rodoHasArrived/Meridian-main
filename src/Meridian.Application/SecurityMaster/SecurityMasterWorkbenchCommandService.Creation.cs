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

    /// <summary>The most open revisions read when looking for another draft of the same security.</summary>
    private const int OpenRevisionScanLimit = 1000;

    private readonly ISecurityMasterCreateValidator? _createValidator;

    public async Task<SecurityMasterEditResultDto> ProposeSecurityCreationAsync(
        ProposeSecurityCreationRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Security);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Actor);
        if (string.IsNullOrWhiteSpace(request.Justification))
        {
            throw SecurityCreationRefusedException.For(
                SecurityCreationRefusedException.JustificationRequired, "a justification is required.",
                ["justification"], "Explain why the security is being created.", nameof(request));
        }

        var securityId = request.Security.SecurityId == Guid.Empty ? Guid.NewGuid() : request.Security.SecurityId;
        // The draft states the currency publish will store, so the reviewer sees GBX and not "GBp".
        var security = SecurityMasterService.WithStatedCurrency(request.Security) with { SecurityId = securityId, UpdatedBy = request.Actor.Trim() };

        if (await GetCurrentVersionAsync(securityId, ct).ConfigureAwait(false) != 0
            || (_projectionStore is not null
                && await _projectionStore.GetProjectionAsync(securityId, ct).ConfigureAwait(false) is not null))
        {
            throw SecurityCreationRefusedException.For(
                SecurityCreationRefusedException.AlreadyExists,
                $"security '{securityId:D}' already exists; edit it through the passport instead.",
                ["securityId"], "Open the existing security.", nameof(request));
        }

        var staged = (await _revisions.ListBySecurityAsync(securityId, ct).ConfigureAwait(false))
            .FirstOrDefault(static revision => revision.State is SecurityMasterRevisionStateDto.Draft
                or SecurityMasterRevisionStateDto.Submitted or SecurityMasterRevisionStateDto.Approved);
        if (staged is not null)
        {
            throw SecurityCreationRefusedException.For(
                SecurityCreationRefusedException.AlreadyStaged,
                $"revision '{staged.RevisionId:D}' is already staged for security '{securityId:D}'.",
                ["securityId"], "Review or discard the staged draft.", nameof(request));
        }

        await EnsureIdentifiersHaveNoOwnerAsync(security, ct).ConfigureAwait(false);

        // Validate as the create itself would, so an operator is not asked to approve a security that
        // publish would refuse.
        if (_createValidator is not null)
        {
            var blocking = (await _createValidator.ValidateAsync(security, ct).ConfigureAwait(false))
                .Where(static issue => issue.Severity is SecurityValidationSeverityDto.Error or SecurityValidationSeverityDto.Critical)
                .ToArray();
            if (blocking.Length > 0)
            {
                throw new SecurityCreationRefusedException(blocking, nameof(request));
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

        // Only store-issued ids are logged; the proposed terms and proposer are recorded on the revision.
        _logger.LogInformation(
            "Security creation proposed for {SecurityId} as draft revision {RevisionId}",
            revision.SecurityId, revision.RevisionId);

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

    /// <summary>
    /// Refuses a creation naming an identifier another security, or another open creation draft, already
    /// carries, so a duplicate is stopped before a reviewer is asked to approve it. See
    /// <see cref="SecurityIdentifierOwnership"/> for who owns a reassigned ticker.
    /// </summary>
    private async Task EnsureIdentifiersHaveNoOwnerAsync(CreateSecurityRequest security, CancellationToken ct)
    {
        var identifiers = (security.Identifiers ?? [])
            .Where(static identifier => !string.IsNullOrWhiteSpace(identifier.Value)
                && !SecurityIdentifierNormalizer.IsExcludedFromAmbiguityPairing(identifier.Kind))
            .ToArray();
        if (identifiers.Length == 0)
        {
            return;
        }

        if (_projectionStore is not null)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var identifier in identifiers)
            {
                var owner = (await SecurityIdentifierOwnership.FindOwnersAsync(_projectionStore, identifier, now, ct).ConfigureAwait(false)).FirstOrDefault();
                if (owner is not null)
                {
                    throw SecurityCreationRefusedException.For(
                        SecurityCreationRefusedException.IdentifierOwned,
                        $"{identifier.Kind} '{identifier.Value}' already belongs to security "
                        + $"'{owner.SecurityId:D}'; edit that security instead of creating another.",
                        ["identifiers", $"identifiers.{identifier.Kind}"], "Open the owning security, or correct the identifier.", nameof(security));
                }
            }

            var primary = identifiers.FirstOrDefault(static identifier => identifier.IsPrimary);
            if (await SecurityIdentifierOwnership.FindFormerPrimaryHolderAsync(_projectionStore, primary, now, ct).ConfigureAwait(false) is { } former)
            {
                throw SecurityCreationRefusedException.For(
                    SecurityCreationRefusedException.IdentifierOwned, former.Describe(primary!),
                    ["identifiers", $"identifiers.{primary!.Kind}"], "Choose another primary identifier.", nameof(security));
            }
        }

        var open = await _revisions.ListByStatesAsync(
            [SecurityMasterRevisionStateDto.Draft, SecurityMasterRevisionStateDto.Submitted, SecurityMasterRevisionStateDto.Approved],
            OpenRevisionScanLimit, ct).ConfigureAwait(false);
        foreach (var revision in open.Where(SecurityMasterSecurityCreation.IsCreationRevision))
        {
            var clash = SecurityMasterSecurityCreation.TryRead(revision)?.Identifiers?.FirstOrDefault(staged =>
                identifiers.Any(identifier => identifier.Kind == staged.Kind
                    && string.Equals(SecurityIdentifierNormalizer.NormalizeValue(identifier.Kind, identifier.Value),
                        SecurityIdentifierNormalizer.NormalizeValue(staged.Kind, staged.Value), StringComparison.Ordinal)
                    && string.Equals(SecurityIdentifierNormalizer.GetIdentityScope(identifier),
                        SecurityIdentifierNormalizer.GetIdentityScope(staged), StringComparison.Ordinal)));
            if (clash is not null)
            {
                throw SecurityCreationRefusedException.For(
                    SecurityCreationRefusedException.IdentifierProposed,
                    $"{clash.Kind} '{clash.Value}' is already proposed by open creation revision "
                    + $"'{revision.RevisionId:D}'; review or discard that draft first.",
                    ["identifiers", $"identifiers.{clash.Kind}"], "Review or discard the open draft.", nameof(security));
            }
        }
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
