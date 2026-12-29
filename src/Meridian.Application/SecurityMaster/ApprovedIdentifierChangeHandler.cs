using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.SecurityMaster;

/// <summary>
/// Published-revision side effect (<c>Order = 7</c>, after the field-edit merge and the historical
/// identifier window, before the projection rebuild): applies an approved identifier-change proposal
/// (<see cref="SecurityMasterIdentifierChange"/>) to the canonical record through
/// <see cref="IGovernedPublicationAmender"/>. The old identifier closes at the proposal's
/// <c>EffectiveAt</c> and the new value opens there with the same primacy and provider, so a primary
/// ticker rename is a primary-identifier rotation the domain accepts and the <c>SecurityId</c> is kept.
/// The amendment's reason names the corporate action or evidence that drove it, so the security's
/// history shows the case.
///
/// <para>Idempotent: a retried publish whose change already landed finds the new identifier opened at
/// <c>EffectiveAt</c> and skips the amendment. A failure leaves the revision Approved and the publish
/// retryable. No-op without a Security Master backend.</para>
/// </summary>
public sealed class ApprovedIdentifierChangeHandler : ISecurityMasterRevisionPublishedHandler, ISecurityMasterCanonicalMergeOutcomeReporter
{
    private readonly ISecurityMasterRevisionStore _revisions;
    private readonly ILogger<ApprovedIdentifierChangeHandler> _logger;
    private readonly ISecurityMasterStore? _projectionStore;
    private readonly IGovernedPublicationAmender? _amender;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, SecurityMasterCanonicalMergeOutcomeDto> _outcomes = new();

    public ApprovedIdentifierChangeHandler(
        ISecurityMasterRevisionStore revisions,
        ILogger<ApprovedIdentifierChangeHandler> logger,
        ISecurityMasterStore? projectionStore = null,
        IGovernedPublicationAmender? amender = null)
    {
        _revisions = revisions ?? throw new ArgumentNullException(nameof(revisions));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _projectionStore = projectionStore;
        _amender = amender;
    }

    /// <summary>After the window handler (6), before the projection rebuild (10).</summary>
    public int Order => 7;

    /// <inheritdoc />
    public SecurityMasterCanonicalMergeOutcomeDto? TakeOutcome(Guid revisionId)
        => _outcomes.TryRemove(revisionId, out var outcome) ? outcome : null;

    public async Task HandleAsync(SecurityMasterRevisionPublishedEvent evt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(evt);
        _outcomes.TryRemove(evt.RevisionId, out _);

        if (_projectionStore is null || _amender is null
            || !evt.ChangedFields.Any(SecurityMasterIdentifierChange.IsChangePath))
        {
            return;
        }

        var revision = await _revisions.GetAsync(evt.RevisionId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"Revision '{evt.RevisionId:D}' was not found while applying its approved identifier change to " +
                $"security '{evt.SecurityId:D}'; the publish can be retried once the revision store is consistent.");
        if (!SecurityMasterIdentifierChange.IsChangeRevision(revision) || !revision.FieldValueRecorded)
        {
            throw new InvalidOperationException(
                $"Revision '{evt.RevisionId:D}' is not a recorded identifier-change proposal.");
        }

        var change = SecurityMasterIdentifierChange.Parse(revision.RevisionId, revision.FieldValue);

        var projection = await _projectionStore.GetProjectionAsync(evt.SecurityId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"Security '{evt.SecurityId:D}' has no canonical projection to apply the approved identifier change to; " +
                "the publish can be retried once the projection store is consistent.");

        // Already applied only when the whole rotation is there: the old identifier closed at
        // EffectiveAt and the new one open from EffectiveAt with the old one's primacy. A new value
        // that is merely present (for example a non-primary historical window) is not the change.
        var alreadyOpened = SecurityMasterIdentifierChange.FindActive(
            projection.Identifiers, change.Kind, change.NewValue, change.Provider, change.EffectiveAt);
        if (alreadyOpened is not null)
        {
            var closedOld = SecurityMasterIdentifierChange.FindClosedAt(
                projection.Identifiers, change.Kind, change.OldValue, change.Provider, change.EffectiveAt);
            if (closedOld is not null
                && alreadyOpened.ValidFrom == change.EffectiveAt
                && alreadyOpened.ValidTo is null
                && alreadyOpened.IsPrimary == closedOld.IsPrimary)
            {
                Record(evt, SecurityMasterCanonicalMergeOutcomeKind.AlreadyCanonical,
                    "The canonical record already carries the approved identifier change.", projection.Version);
                return;
            }

            throw new InvalidOperationException(
                $"Security '{evt.SecurityId:D}' already carries {change.Kind} '{change.NewValue}' at {change.EffectiveAt:O} " +
                "without the approved rotation; the identifier change cannot be applied. Discard it and reconcile the identifiers first.");
        }

        var current = SecurityMasterIdentifierChange.FindActive(
                projection.Identifiers, change.Kind, change.OldValue, change.Provider, change.EffectiveAt)
            ?? throw new InvalidOperationException(
                $"Security '{evt.SecurityId:D}' no longer carries {change.Kind} '{change.OldValue}' at {change.EffectiveAt:O}; " +
                "the approved identifier change cannot be applied. Discard it and propose the change against the current record.");
        if (current.ValidTo is { } endsAt)
        {
            throw new InvalidOperationException(
                $"Security '{evt.SecurityId:D}' {change.Kind} '{change.OldValue}' already ends at {endsAt:O}; replacing it would overlap its " +
                "successor. Discard the approved identifier change and propose it against the current identifier.");
        }

        var replacement = current with
        {
            Value = change.Kind == SecurityIdentifierKind.Ticker ? change.NewValue.ToUpperInvariant() : change.NewValue,
            ValidFrom = change.EffectiveAt,
            ValidTo = null,
            NormalizedValue = null,
            NormalizedProvider = null
        };

        await SecurityMasterIdentifierChange.EnsureAvailableAsync(_projectionStore, evt.SecurityId,
            change.Kind, change.NewValue, change.Provider, change.EffectiveAt, ct).ConfigureAwait(false);

        var amendRequest = new AmendSecurityTermsRequest(
            SecurityId: evt.SecurityId,
            ExpectedVersion: projection.Version,
            CommonTerms: null,
            AssetSpecificTermsPatch: null,
            IdentifiersToAdd: [replacement],
            IdentifiersToExpire: [current with { ValidTo = change.EffectiveAt }],
            EffectiveFrom: change.EffectiveAt,
            SourceSystem: SecurityMasterWriteAuthority.WorkbenchSourceSystem,
            UpdatedBy: evt.Actor,
            SourceRecordId: revision.RevisionId.ToString("D"),
            Reason: SecurityMasterIdentifierChange.AmendmentReason(change));

        var detail = await _amender.AmendApprovedRevisionAsync(amendRequest, ct).ConfigureAwait(false);

        _logger.LogInformation(
            "Applied approved {Kind} change effective {EffectiveAt} (revision {RevisionId}, corporate action {CorporateActionId}) to {SecurityId}; canonical version advanced to {Version}.",
            change.Kind, change.EffectiveAt, evt.RevisionId, change.CorporateActionId, evt.SecurityId, detail.Version);
        Record(evt, SecurityMasterCanonicalMergeOutcomeKind.Merged,
            $"The approved identifier change was applied to the canonical record at version {detail.Version}.",
            detail.Version);
    }

    private void Record(
        SecurityMasterRevisionPublishedEvent evt,
        SecurityMasterCanonicalMergeOutcomeKind outcome,
        string detail,
        long? canonicalVersion = null)
        => _outcomes[evt.RevisionId] = new SecurityMasterCanonicalMergeOutcomeDto(outcome, detail, canonicalVersion);
}
