using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Storage.SecurityMaster;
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

    public Task<SecurityMasterEditResultDto> ProposeSecurityCreationAsync(
        ProposeSecurityCreationRequest request, CancellationToken ct = default)
        => ProposeCreationCoreAsync(request, null, ct);

    /// <summary>One callback for the sequential rows of one import plan.</summary>
    internal static Func<CreateSecurityRequest, CancellationToken, Task<Guid>> CreateDraftStager(
        ISecurityMasterWorkbenchCommandService workbench, string justification, string actor)
    {
        var checks = new OpenCreationChecks();
        return async (security, ct) =>
        {
            var request = new ProposeSecurityCreationRequest(security, null, justification, actor);
            var draft = workbench is SecurityMasterWorkbenchCommandService service
                ? await service.ProposeCreationCoreAsync(request, null, ct, checks).ConfigureAwait(false)
                : await workbench.ProposeSecurityCreationAsync(request, ct).ConfigureAwait(false);
            return draft.RevisionId;
        };
    }

    internal async Task<SecurityMasterEditResultDto> ProposeCreationCoreAsync(
        ProposeSecurityCreationRequest request, SecurityImportMember? import, CancellationToken ct, OpenCreationChecks? checks = null)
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

        // Validate terms before reserving identifiers. Report an existing owner or pending
        // proposal first, even when the proposed terms would also be refused.
        var blocking = _createValidator is null ? [] :
            (await _createValidator.ValidateAsync(security, ct).ConfigureAwait(false))
            .Where(static issue => issue.Severity is SecurityValidationSeverityDto.Error or SecurityValidationSeverityDto.Critical)
            .ToArray();

        var payload = new SecurityMasterSecurityCreationPayload(
            security,
            string.IsNullOrWhiteSpace(request.EvidenceReference) ? null : request.EvidenceReference.Trim(),
            request.Justification.Trim(),
            request.Actor.Trim());

        var gate = await AcquireFieldEditGateAsync(securityId, ct).ConfigureAwait(false);
        SecurityMasterRevisionRecord revision;
        try
        {
            revision = await ExecuteMutationAsync(securityId, async () =>
            {
                await VerifyCreationIsNewAsync(security, checks, ct).ConfigureAwait(false);
                if (blocking.Length > 0)
                {
                    throw new ArgumentException(
                        "Security creation refused: " + string.Join("; ", blocking.Select(static issue => $"[{issue.Code}] {issue.Message}")),
                        nameof(request));
                }
                return await _revisions.CreateDraftAsync(
                    securityId,
                    request.Actor,
                    SecurityMasterSecurityCreation.FieldPath,
                    security.EffectiveFrom,
                    payload.Justification,
                    request.FundProfileId,
                    new SecurityMasterRevisionFieldValue(SecurityMasterSecurityCreation.Serialize(payload)) { ImportMember = import },
                    ct).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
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

    private async Task VerifyCreationIsNewAsync(CreateSecurityRequest security, OpenCreationChecks? checks, CancellationToken ct)
    {
        var securityId = security.SecurityId;
        // Two files can propose the same listing under different newly allocated IDs. Share
        // publication's ordered identifier locks until the draft commits, then the next writer's
        // READ COMMITTED check can see this proposal or a newer canonical owner.
        if (_revisions is PostgresSecurityMasterRevisionStore)
        {
            if (_projectionStore is not ISecurityIdentityClaimGuard guard)
                throw new InvalidOperationException("Durable creation drafts require the Security Master identity guard.");
            await guard.LockIdentityClaimsAsync(securityId, security.Identifiers ?? [], ct).ConfigureAwait(false);
        }

        if (await GetCurrentVersionAsync(securityId, ct).ConfigureAwait(false) != 0
            || (_projectionStore is not null
                && await _projectionStore.GetProjectionAsync(securityId, ct).ConfigureAwait(false) is not null))
        {
            throw new ArgumentException(
                $"Security creation refused: security '{securityId:D}' already exists; edit it through the passport instead.",
                nameof(security));
        }

        var staged = (await _revisions.ListBySecurityAsync(securityId, ct).ConfigureAwait(false))
            .FirstOrDefault(static revision => revision.State is SecurityMasterRevisionStateDto.Draft
                or SecurityMasterRevisionStateDto.Submitted or SecurityMasterRevisionStateDto.Approved);
        if (staged is not null)
        {
            throw new ArgumentException(
                $"Security creation refused: a revision is already staged for security '{securityId:D}'.",
                nameof(security));
        }

        await EnsureIdentifiersHaveNoOwnerAsync(security, checks, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Refuses a creation naming an identifier another security, or another open creation draft, already
    /// carries, so a duplicate is stopped before a reviewer is asked to approve it. Tickers and provider
    /// symbols are reassigned over time, so only an active holder counts for them; every other kind keeps
    /// its owner after the security matures.
    /// </summary>
    private async Task EnsureIdentifiersHaveNoOwnerAsync(
        CreateSecurityRequest security, OpenCreationChecks? checks, CancellationToken ct)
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
            foreach (var identifier in identifiers)
            {
                var reassignable = identifier.Kind is SecurityIdentifierKind.Ticker
                    || SecurityIdentifierNormalizer.IsProviderScoped(identifier.Kind);
                var claims = await _projectionStore.FindIdentityClaimsAsync(
                    identifier.Kind, identifier.Value, identifier.Provider, DateTimeOffset.UtcNow,
                    ignoreValidityWindow: !reassignable, ct).ConfigureAwait(false);
                var owner = claims?.FirstOrDefault(claim => claim.IsActive || !reassignable);
                if (owner is not null)
                {
                    throw new ArgumentException(
                        $"Security creation refused: {identifier.Kind} '{identifier.Value}' already belongs to security "
                        + $"'{owner.SecurityId:D}'; edit that security instead of creating another.",
                        nameof(security));
                }
            }
        }

        await OpenCreationChecks.CheckAsync(_revisions, identifiers, checks, ct).ConfigureAwait(false);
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
