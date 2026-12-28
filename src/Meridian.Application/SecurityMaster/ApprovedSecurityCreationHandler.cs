using System.Text.Json;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.SecurityMaster;

/// <summary>
/// Published-revision side effect (<c>Order = 4</c>, before every handler that needs the canonical
/// record): creates the security an approved creation proposal staged
/// (<see cref="SecurityMasterSecurityCreation"/>) through
/// <see cref="IGovernedPublicationAmender.CreateApprovedRevisionAsync"/>, recording the revision as the
/// create's source (Security Master review Priority 3).
///
/// <para>Idempotent: a retried publish finds the security already created by this revision and skips the
/// create. A security created by anything else under the same id is refused, leaving the revision
/// Approved. No-op without a Security Master backend.</para>
/// </summary>
public sealed class ApprovedSecurityCreationHandler : ISecurityMasterRevisionPublishedHandler, ISecurityMasterCanonicalMergeOutcomeReporter
{
    private readonly ISecurityMasterRevisionStore _revisions;
    private readonly ILogger<ApprovedSecurityCreationHandler> _logger;
    private readonly ISecurityMasterStore? _projectionStore;
    private readonly IGovernedPublicationAmender? _amender;
    private readonly ISecurityMasterEventStore? _events;
    private readonly ISecurityMasterCreateValidator? _validator;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, SecurityMasterCanonicalMergeOutcomeDto> _outcomes = new();

    public ApprovedSecurityCreationHandler(
        ISecurityMasterRevisionStore revisions,
        ILogger<ApprovedSecurityCreationHandler> logger,
        ISecurityMasterStore? projectionStore = null,
        IGovernedPublicationAmender? amender = null,
        ISecurityMasterEventStore? events = null,
        ISecurityMasterCreateValidator? validator = null)
    {
        _revisions = revisions ?? throw new ArgumentNullException(nameof(revisions));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _projectionStore = projectionStore;
        _amender = amender;
        _events = events;
        _validator = validator;
    }

    /// <summary>Before the field-edit merge (5) and every later handler, which need the record to exist.</summary>
    public int Order => 4;

    /// <inheritdoc />
    public SecurityMasterCanonicalMergeOutcomeDto? TakeOutcome(Guid revisionId)
        => _outcomes.TryRemove(revisionId, out var outcome) ? outcome : null;

    public async Task HandleAsync(SecurityMasterRevisionPublishedEvent evt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(evt);
        _outcomes.TryRemove(evt.RevisionId, out _);

        if (_projectionStore is null || _amender is null
            || !evt.ChangedFields.Any(SecurityMasterSecurityCreation.IsCreationPath))
        {
            return;
        }

        var revision = await _revisions.GetAsync(evt.RevisionId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"Revision '{evt.RevisionId:D}' was not found while creating security '{evt.SecurityId:D}'; " +
                "the publish can be retried once the revision store is consistent.");
        if (!SecurityMasterSecurityCreation.IsCreationRevision(revision) || !revision.FieldValueRecorded)
        {
            throw new InvalidOperationException($"Revision '{evt.RevisionId:D}' is not a recorded security creation proposal.");
        }

        var payload = SecurityMasterSecurityCreation.Parse(revision.RevisionId, revision.FieldValue);
        var revisionId = revision.RevisionId.ToString("D");

        var existing = await _projectionStore.GetProjectionAsync(evt.SecurityId, ct).ConfigureAwait(false);
        if (existing is not null)
        {
            // A later amendment replaces the projection's provenance. Verify the original
            // creation, so a retry can still finalize its own decision on version one.
            var createdByRevision = _events is null
                ? existing.Version == 1 && CreatedBy(existing, revisionId)
                : (await _events.LoadAsync(evt.SecurityId, ct).ConfigureAwait(false)).Any(e =>
                    e.SecurityId == evt.SecurityId && e.StreamVersion == 1 && e.EventType == "SecurityCreated"
                    && SecurityMasterWriteAuthority.BelongsToRevision(e, evt.RevisionId));
            if (createdByRevision)
            {
                Record(evt, SecurityMasterCanonicalMergeOutcomeKind.AlreadyCanonical,
                    "The approved security was already created by this revision.", 1);
                return;
            }

            throw new InvalidOperationException(
                $"Security '{evt.SecurityId:D}' was created by another write since the proposal; the approved creation " +
                "cannot be applied. Discard it.");
        }

        // Also covers individual publication from the workbench. An earlier successful create
        // is recovered above using the original revision marker, never recreated on retry.
        if (revision.ImportMember is not null)
            await SecurityImportValidation.EnsureEligibleAsync(_projectionStore, _validator, payload.Security, revision.ImportMember, ct).ConfigureAwait(false);

        var detail = await _amender.CreateApprovedRevisionAsync(payload.Security with
        {
            SecurityId = evt.SecurityId,
            SourceSystem = SecurityMasterWriteAuthority.WorkbenchSourceSystem,
            SourceRecordId = revisionId,
            UpdatedBy = evt.Actor,
            Reason = payload.EvidenceReference is null
                ? payload.Justification
                : $"{payload.Justification} [evidence: {payload.EvidenceReference}]"
        }, ct).ConfigureAwait(false);

        _logger.LogInformation(
            "Created approved security {SecurityId} from revision {RevisionId}",
            detail.SecurityId, evt.RevisionId);
        Record(evt, SecurityMasterCanonicalMergeOutcomeKind.Merged,
            $"The approved security was created at version {detail.Version}.", detail.Version);
    }

    private static bool CreatedBy(SecurityProjectionRecord projection, string revisionId)
        => projection.Provenance.ValueKind == JsonValueKind.Object
            && projection.Provenance.TryGetProperty("sourceRecordId", out var source)
            && source.ValueKind == JsonValueKind.String
            && string.Equals(source.GetString(), revisionId, StringComparison.OrdinalIgnoreCase);

    private void Record(
        SecurityMasterRevisionPublishedEvent evt,
        SecurityMasterCanonicalMergeOutcomeKind outcome,
        string detail,
        long? canonicalVersion = null)
        => _outcomes[evt.RevisionId] = new SecurityMasterCanonicalMergeOutcomeDto(outcome, detail, canonicalVersion);
}
