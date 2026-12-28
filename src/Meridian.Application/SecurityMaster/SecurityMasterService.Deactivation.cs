using System.Text.Json;
using Meridian.Contracts.Workstation;
using Meridian.Storage.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.FSharp.SecurityMasterInterop;

namespace Meridian.Application.SecurityMaster;

public sealed partial class SecurityMasterService
{
    public Task DeactivateAsync(DeactivateSecurityRequest request, CancellationToken ct = default)
    {
        EnsureDirectRetirementAllowed();
        return DeactivateCoreAsync(request, null, ct);
    }

    internal void EnsureDirectRetirementAllowed()
    {
        if (_governedTermAmendmentPolicy.RefusalReason is not null)
            throw new SecurityMasterWriteRefusedException("Independent review is required. Stage a lifecycle draft before retirement or merge.");
    }

    internal async Task DeactivateCoreAsync(DeactivateSecurityRequest request, Guid? revisionId, CancellationToken ct)
    {
        if (revisionId is not null)
            await EnsureApprovedRevisionAuthorityAsync(request.SecurityId, request.SourceRecordId, "retirement", ct).ConfigureAwait(false);
        if (request.EffectiveTo > DateTimeOffset.UtcNow)
            throw new SecurityMasterWriteRefusedException("Future deactivation cannot be scheduled. Submit on the effective date.");
        await _termsCapabilityVerifier.VerifyAsync(ct).ConfigureAwait(false);
        var aliasProjection = await _store.GetProjectionAsync(request.SecurityId, ct).ConfigureAwait(false);
        var current = await _rebuilder.RebuildEconomicDefinitionAsync(request.SecurityId, aliasProjection, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Security '{request.SecurityId}' was not found.");

        var currentProjection = SecurityEconomicDefinitionAdapter.ToProjection(current, aliasProjection?.Aliases);
        // Ordered as in an amendment: the class check, the decode, then the round-trip guards.
        EnsureAssetClassIsRecognizedHere(currentProjection);
        var currentRecord = SecurityMasterMapping.ToRecord(currentProjection);
        EnsureAssetClassRoundTripsSafely(currentProjection);
        var result = SecurityMasterCommandFacade.Deactivate(currentRecord, SecurityMasterMapping.ToDeactivateCommand(request));
        // A deactivation carries no envelope, so a stored CustomAsset keeps its class even when its
        // pinned profile now reclassifies (ADR-022 R1): only a write carrying the envelope promotes it.
        var deactivateClassOverride = GetProfileBackedAssetClassOverride(currentProjection);
        var deactivateTermsOverride = GetProfileBackedAssetSpecificTermsOverride(currentProjection, assetSpecificTermsPatch: null);
        var projection = KeepAbsentCouponAbsent(currentProjection, SecurityEconomicDefinitionAdapter.CarryRetainedEconomicTerms(
            currentProjection,
            CreateProjectionFromResult(
                result,
                currentProjection.Aliases,
                deactivateClassOverride,
                deactivateTermsOverride)));
        // S2-B3: same rule as create and amend — the typed record is authoritative unless a
        // profile-backed override replaced the projection's class or terms.
        var economic = deactivateClassOverride is null && deactivateTermsOverride is null
            ? SecurityEconomicDefinitionAdapter.ToEconomicRecord(result.Snapshot!.Record, projection)
            : SecurityEconomicDefinitionAdapter.ToEconomicRecord(projection);
        var envelope = SecurityMasterMapping.ToEventEnvelope(
            economic,
            "SecurityDeactivated",
            request.UpdatedBy,
            request.SourceSystem,
            request.Reason,
            projection.Version,
            validFrom: request.EffectiveTo, approvedRevisionId: revisionId);

        await _canonicalWriteScope.ExecuteAsync(request.SecurityId, async () =>
        {
            await _eventStore.AppendAsync(request.SecurityId, request.ExpectedVersion, [envelope], ct).ConfigureAwait(false);
            await _store.UpsertProjectionAsync(projection, ct).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
        await PostgresSecurityMasterMutation.AfterCommitAsync(request.SecurityId, async () =>
        {
            await OnProjectionCommittedAsync(projection.SecurityId).ConfigureAwait(false);
            await SaveSnapshotIfNeededAsync(economic, _serviceCts.Token).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    internal async Task<bool> HasAppliedLifecycleAsync(SecurityLifecycleProposal proposal, Guid revisionId, CancellationToken ct)
    {
        var events = await _eventStore.LoadAsync(proposal.SecurityId, ct).ConfigureAwait(false);
        return proposal.AppliedEvent(events, revisionId) is not null;
    }

    internal async Task RestoreApprovedAsync(SecurityLifecycleProposal request, SecurityMasterRevisionPublishedEvent evt, CancellationToken ct)
    {
        await _termsCapabilityVerifier.VerifyAsync(ct).ConfigureAwait(false);
        var revision = evt.RevisionId.ToString("D");
        await EnsureApprovedRevisionAuthorityAsync(request.SecurityId, revision, "restoration", ct).ConfigureAwait(false);
        if (_revisionStore is PostgresSecurityMasterRevisionStore revisions)
            await revisions.LockApprovedRevisionAsync(request.SecurityId, evt.RevisionId, ct).ConfigureAwait(false);
        if (_store is not PostgresSecurityMasterStore postgres)
            throw new SecurityMasterWriteRefusedException("Restoration requires the canonical PostgreSQL Security Master.");
        var previous = await postgres.LockIdentityProjectionAsync(request.SecurityId, ct).ConfigureAwait(false);
        var current = await _rebuilder.RebuildEconomicDefinitionAsync(request.SecurityId, previous, ct).ConfigureAwait(false);
        if (current is not { Status: SecurityStatusDto.Inactive } || current.Version != request.ExpectedVersion
            || previous?.Version != current.Version || previous.Status != SecurityStatusDto.Inactive)
            throw new SecurityMasterWriteRefusedException("The retired record changed after review. Stage a new proposal.");

        var now = evt.EffectiveFrom;
        const string source = SecurityMasterWriteAuthority.WorkbenchSourceSystem;
        // Preserve the captured economic terms verbatim. The new assertion begins now and
        // never changes the validity or recorded time of the earlier retirement event.
        var restored = current with
        {
            Status = SecurityStatusDto.Active,
            EffectiveTo = null,
            Version = checked(current.Version + 1),
            Provenance = JsonSerializer.SerializeToElement(new
            {
                sourceSystem = source,
                sourceRecordId = revision,
                asOf = now,
                updatedBy = evt.Actor,
                reason = request.Reason
            })
        };
        var projection = SecurityEconomicDefinitionAdapter.ToProjection(restored, previous.Aliases);
        EnsureAssetClassIsRecognizedHere(projection);
        EnsureAssetClassRoundTripsSafely(projection);
        var envelope = SecurityMasterMapping.ToEventEnvelope(restored, "SecurityRestored", evt.Actor,
            source, request.Reason, restored.Version, validFrom: now, approvedRevisionId: evt.RevisionId);
        await _canonicalWriteScope.ExecuteAsync(request.SecurityId, async () =>
        {
            // Two different retired streams can claim the same symbol. Serialize on the
            // normalized identities and re-read ownership after the competing commit.
            if (await SecurityLifecycleProposal.HasRestoreConflictAsync(_store, projection, now, ct, lockClaims: true).ConfigureAwait(false))
                throw new SecurityMasterWriteRefusedException(SecurityLifecycleProposal.RestoreConflictMessage);
            await _eventStore.AppendAsync(request.SecurityId, current.Version, [envelope], ct).ConfigureAwait(false);
            await _store.UpsertProjectionAsync(projection, ct).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
        await PostgresSecurityMasterMutation.AfterCommitAsync(request.SecurityId, async () =>
        {
            await OnProjectionCommittedAsync(request.SecurityId).ConfigureAwait(false);
            await SaveSnapshotIfNeededAsync(restored, _serviceCts.Token).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }
}
