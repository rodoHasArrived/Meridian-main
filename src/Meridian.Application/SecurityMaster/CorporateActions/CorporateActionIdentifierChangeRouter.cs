using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.SecurityMaster.CorporateActions;

/// <summary>What happened to one identifier a corporate action announced a change for.</summary>
public enum CorporateActionIdentifierChangeRouteOutcome
{
    /// <summary>A Draft identifier-change proposal was opened for an operator to review.</summary>
    Proposed,

    /// <summary>A proposal for this corporate action and identifier kind already exists.</summary>
    AlreadyProposed,

    /// <summary>The canonical record already carries the new identifier at the change date.</summary>
    AlreadyCanonical,

    /// <summary>The proposal could not be opened; <c>Detail</c> says why. An operator can propose it by hand.</summary>
    Refused
}

/// <summary>The routing result for one identifier kind of a corporate action.</summary>
public sealed record CorporateActionIdentifierChangeRoute(
    SecurityIdentifierKind Kind,
    string? OldValue,
    string NewValue,
    CorporateActionIdentifierChangeRouteOutcome Outcome,
    Guid? RevisionId,
    string Detail);

/// <summary>
/// Routes an accepted SymbolChange or NameChange corporate action to the governed identifier-change
/// workflow (Security Master review Priority 2 step 2). Acceptance records the fact; this opens a Draft
/// <see cref="SecurityMasterIdentifierChange"/> proposal per announced successor identifier
/// (<c>successorSymbol</c>, <c>successorCusip</c>, <c>successorIsin</c>) carrying the corporate-action
/// id. Nothing changes on the security until an independent operator approves and publishes the
/// proposal; the acceptor is recorded as the proposer, so they cannot approve it themselves.
///
/// <para>A change that names a different successor security (<c>NewSecurityId</c>) is an exchange,
/// which the accounting projection handles, so it is not routed. Routing is idempotent: an existing
/// proposal for the same corporate action and identifier kind (in any state but Rejected) is reused,
/// so it is safe to route again when an acceptance is replayed.</para>
/// </summary>
public sealed class CorporateActionIdentifierChangeRouter
{
    private static readonly (SecurityIdentifierKind Kind, string SourceKey, string SuccessorKey)[] RoutedIdentifiers =
    [
        (SecurityIdentifierKind.Ticker, CorporateActionPayloads.SourceSymbol, CorporateActionPayloads.SuccessorSymbol),
        (SecurityIdentifierKind.Cusip, CorporateActionPayloads.SourceCusip, CorporateActionPayloads.SuccessorCusip),
        (SecurityIdentifierKind.Isin, CorporateActionPayloads.SourceIsin, CorporateActionPayloads.SuccessorIsin)
    ];

    private readonly ISecurityMasterWorkbenchCommandService _workbench;
    private readonly ISecurityMasterRevisionStore _revisions;
    private readonly ISecurityMasterStore _projectionStore;
    private readonly ILogger<CorporateActionIdentifierChangeRouter> _logger;

    public CorporateActionIdentifierChangeRouter(
        ISecurityMasterWorkbenchCommandService workbench,
        ISecurityMasterRevisionStore revisions,
        ISecurityMasterStore projectionStore,
        ILogger<CorporateActionIdentifierChangeRouter> logger)
    {
        _workbench = workbench ?? throw new ArgumentNullException(nameof(workbench));
        _revisions = revisions ?? throw new ArgumentNullException(nameof(revisions));
        _projectionStore = projectionStore ?? throw new ArgumentNullException(nameof(projectionStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>True when <paramref name="action"/> announces an identifier change on the same security.</summary>
    public static bool IsRoutable(CorporateActionDto action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (!CorporateActionTypeDescriptorCatalog.TryNormalize(action.EventType, out var descriptor)
            || descriptor.CanonicalName is not (CorporateActionEventTypes.SymbolChange or CorporateActionEventTypes.NameChange))
        {
            return false;
        }

        if (string.Equals(action.LifecycleState, CorporateActionLifecycleStates.Cancelled, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (action.NewSecurityId is { } successor && successor != Guid.Empty && successor != action.SecurityId)
        {
            return false;
        }

        return RoutedIdentifiers.Any(entry =>
            !string.IsNullOrWhiteSpace(CorporateActionPayloads.ReadString(action.Payload, entry.SuccessorKey)));
    }

    /// <summary>
    /// Opens a Draft identifier-change proposal for each successor identifier the accepted
    /// <paramref name="action"/> announces. <paramref name="actor"/> is the operator who accepted it.
    /// </summary>
    public async Task<IReadOnlyList<CorporateActionIdentifierChangeRoute>> RouteAsync(
        CorporateActionDto action, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        if (!IsRoutable(action))
        {
            return [];
        }

        var projection = await _projectionStore.GetProjectionAsync(action.SecurityId, ct).ConfigureAwait(false);
        if (projection is null)
        {
            _logger.LogWarning(
                "Corporate action {CorporateActionId} announces an identifier change for {SecurityId}, which has no canonical record; no proposal was opened.",
                action.CorpActId, action.SecurityId);
            return [];
        }

        var effectiveAt = new DateTimeOffset(action.ExDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var existing = await _revisions.ListBySecurityAsync(action.SecurityId, ct).ConfigureAwait(false);
        var routes = new List<CorporateActionIdentifierChangeRoute>();

        foreach (var (kind, sourceKey, successorKey) in RoutedIdentifiers)
        {
            var newValue = CorporateActionPayloads.ReadString(action.Payload, successorKey)?.Trim();
            if (string.IsNullOrWhiteSpace(newValue))
            {
                continue;
            }

            var route = await RouteOneAsync(
                    action, actor, projection, existing, effectiveAt, kind,
                    CorporateActionPayloads.ReadString(action.Payload, sourceKey)?.Trim(), newValue, ct)
                .ConfigureAwait(false);
            routes.Add(route);

            if (route.Outcome == CorporateActionIdentifierChangeRouteOutcome.Refused)
            {
                _logger.LogWarning(
                    "Corporate action {CorporateActionId} {Kind} change for {SecurityId} was not routed to a proposal: {Detail}",
                    action.CorpActId, kind, action.SecurityId, route.Detail);
            }
            else
            {
                _logger.LogInformation(
                    "Corporate action {CorporateActionId} {Kind} change for {SecurityId} routed: {Outcome} (revision {RevisionId})",
                    action.CorpActId, kind, action.SecurityId, route.Outcome, route.RevisionId);
            }
        }

        return routes;
    }

    private async Task<CorporateActionIdentifierChangeRoute> RouteOneAsync(
        CorporateActionDto action,
        string actor,
        SecurityProjectionRecord projection,
        IReadOnlyList<SecurityMasterRevisionRecord> existing,
        DateTimeOffset effectiveAt,
        SecurityIdentifierKind kind,
        string? declaredOldValue,
        string newValue,
        CancellationToken ct)
    {
        var prior = existing.FirstOrDefault(revision =>
            revision.State != SecurityMasterRevisionStateDto.Rejected
            && ProposalFor(revision) is { } payload
            && payload.Kind == kind
            && payload.CorporateActionId == action.CorpActId);
        if (prior is not null)
        {
            return new(kind, declaredOldValue, newValue, CorporateActionIdentifierChangeRouteOutcome.AlreadyProposed,
                prior.RevisionId, $"Revision {prior.RevisionId:D} already proposes this change ({prior.State}).");
        }

        if (SecurityMasterIdentifierChange.FindActive(projection.Identifiers, kind, newValue, null, effectiveAt) is { } present)
        {
            // Already applied only when the new value opened at the change instant and, when the old value
            // is named, the old value closed there; otherwise it is present some other way (for example a
            // non-primary historical window) and needs an operator.
            var replaced = present.ValidFrom == effectiveAt
                && (string.IsNullOrWhiteSpace(declaredOldValue)
                    || SecurityMasterIdentifierChange.FindClosedAt(projection.Identifiers, kind, declaredOldValue, null, effectiveAt) is not null);
            return replaced
                ? new(kind, declaredOldValue, newValue, CorporateActionIdentifierChangeRouteOutcome.AlreadyCanonical,
                    null, $"The security already carries {kind} '{newValue}' from {effectiveAt:O}.")
                : new(kind, declaredOldValue, newValue, CorporateActionIdentifierChangeRouteOutcome.Refused,
                    null, $"The security already carries {kind} '{newValue}' at {effectiveAt:O} without the announced change; reconcile it before proposing.");
        }

        var oldValue = declaredOldValue;
        if (string.IsNullOrWhiteSpace(oldValue))
        {
            // The provider did not name the old value: use the security's identifier of this kind in
            // force at the change date, preferring the primary one.
            oldValue = projection.Identifiers
                .Where(identifier => identifier.Kind == kind
                    && identifier.ValidFrom <= effectiveAt
                    && (identifier.ValidTo is null || identifier.ValidTo > effectiveAt))
                .OrderByDescending(identifier => identifier.IsPrimary)
                .Select(identifier => identifier.Value)
                .FirstOrDefault();
            if (oldValue is null)
            {
                return new(kind, null, newValue, CorporateActionIdentifierChangeRouteOutcome.Refused, null,
                    $"The security has no {kind} in force at {effectiveAt:O} to change.");
            }
        }

        try
        {
            var proposed = await _workbench.ProposeIdentifierChangeAsync(
                    new ProposeSecurityIdentifierChangeRequest(
                        SecurityId: action.SecurityId,
                        ExpectedVersion: projection.Version,
                        Kind: kind,
                        OldValue: oldValue,
                        NewValue: newValue,
                        Provider: null,
                        EffectiveAt: effectiveAt,
                        EvidenceReference: null,
                        CorporateActionId: action.CorpActId,
                        Justification: $"{action.EventType} corporate action {action.CorpActId:D} effective {action.ExDate:yyyy-MM-dd}: {kind} {oldValue} -> {newValue}.",
                        Actor: actor),
                    ct)
                .ConfigureAwait(false);
            return new(kind, oldValue, newValue, CorporateActionIdentifierChangeRouteOutcome.Proposed,
                proposed.RevisionId, "Opened a Draft identifier-change proposal for independent review.");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or SecurityMasterConcurrencyException)
        {
            // A refused proposal (old identifier not in force, stale version, unknown security) is
            // reported, not thrown: acceptance has already committed the corporate-action fact.
            return new(kind, oldValue, newValue, CorporateActionIdentifierChangeRouteOutcome.Refused, null, ex.Message);
        }
    }

    private static SecurityMasterIdentifierChangePayload? ProposalFor(SecurityMasterRevisionRecord revision)
    {
        if (!SecurityMasterIdentifierChange.IsChangeRevision(revision))
        {
            return null;
        }

        try
        {
            return SecurityMasterIdentifierChange.Parse(revision.RevisionId, revision.FieldValue);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}
