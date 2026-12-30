using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.SecurityMaster;

/// <summary>
/// Governed identifier changes (Security Master review Priority 2 step 2). A ticker rename or CUSIP
/// change is staged as a Draft revision on the reserved
/// <see cref="SecurityMasterIdentifierChange.FieldPath"/>; the existing submit → approve → publish
/// lifecycle governs it, with an independent reviewer always required (it changes what every
/// consumer calls the security), and <see cref="ApprovedIdentifierChangeHandler"/> applies it on
/// publish as a primary-identifier rotation that keeps the <c>SecurityId</c>.
/// </summary>
public sealed partial class SecurityMasterWorkbenchCommandService
{
    private const string IdentifierChangeProposedEventType = "identifier-change-proposed";

    public async Task<SecurityMasterEditResultDto> ProposeIdentifierChangeAsync(
        ProposeSecurityIdentifierChangeRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Actor);

        var problem = SecurityMasterIdentifierChange.Validate(
            request.Kind,
            request.OldValue,
            request.NewValue,
            request.Provider,
            request.EvidenceReference,
            request.CorporateActionId,
            request.Justification);
        if (problem is not null)
        {
            throw new ArgumentException($"Identifier change refused: {problem}", nameof(request));
        }

        var currentVersion = await GetCurrentVersionAsync(request.SecurityId, ct).ConfigureAwait(false);
        if (currentVersion == 0)
        {
            throw new InvalidOperationException(
                $"Security '{request.SecurityId:D}' was not found; an identifier change cannot be proposed for it.");
        }

        if (request.ExpectedVersion != currentVersion)
        {
            throw new SecurityMasterConcurrencyException(request.SecurityId, request.ExpectedVersion, currentVersion);
        }

        // Refuse early when the security does not carry the identifier being changed at the change
        // date, so an operator is not asked to approve a change that publish would refuse.
        if (_projectionStore is not null)
        {
            var projection = await _projectionStore.GetProjectionAsync(request.SecurityId, ct).ConfigureAwait(false);
            if (projection is not { Status: SecurityStatusDto.Active })
                throw new ArgumentException("Identifier changes require an active security.", nameof(request));
            if (request.EffectiveAt < projection.EffectiveFrom)
            {
                throw new ArgumentException(
                    $"Identifier change refused: the change date {request.EffectiveAt:O} is before the security's effective date.",
                    nameof(request));
            }

            var current = SecurityMasterIdentifierChange.FindActive(
                projection.Identifiers, request.Kind, request.OldValue, request.Provider, request.EffectiveAt);
            if (current is null)
            {
                throw new ArgumentException(
                    $"Identifier change refused: the security has no {request.Kind} '{request.OldValue}' valid at {request.EffectiveAt:O}.",
                    nameof(request));
            }

            // Only the open-ended identifier can be renamed: replacing one that already ends later
            // (an earlier change at a later date) would open a second identifier beside its successor.
            if (current.ValidTo is { } endsAt)
            {
                throw new ArgumentException(
                    $"Identifier change refused: {request.Kind} '{request.OldValue}' already ends at {endsAt:O}; propose changes against the current identifier.",
                    nameof(request));
            }

            if (SecurityMasterIdentifierChange.FindActive(
                    projection.Identifiers, request.Kind, request.NewValue, request.Provider, request.EffectiveAt) is not null)
            {
                throw new ArgumentException(
                    $"Identifier change refused: the security already carries {request.Kind} '{request.NewValue}' at {request.EffectiveAt:O}; " +
                    "reconcile that identifier before proposing the change.",
                    nameof(request));
            }
            await SecurityMasterIdentifierChange.EnsureAvailableAsync(_projectionStore, request.SecurityId,
                request.Kind, request.NewValue, request.Provider, request.EffectiveAt, ct).ConfigureAwait(false);
        }

        var payload = new SecurityMasterIdentifierChangePayload(
            request.Kind,
            request.OldValue.Trim(),
            request.NewValue.Trim(),
            string.IsNullOrWhiteSpace(request.Provider) ? null : request.Provider.Trim(),
            request.EffectiveAt,
            string.IsNullOrWhiteSpace(request.EvidenceReference) ? null : request.EvidenceReference.Trim(),
            request.CorporateActionId,
            request.Justification.Trim(),
            request.Actor.Trim());

        // The proposal stages no overlay value, so it only needs the revision write. It still runs
        // under the per-security gate and mutation scope so it serializes with approvals that list
        // this security's staged revisions.
        var gate = await AcquireFieldEditGateAsync(request.SecurityId, ct).ConfigureAwait(false);
        SecurityMasterRevisionRecord revision;
        try
        {
            revision = await ExecuteMutationAsync(request.SecurityId, () => _revisions.CreateDraftAsync(
                    request.SecurityId,
                    request.Actor,
                    SecurityMasterIdentifierChange.FieldPath,
                    request.EffectiveAt,
                    payload.Justification,
                    request.FundProfileId,
                    new SecurityMasterRevisionFieldValue(SecurityMasterIdentifierChange.Serialize(payload)),
                    ct), ct)
                .ConfigureAwait(false);
        }
        finally
        {
            gate.Dispose();
        }

        // Only store-issued ids are logged; the change itself (kind, values, dates, proposer) is recorded
        // on the revision, so no request-supplied value reaches the log.
        _logger.LogInformation(
            "Identifier change proposed for {SecurityId} as draft revision {RevisionId}",
            revision.SecurityId, revision.RevisionId);

        var changeEntry = BuildChangeEntry(
            currentVersion,
            eventType: IdentifierChangeProposedEventType,
            actor: request.Actor,
            effectiveFrom: request.EffectiveAt,
            sourceRecordId: payload.CorporateActionId?.ToString("D") ?? payload.EvidenceReference,
            reason: payload.Justification,
            summary: $"Proposed {request.Kind} change {payload.OldValue} -> {payload.NewValue} effective {request.EffectiveAt:O}.",
            changedFields: [SecurityMasterIdentifierChange.FieldPath]);

        return new SecurityMasterEditResultDto(
            request.SecurityId,
            revision.RevisionId,
            currentVersion,
            SecurityMasterRevisionStateDto.Draft,
            changeEntry);
    }

    /// <summary>
    /// The identifier-change path is reserved for <see cref="ProposeIdentifierChangeAsync"/>, which
    /// requires evidence or a corporate-action reference and always requires independent review.
    /// </summary>
    private static void EnsureFieldEditDoesNotTargetIdentifierChangePath(UpdateSecurityFieldRequest request)
    {
        if (SecurityMasterIdentifierChange.IsChangePath(request.FieldPath))
        {
            throw new ArgumentException(
                $"'{SecurityMasterIdentifierChange.FieldPath}' is reserved for governed identifier-change proposals; " +
                "use the identifier-change proposal instead of a field edit.",
                nameof(request));
        }
    }

    /// <summary>The proposer recorded in an identifier-change revision's payload, or null for other revisions.</summary>
    private static string? TryGetIdentifierChangeProposer(SecurityMasterRevisionRecord revision)
    {
        if (!SecurityMasterIdentifierChange.IsChangeRevision(revision))
        {
            return null;
        }

        try
        {
            return SecurityMasterIdentifierChange.Parse(revision.RevisionId, revision.FieldValue).ProposedBy;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}
