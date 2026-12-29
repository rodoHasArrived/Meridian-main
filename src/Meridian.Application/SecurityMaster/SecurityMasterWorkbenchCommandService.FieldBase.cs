using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;

namespace Meridian.Application.SecurityMaster;

/// <summary>
/// Remediation slice 2: a field-edit draft records the canonical base it was drafted against, and
/// publish surfaces a stale proposal as itself along with the canonical-merge outcome.
/// </summary>
public sealed partial class SecurityMasterWorkbenchCommandService
{
    /// <summary>
    /// Creates the field-edit draft and records its canonical base (the version verified at staging
    /// and a snapshot of the stored keys the approved merge would overwrite), so publish can refuse it
    /// if that field changes in between. With no base available, the draft records none and publishes
    /// as before.
    /// </summary>
    private async Task<SecurityMasterRevisionRecord> CreateFieldEditDraftAsync(
        UpdateSecurityFieldRequest request,
        string validatedPath,
        SecurityMasterRevisionFieldValue stagedValue,
        long currentVersion,
        CancellationToken ct,
        SecurityMasterRevisionDraftContext? repairContext = null)
    {
        var fieldBase = await TryCaptureFieldBaseAsync(request.SecurityId, validatedPath, currentVersion, ct).ConfigureAwait(false);
        if (repairContext is not null)
        {
            if (fieldBase is null || validatedPath != "assetSpecificTerms.rateUnit")
                throw new InvalidOperationException("A bulk rate repair requires a recorded canonical base and a supported scalar unit field.");
            return await _revisions.CreateDraftAsync(request.SecurityId, request.Actor, validatedPath,
                request.EffectiveFrom, request.Justification, request.FundProfileId, stagedValue,
                fieldBase, repairContext, ct).ConfigureAwait(false);
        }
        return fieldBase is not null
            ? await _revisions.CreateDraftAsync(
                request.SecurityId, request.Actor, validatedPath, request.EffectiveFrom, request.Justification,
                request.FundProfileId, stagedValue, fieldBase, ct).ConfigureAwait(false)
            : await _revisions.CreateDraftAsync(
                request.SecurityId, request.Actor, validatedPath, request.EffectiveFrom, request.Justification,
                request.FundProfileId, stagedValue, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The canonical base of an <c>assetSpecificTerms.*</c> edit. Null when there is no projection
    /// store, the path is not one the merge writes, or the projection is not at <paramref name="expectedVersion"/>.
    /// </summary>
    private async Task<SecurityMasterRevisionFieldBase?> TryCaptureFieldBaseAsync(
        Guid securityId, string? fieldPath, long expectedVersion, CancellationToken ct)
    {
        if (_projectionStore is null
            || string.IsNullOrWhiteSpace(fieldPath)
            || !SecurityAssetTermsFieldEditValidator.TargetsAssetSpecificTerms(fieldPath))
        {
            return null;
        }

        var projection = await _projectionStore.GetProjectionAsync(securityId, ct).ConfigureAwait(false);
        if (projection is null || projection.Version != expectedVersion)
        {
            return null;
        }

        var snapshot = SecurityAssetTermsFieldSnapshot.Capture(projection.AssetClass, projection.AssetSpecificTerms, fieldPath);
        return snapshot is null ? null : new SecurityMasterRevisionFieldBase(expectedVersion, snapshot);
    }

    /// <summary>
    /// Refuses approving a field-edit revision whose canonical field changed after the proposal was
    /// drafted. The reviewer would otherwise approve a value judged against a base they never saw,
    /// and the gate approval is irreversible: the revision would be left Approved but unpublishable.
    /// Uses the same comparison as the publish-time merge (<see cref="ApprovedFieldEditCanonicalMergeHandler"/>):
    /// a changed version whose recorded field snapshot is unchanged is not stale. Revisions that
    /// recorded no base, and services without a projection store, are not checked here (publish
    /// behaves as before for them).
    /// </summary>
    private async Task EnsureRevisionBaseIsCurrentAsync(SecurityMasterRevisionRecord revision, CancellationToken ct)
    {
        if (SecurityMasterIdentifierChange.IsChangeRevision(revision))
        {
            var change = SecurityMasterIdentifierChange.Parse(revision.RevisionId, revision.FieldValue);
            var store = _projectionStore ?? throw new InvalidOperationException("Security Master unavailable.");
            var assignment = await store.GetProjectionAsync(revision.SecurityId, ct).ConfigureAwait(false);
            if (assignment is not { Status: SecurityStatusDto.Active } || SecurityMasterIdentifierChange.FindActive(assignment.Identifiers,
                    change.Kind, change.OldValue, change.Provider, change.EffectiveAt) is not { ValidTo: null }
                || SecurityMasterIdentifierChange.FindActive(assignment.Identifiers, change.Kind, change.NewValue,
                    change.Provider, change.EffectiveAt) is not null)
                throw new ArgumentException("The identifier assignment has changed since submission. Review it again.");
            await SecurityMasterIdentifierChange.EnsureAvailableAsync(store, revision.SecurityId, change.Kind,
                change.NewValue, change.Provider, change.EffectiveAt, ct).ConfigureAwait(false);
            return;
        }
        if (SecurityLifecycleProposal.IsPath(revision.FieldPath))
        {
            await SecurityLifecycleProposal.Read(revision).ValidateAsync(
                _projectionStore ?? throw new InvalidOperationException("Security Master unavailable."), DateTimeOffset.UtcNow, ct, _conflictService)
                .ConfigureAwait(false);
            return;
        }
        if (_projectionStore is null || !revision.FieldBaseRecorded || string.IsNullOrWhiteSpace(revision.FieldPath))
        {
            return;
        }

        var projection = await _projectionStore.GetProjectionAsync(revision.SecurityId, ct).ConfigureAwait(false);
        if (projection is null || projection.Version == revision.BaseVersion)
        {
            return;
        }

        var current = SecurityAssetTermsFieldSnapshot.Capture(projection.AssetClass, projection.AssetSpecificTerms, revision.FieldPath);
        if (string.Equals(current, revision.FieldBaseSnapshot, StringComparison.Ordinal))
        {
            return;
        }

        throw new StaleFieldProposalException(
            revision.SecurityId, revision.RevisionId, revision.FieldPath, revision.BaseVersion!.Value, projection.Version);
    }

    /// <summary>
    /// A stale proposal is refused as itself (409): a retry cannot succeed, so the operator must
    /// discard the revision and stage the edit again against the current value.
    /// </summary>
    private static void ThrowIfStaleProposal(StaleFieldProposalException? staleRefusal)
    {
        if (staleRefusal is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(staleRefusal);
        }
    }

    private SecurityMasterCanonicalMergeOutcomeDto? TakeCanonicalMergeOutcome(Guid revisionId)
        => _handlers
            .OfType<ISecurityMasterCanonicalMergeOutcomeReporter>()
            .Select(reporter => reporter.TakeOutcome(revisionId))
            .FirstOrDefault(static outcome => outcome is not null);
}
