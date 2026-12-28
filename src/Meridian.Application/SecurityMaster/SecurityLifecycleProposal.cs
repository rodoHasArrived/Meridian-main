using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Storage.SecurityMaster;

namespace Meridian.Application.SecurityMaster;

/// <summary>A version-bound decision. Publish time, not draft time, is the effective instant.</summary>
public sealed record SecurityLifecycleProposal(
    Guid SecurityId, long ExpectedVersion, string Action, string Reason,
    Guid? SurvivorSecurityId = null, long? SurvivorVersion = null,
    SecurityIdentifierKind? IdentifierKind = null, string? IdentifierValue = null,
    string? Provider = null, string? FundProfileId = null, string Actor = "", DateTimeOffset? IdentifierValidFrom = null,
    Guid? ConflictId = null, Guid? OtherSecurityId = null, long? OtherVersion = null)
{
    internal const string Field = "security.lifecycle";
    internal static bool IsPath(string? path) => string.Equals(path?.Trim(), Field, StringComparison.OrdinalIgnoreCase);

    internal static bool IsWithdrawalCandidate(SecurityMasterRevisionRecord revision)
        => SecurityMasterIdentifierChange.IsChangeRevision(revision)
            || IsPath(revision.FieldPath) && Read(revision).Action == "Restore";

    internal const string RestoreConflictMessage =
        "Another active security claims an identifier or alias this restore would reactivate. Verify ownership and resolve the overlap before restoring.";

    internal static async Task<bool> HasRestoreConflictAsync(ISecurityMasterStore store, SecurityProjectionRecord record,
        DateTimeOffset now, CancellationToken ct, bool lockClaims = false)
    {
        // Include the legacy primary and enabled aliases. The retirement date no longer
        // bounds the primary, but the dated assignments retain their individual windows.
        var claims = SecurityMasterConflictDetection.IdentityClaims(record with { EffectiveTo = null })
            .Where(id => (id.ValidTo is null || id.ValidTo > now) && !SecurityIdentifierNormalizer.IsExcludedFromAmbiguityPairing(id.Kind))
            .ToArray();
        if (lockClaims)
        {
            if (store is not ISecurityIdentityClaimGuard guard)
                throw new SecurityMasterWriteRefusedException("Restoration requires transactional identifier ownership checks.");
            await guard.LockIdentityClaimsAsync(record.SecurityId, claims, ct).ConfigureAwait(false);
        }

        foreach (var id in claims)
        {
            var start = id.ValidFrom > now ? id.ValidFrom : now;
            var owners = store is ISecurityIdentityClaimGuard intervals
                ? await intervals.FindOverlappingClaimsAsync(id.Kind, id.Value, id.Provider, start, id.ValidTo, ct).ConfigureAwait(false)
                : await store.FindIdentityClaimsAsync(id.Kind, id.Value, id.Provider, start, ignoreValidityWindow: true, ct).ConfigureAwait(false);
            if (owners.Any(other => other.SecurityId != record.SecurityId && other.IsActive))
                return true;
        }
        return false;
    }

    /// <summary>Summarize the retained proposal without treating its staging time as publication.</summary>
    public static string? DescribeIdentityChange(SecurityMasterRevisionRecord revision)
    {
        try
        {
            if (SecurityMasterIdentifierChange.IsChangeRevision(revision))
            {
                var change = SecurityMasterIdentifierChange.Parse(revision.RevisionId, revision.FieldValue);
                return $"Change {change.Kind} from {change.OldValue} to {change.NewValue}";
            }
            if (!IsPath(revision.FieldPath))
                return null;
            var decision = Read(revision);
            return decision.Action switch
            {
                "Retire" => "Retire security",
                "Restore" => "Restore retired security",
                "Merge" => "Merge duplicate into the reviewed survivor",
                "EndIdentifier" => $"End {decision.IdentifierKind} {decision.IdentifierValue}",
                _ => "Unknown identity proposal"
            };
        }
        catch (Exception error) when (error is InvalidOperationException or JsonException or ArgumentException)
        {
            return "Unreadable identity proposal";
        }
    }

    internal SecurityMasterEventEnvelope? AppliedEvent(IEnumerable<SecurityMasterEventEnvelope> events, Guid revisionId)
    {
        var expectedType = Action switch
        {
            "Merge" or "Retire" => "SecurityDeactivated",
            "Restore" => "SecurityRestored",
            "EndIdentifier" => "TermsAmended",
            _ => throw new InvalidOperationException("Unsupported lifecycle action.")
        };
        return events.SingleOrDefault(row => row.SecurityId == SecurityId && row.StreamVersion == ExpectedVersion + 1
            && row.EventType == expectedType && SecurityMasterEventPayloads.ApprovedRevisionId(row.Metadata) == revisionId);
    }

    internal static SecurityLifecycleProposal Read(SecurityMasterRevisionRecord revision)
    {
        if (!IsPath(revision.FieldPath) || !revision.FieldValueRecorded || revision.FieldValue is null
            || JsonSerializer.Deserialize(revision.FieldValue, SecurityLifecycleJsonContext.Default.SecurityLifecycleProposal) is not { } proposal
            || proposal.SecurityId != revision.SecurityId || string.IsNullOrWhiteSpace(proposal.Actor)
            || !string.Equals(proposal.Actor, revision.DraftedBy, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Lifecycle draft identity is inconsistent.");
        return proposal;
    }

    internal async Task<SecurityIdentifierDto?> ValidateAsync(ISecurityMasterStore store, DateTimeOffset now, CancellationToken ct,
        ISecurityMasterConflictService? conflicts = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(Reason);
        var current = await store.GetProjectionAsync(SecurityId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Security not found.");
        if (ExpectedVersion != current.Version)
            throw new SecurityMasterConcurrencyException(SecurityId, ExpectedVersion, current.Version);
        if (current.Status != (Action == "Restore" ? SecurityStatusDto.Inactive : SecurityStatusDto.Active))
            throw new ArgumentException("The security status does not permit this lifecycle action.");
        if (Action != "Merge" && (SurvivorSecurityId.HasValue || SurvivorVersion.HasValue)
            || Action != "EndIdentifier" && (IdentifierKind.HasValue || IdentifierValue is not null || Provider is not null))
            throw new ArgumentException("Only supply fields belonging to the requested lifecycle action.");
        if (ConflictId.HasValue || OtherSecurityId.HasValue || OtherVersion.HasValue)
        {
            if (Action is not ("Merge" or "EndIdentifier") || OtherSecurityId is not { } otherId
                || otherId == SecurityId || ConflictId is null
                || Action == "Merge" && (SurvivorSecurityId != otherId || SurvivorVersion != OtherVersion))
                throw new ArgumentException("A queue repair requires both reviewed claimants and the exact conflict.");
            var other = await store.GetProjectionAsync(otherId, ct).ConfigureAwait(false);
            if (other is null || OtherVersion != other.Version)
                throw new ArgumentException("The other claimant changed. Refresh the queue.");
            // An open case can be the third or later occurrence of this same pair.
            // Compare its server-derived claim with the two freshly reviewed securities.
            if (conflicts is null)
                throw new InvalidOperationException("The identifier conflict queue is unavailable.");
            var open = await conflicts.GetConflictAsync(ConflictId.Value, ct).ConfigureAwait(false);
            var match = open is { Status: "Open", ConflictKind: SecurityMasterConflictKinds.IdentifierAmbiguity }
                && open.ConflictId == ConflictId
                && Guid.TryParse(open.ValueA, out var left) && Guid.TryParse(open.ValueB, out var right)
                && ((left == SecurityId && right == otherId) || (left == otherId && right == SecurityId))
                ? SecurityMasterConflictDetection.DetectAll([current, other], now)
                    .SingleOrDefault(row => row.FieldPath == open.FieldPath && row.ContestedIdentifier == open.ContestedIdentifier
                        && row.ContestedProvider == open.ContestedProvider)
                : null;
            if (match is null || Action == "EndIdentifier" && (IdentifierKind is not { } kindToEnd
                || match.FieldPath != $"Identifiers.{kindToEnd}" || IdentifierValue is null
                || match.ContestedIdentifier != SecurityIdentifierNormalizer.NormalizeValue(kindToEnd, IdentifierValue)
                || match.ContestedProvider is { } provider && provider != SecurityIdentifierNormalizer.NormalizeProvider(Provider)))
                throw new ArgumentException("The selected identifier no longer matches this conflict. Refresh the queue.");
        }
        switch (Action)
        {
            case "Retire":
                return null;
            case "Restore":
                if (await HasRestoreConflictAsync(store, current, now, ct).ConfigureAwait(false))
                    throw new SecurityMasterWriteRefusedException(RestoreConflictMessage);
                return null;
            case "Merge" when SurvivorSecurityId is { } id && id != SecurityId:
                var survivor = await store.GetProjectionAsync(id, ct).ConfigureAwait(false);
                if (survivor is null || survivor.Status != SecurityStatusDto.Active || survivor.Version != SurvivorVersion
                    || SecurityAssetClassCatalog.Canonicalize(current.AssetClass) != SecurityAssetClassCatalog.Canonicalize(survivor.AssetClass)
                    || !string.Equals(current.Currency, survivor.Currency, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Review the active survivor, version, asset class and currency before merging.");
                return null;
            case "EndIdentifier" when IdentifierKind is { } kind && !string.IsNullOrWhiteSpace(IdentifierValue):
                var matches = current.Identifiers.Where(identifier =>
                    SecurityMasterIdentifierChange.FindActive([identifier], kind, IdentifierValue, Provider, now) is not null).ToArray();
                if (matches.Length != 1 || matches[0].IsPrimary)
                    throw new ArgumentException("Select one active secondary identifier. Rotate a primary identifier with an identifier change.");
                if (IdentifierValidFrom is { } start && start != matches[0].ValidFrom)
                    throw new ArgumentException("The identifier was replaced after review. Stage a new proposal.");
                return matches[0];
            default:
                throw new ArgumentException("Choose Retire, Restore, Merge with a survivor, or EndIdentifier with a kind and value.");
        }
    }
}

[JsonSerializable(typeof(SecurityLifecycleProposal))]
internal sealed partial class SecurityLifecycleJsonContext : JsonSerializerContext;

public sealed partial class SecurityMasterWorkbenchCommandService
{
    private readonly ISecurityMasterRedirectStore? _redirects;

    public async Task<SecurityMasterEditResultDto> ProposeLifecycleAsync(SecurityLifecycleProposal request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var now = DateTimeOffset.UtcNow;
        var identifier = await request.ValidateAsync(_projectionStore ?? throw new InvalidOperationException("Security Master is unavailable."), now, ct, _conflictService)
            .ConfigureAwait(false);
        if (request.Action == "Restore" && _redirects is not null
            && await _redirects.GetAsync(request.SecurityId, ct).ConfigureAwait(false) is not null)
            throw new SecurityMasterWriteRefusedException("A merged security cannot be restored while a redirect exists.");
        request = request with { IdentifierValidFrom = identifier?.ValidFrom, Provider = identifier?.Provider };
        var value = JsonSerializer.Serialize(request, SecurityLifecycleJsonContext.Default.SecurityLifecycleProposal);
        using var gate = await AcquireFieldEditGateAsync(request.SecurityId, ct).ConfigureAwait(false);
        var revision = await ExecuteMutationAsync(request.SecurityId, () => _revisions.CreateDraftAsync(
            request.SecurityId, request.Actor, SecurityLifecycleProposal.Field, now,
            request.Reason, request.FundProfileId, new SecurityMasterRevisionFieldValue(value), ct), ct).ConfigureAwait(false);
        var entry = BuildChangeEntry(request.ExpectedVersion, "lifecycle-proposed", request.Actor, now,
            revision.RevisionId.ToString("D"), request.Reason, $"Proposed {request.Action} for {request.SecurityId:D}.",
            [SecurityLifecycleProposal.Field]);
        return new(request.SecurityId, revision.RevisionId, request.ExpectedVersion, SecurityMasterRevisionStateDto.Draft, entry);
    }
}

/// <summary>Only the retained, independently reviewed payload can reach the internal lifecycle methods.</summary>
public sealed class ApprovedSecurityLifecycleHandler(
    ISecurityMasterRevisionStore revisions,
    ISecurityMasterService? service = null,
    ISecurityMasterStore? store = null,
    ISecurityMasterRedirectStore? redirects = null,
    SecurityMasterMergeService? merges = null,
    ISecurityMasterConflictService? conflicts = null) : ISecurityMasterRevisionPublishedHandler, ISecurityMasterCanonicalMergeOutcomeReporter
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, SecurityMasterCanonicalMergeOutcomeDto> _outcomes = new();
    public int Order => 8;
    public SecurityMasterCanonicalMergeOutcomeDto? TakeOutcome(Guid revisionId) =>
        _outcomes.TryRemove(revisionId, out var outcome) ? outcome : null;

    public async Task HandleAsync(SecurityMasterRevisionPublishedEvent evt, CancellationToken ct = default)
    {
        if (!evt.ChangedFields.Any(SecurityLifecycleProposal.IsPath))
            return;
        _outcomes.TryRemove(evt.RevisionId, out _);
        if (service is not SecurityMasterService canonical || store is null || redirects is not PostgresSecurityMasterRedirectStore postgres)
            throw new InvalidOperationException("Lifecycle publication requires the canonical PostgreSQL Security Master.");
        var revision = await revisions.GetAsync(evt.RevisionId, ct).ConfigureAwait(false);
        if (revision is null || revision.SecurityId != evt.SecurityId
            || revision.State is not (SecurityMasterRevisionStateDto.Approved or SecurityMasterRevisionStateDto.Published)
            || !SecurityLifecycleProposal.IsPath(revision.FieldPath))
            throw new InvalidOperationException("An approved lifecycle proposal for this security is required.");
        var request = SecurityLifecycleProposal.Read(revision);
        var current = await store.GetProjectionAsync(evt.SecurityId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The reviewed security no longer exists.");
        var sourceId = evt.RevisionId.ToString("D");
        if (current.Version > request.ExpectedVersion
            && await canonical.HasAppliedLifecycleAsync(request, evt.RevisionId, ct).ConfigureAwait(false))
        {
            _outcomes[evt.RevisionId] = new(SecurityMasterCanonicalMergeOutcomeKind.AlreadyCanonical, "Already applied.", request.ExpectedVersion + 1);
            return;
        }
        if (revision.State != SecurityMasterRevisionStateDto.Approved || revision.WorkflowId is null
            || string.IsNullOrWhiteSpace(revision.SubmittedBy) || string.IsNullOrWhiteSpace(revision.Actor)
            || string.Equals(revision.Actor.Trim(), revision.DraftedBy?.Trim(), StringComparison.OrdinalIgnoreCase)
            || string.Equals(revision.Actor.Trim(), revision.SubmittedBy.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Lifecycle changes require independent approval through a bound workflow.");
        var now = evt.EffectiveFrom;
        if (now > DateTimeOffset.UtcNow || now < revision.CreatedAt)
            throw new SecurityMasterWriteRefusedException("Lifecycle publication must take effect at or after drafting and cannot be scheduled.");
        var identifier = await request.ValidateAsync(store, now, ct, conflicts).ConfigureAwait(false);
        const string source = SecurityMasterWriteAuthority.WorkbenchSourceSystem;
        switch (request.Action)
        {
            case "Merge":
                await (merges ?? throw new InvalidOperationException("Merge service unavailable.")).MergeCoreAsync(
                    new(evt.SecurityId, request.SurvivorSecurityId!.Value, current.Version, evt.Actor, request.Reason),
                    evt.RevisionId, request.SurvivorVersion, now, ct).ConfigureAwait(false);
                break;
            case "Retire":
                await canonical.DeactivateCoreAsync(new(evt.SecurityId, current.Version, now, source, evt.Actor, sourceId, request.Reason),
                    evt.RevisionId, ct).ConfigureAwait(false);
                break;
            case "Restore":
                await postgres.ExecuteMergeAsync(evt.SecurityId, evt.SecurityId, async () =>
                {
                    if (await postgres.GetAsync(evt.SecurityId, ct).ConfigureAwait(false) is not null)
                        throw new SecurityMasterWriteRefusedException("A merged security cannot be restored while a redirect exists.");
                    await canonical.RestoreApprovedAsync(request, evt, ct).ConfigureAwait(false);
                    return true;
                }, ct).ConfigureAwait(false);
                break;
            case "EndIdentifier":
                await ((IGovernedPublicationAmender)canonical).AmendApprovedRevisionAsync(
                    new(evt.SecurityId, current.Version, null, null, [], [identifier! with { ValidTo = now }],
                        now, source, evt.Actor, sourceId, request.Reason), ct).ConfigureAwait(false);
                break;
            default:
                throw new InvalidOperationException("Unsupported lifecycle action.");
        }
        _outcomes[evt.RevisionId] = new(SecurityMasterCanonicalMergeOutcomeKind.Merged, $"Applied {request.Action}.", current.Version + 1);
    }
}
