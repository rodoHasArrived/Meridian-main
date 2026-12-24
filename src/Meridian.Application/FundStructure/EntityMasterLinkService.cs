using Meridian.Contracts.EntityMaster;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Services;
using Meridian.Contracts.Tenancy;
using Meridian.Storage.FundStructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Application.FundStructure;

/// <summary>
/// ADR-033 stage 2: links fund-structure legal entities to the entity master and reconciles the two timelines
/// as the adoption plan states. Identity is shared, lifecycle is not:
/// <list type="bullet">
/// <item>A link (<c>MasterEntityId</c>) is an explicit, audited operator action with a reason and evidence,
/// retained append-only and recorded on the legal entity's lifecycle events. It is never inferred from a name.</item>
/// <item>A retained <c>Merged</c> lifecycle state with a successor proposes, and does not apply, an entity-master
/// parent link; a second operator confirms it. Under an independent-review requirement (the Institutional
/// governance profile, as for governed Security Master revisions) the confirmer must also differ from whoever
/// recorded the merger and the two links.</item>
/// <item>A fund-structure parent change writes nothing to the entity master; a divergence report lists where
/// the ownership tree and the legal-parent tree disagree.</item>
/// </list>
/// No accounting path calls this service, and nothing here takes a lifecycle read lease or posts.
/// </summary>
public sealed class EntityMasterLinkService
{
    private readonly IFundStructureService _structure;
    private readonly IEntityLifecycleStore _lifecycle;
    private readonly IEntityMasterLinkStore _links;
    private readonly IEntityMasterStore _entityMaster;
    private readonly IFundScopeTenantAccessor _tenants;
    private readonly Func<bool> _requireIndependentReview;
    private readonly TimeProvider _clock;
    private readonly ILogger<EntityMasterLinkService> _logger;

    public EntityMasterLinkService(
        IFundStructureService structure,
        IEntityLifecycleStore lifecycle,
        IEntityMasterLinkStore links,
        IEntityMasterStore entityMaster,
        IFundScopeTenantAccessor tenants,
        Func<bool>? requireIndependentReview = null,
        TimeProvider? timeProvider = null,
        ILogger<EntityMasterLinkService>? logger = null)
    {
        _structure = structure ?? throw new ArgumentNullException(nameof(structure));
        _lifecycle = lifecycle ?? throw new ArgumentNullException(nameof(lifecycle));
        _links = links ?? throw new ArgumentNullException(nameof(links));
        _entityMaster = entityMaster ?? throw new ArgumentNullException(nameof(entityMaster));
        _tenants = tenants ?? throw new ArgumentNullException(nameof(tenants));
        _requireIndependentReview = requireIndependentReview ?? (static () => false);
        _clock = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger<EntityMasterLinkService>.Instance;
    }

    /// <summary>The entity's current link and full history.</summary>
    public async Task<FundStructureEntityMasterLinkViewDto> GetLinkAsync(Guid entityId, CancellationToken ct = default)
    {
        var tenant = Tenant();
        await RequireEntityAsync(entityId, ct).ConfigureAwait(false);
        var history = await _links.GetLinkHistoryAsync(tenant, entityId, ct).ConfigureAwait(false);
        return new FundStructureEntityMasterLinkViewDto(entityId, history.LastOrDefault(), history);
    }

    /// <summary>
    /// Links (or, with a null master entity, unlinks) a legal entity at the expected version. The master entity
    /// must exist, and one master entity is linked to at most one legal entity per tenant. An identical retry
    /// returns the retained version and repairs its lifecycle event.
    /// </summary>
    public async Task<FundStructureEntityMasterLinkDto> LinkAsync(Guid entityId, LinkFundStructureEntityToMasterRequestDto request, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var tenant = Tenant();
        var who = RequireActor(actor);
        var reason = Required(request.Reason, "A reason is required to change an entity-master link.");
        var evidence = Required(request.EvidenceReference, "Retained evidence is required to change an entity-master link.");
        if (request.MasterEntityId == Guid.Empty)
            throw new ArgumentException("A master entity id cannot be the empty id.", nameof(request));
        var entity = await RequireEntityAsync(entityId, ct).ConfigureAwait(false);

        var history = await _links.GetLinkHistoryAsync(tenant, entityId, ct).ConfigureAwait(false);
        var current = history.LastOrDefault();
        if (current is not null && current.Version == request.ExpectedVersion + 1 && current.MasterEntityId == request.MasterEntityId
            && current.Reason == reason && current.EvidenceReference == evidence && current.RecordedBy == who)
        {
            await RecordLifecycleEventAsync(entity, current, ct).ConfigureAwait(false);
            return current;
        }

        if ((current?.Version ?? 0) != request.ExpectedVersion)
            throw new InvalidOperationException("The entity-master link changed since it was read. Reload it before acting.");
        if (current?.MasterEntityId == request.MasterEntityId)
            throw new InvalidOperationException(request.MasterEntityId is null
                ? "The legal entity is not linked to the entity master."
                : "The legal entity is already linked to that master entity.");

        if (request.MasterEntityId is { } masterId)
        {
            if (await _entityMaster.GetEntityAsync(masterId, ct).ConfigureAwait(false) is null)
                throw new InvalidOperationException("The master entity was not found in the entity master.");
            var other = (await _links.ListCurrentLinksAsync(tenant, ct).ConfigureAwait(false))
                .FirstOrDefault(link => link.MasterEntityId == masterId && link.FundStructureEntityId != entityId);
            if (other is not null)
                throw new InvalidOperationException("That master entity is already linked to another legal entity in this tenant.");
        }

        var version = request.ExpectedVersion + 1;
        var next = new FundStructureEntityMasterLinkDto(tenant, entityId, version, request.MasterEntityId, reason, evidence, who,
            _clock.GetUtcNow(), DeterministicId($"entity-master-link:{tenant}:{entityId:D}:{version}"));
        var retained = await _links.AppendLinkAsync(next, request.ExpectedVersion, ct).ConfigureAwait(false);
        await RecordLifecycleEventAsync(entity, retained, ct).ConfigureAwait(false);
        _logger.LogInformation(
            "Recorded entity-master link version {Version} for legal entity {EntityId}: master entity {MasterEntityId}.",
            retained.Version,
            retained.FundStructureEntityId,
            retained.MasterEntityId);
        return retained;
    }

    /// <summary>The tenant's proposals, latest version of each.</summary>
    public async Task<IReadOnlyList<EntityMasterLinkProposalDto>> ListProposalsAsync(CancellationToken ct = default)
        => await _links.ListProposalsAsync(Tenant(), ct).ConfigureAwait(false);

    /// <summary>
    /// Derives a proposal from the entity's retained lifecycle: its latest <c>Merged</c> state with a successor
    /// proposes the successor's master entity as the merged entity's legal parent from the merger's effective
    /// date. Both entities must be linked. Nothing is applied. Asking again for the same retained merger returns
    /// the existing proposal.
    /// </summary>
    public async Task<EntityMasterLinkProposalDto> ProposeFromMergerAsync(Guid entityId, string actor, CancellationToken ct = default)
    {
        var tenant = Tenant();
        var who = RequireActor(actor);
        await RequireEntityAsync(entityId, ct).ConfigureAwait(false);
        var revision = await _lifecycle.GetLatestAsync(tenant, entityId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The legal entity has no retained lifecycle history.");
        var merger = revision.Timeline.LastOrDefault(state => state.Status == LegalEntityLifecycleStatusDto.Merged && state.SuccessorEntityId.HasValue)
            ?? throw new InvalidOperationException("The retained lifecycle records no merger with a successor.");
        var successorId = merger.SuccessorEntityId!.Value;
        var subject = await CurrentMasterAsync(tenant, entityId, "merged entity", ct).ConfigureAwait(false);
        var parent = await CurrentMasterAsync(tenant, successorId, "successor", ct).ConfigureAwait(false);
        var validFrom = DateOnly.FromDateTime(merger.EffectiveFrom.UtcDateTime);

        var existing = (await _links.ListProposalsAsync(tenant, ct).ConfigureAwait(false)).FirstOrDefault(item =>
            item.FundStructureEntityId == entityId && item.SuccessorFundStructureEntityId == successorId
            && item.SubjectMasterEntityId == subject && item.ProposedParentMasterEntityId == parent
            && item.LifecycleRevision == revision.Revision && item.LifecycleContentHash == revision.ContentHash
            && item.Status != EntityMasterLinkProposalStatusDto.Rejected);
        if (existing is not null)
            return existing;

        await RequireNoHierarchyCycleAsync(subject, parent, validFrom, ct).ConfigureAwait(false);
        var currentParent = await _entityMaster.GetParentAsync(subject, validFrom, ct).ConfigureAwait(false);
        if (currentParent?.ParentEntityId == parent)
            throw new InvalidOperationException("The entity master already records the successor as the merged entity's parent on that date.");
        // The entity master cannot replace a parent link from its own start date, so such a proposal could never be confirmed.
        if (currentParent is not null && currentParent.ValidFrom >= validFrom)
            throw new InvalidOperationException("The entity master already records another parent for the merged entity from that date. Set the correct parent in the entity master from a later date.");

        var proposal = new EntityMasterLinkProposalDto(tenant, Guid.NewGuid(), 1, EntityMasterLinkProposalKindDto.MergerSuccessorParent,
            EntityMasterLinkProposalStatusDto.Proposed, entityId, successorId, revision.Revision, revision.ContentHash, revision.RecordedBy,
            subject, parent, validFrom, _requireIndependentReview(), who, _clock.GetUtcNow());
        var retained = await _links.AppendProposalAsync(proposal, 0, ct).ConfigureAwait(false);
        _logger.LogInformation(
            "Proposed entity-master parent link for merged legal entity {EntityId} to successor {SuccessorEntityId} from {ValidFrom} as proposal {ProposalId}.",
            entityId,
            successorId,
            validFrom,
            retained.ProposalId);
        return retained;
    }

    /// <summary>
    /// Confirms a proposal at the expected version and applies it to the entity master. The proposer never
    /// confirms; under an independent-review requirement neither does whoever recorded the merger or either
    /// link. Refused once the merger's lifecycle or either link has moved. A retry after the entity master was
    /// updated does not apply the link twice.
    /// </summary>
    public async Task<EntityMasterLinkProposalDto> ConfirmAsync(Guid proposalId, DecideEntityMasterLinkProposalRequestDto request, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var tenant = Tenant();
        var who = RequireActor(actor);
        var reason = Required(request.Reason, "A reason is required to confirm an entity-master link proposal.");
        var proposal = await RequireProposalAsync(tenant, proposalId, ct).ConfigureAwait(false);
        if (IsRetry(proposal, request, who, reason, EntityMasterLinkProposalStatusDto.Confirmed))
            return proposal;
        RequireDecidable(proposal, request.ExpectedVersion);
        await RequireEntityAsync(proposal.FundStructureEntityId, ct).ConfigureAwait(false);
        if (Same(who, proposal.ProposedBy))
            throw new InvalidOperationException("The proposer cannot confirm their own entity-master link proposal.");

        var subjectLink = (await _links.GetLinkHistoryAsync(tenant, proposal.FundStructureEntityId, ct).ConfigureAwait(false)).LastOrDefault();
        var parentLink = (await _links.GetLinkHistoryAsync(tenant, proposal.SuccessorFundStructureEntityId, ct).ConfigureAwait(false)).LastOrDefault();
        if (proposal.IndependentReviewRequired || _requireIndependentReview())
        {
            // A later revision re-records the whole timeline, so everyone who recorded this merger counts, not just the latest.
            var mergerRecorders = (await _lifecycle.GetHistoryAsync(tenant, proposal.FundStructureEntityId, ct).ConfigureAwait(false))
                .Where(item => item.Timeline.Any(state => state.Status == LegalEntityLifecycleStatusDto.Merged
                    && state.SuccessorEntityId == proposal.SuccessorFundStructureEntityId))
                .Select(static item => (string?)item.RecordedBy);
            var makers = mergerRecorders.Concat([proposal.LifecycleRecordedBy, subjectLink?.RecordedBy, parentLink?.RecordedBy]);
            if (makers.Any(maker => Same(who, maker)))
                throw new InvalidOperationException(
                    "Independent review is required: the confirmer must differ from whoever recorded the merger and the entity-master links.");
        }

        var revision = await _lifecycle.GetLatestAsync(tenant, proposal.FundStructureEntityId, ct).ConfigureAwait(false);
        if (revision is null || revision.Revision != proposal.LifecycleRevision || revision.ContentHash != proposal.LifecycleContentHash)
            throw new InvalidOperationException("The merged entity's lifecycle changed since the proposal. Propose again from the current history.");
        if (subjectLink?.MasterEntityId != proposal.SubjectMasterEntityId || parentLink?.MasterEntityId != proposal.ProposedParentMasterEntityId)
            throw new InvalidOperationException("An entity-master link changed since the proposal. Propose again from the current links.");

        var applied = await _entityMaster.GetParentAsync(proposal.SubjectMasterEntityId, proposal.ValidFrom, ct).ConfigureAwait(false);
        if (!IsApplied(applied, proposal))
        {
            await RequireNoHierarchyCycleAsync(proposal.SubjectMasterEntityId, proposal.ProposedParentMasterEntityId, proposal.ValidFrom, ct).ConfigureAwait(false);
            await _entityMaster.SetParentAsync(proposal.SubjectMasterEntityId, proposal.ProposedParentMasterEntityId, proposal.ValidFrom, who, ct).ConfigureAwait(false);
        }

        var confirmed = await _links.AppendProposalAsync(Decide(proposal, EntityMasterLinkProposalStatusDto.Confirmed, who, reason),
            proposal.Version, ct).ConfigureAwait(false);
        _logger.LogInformation(
            "Confirmed entity-master link proposal {ProposalId}: master entity {SubjectMasterEntityId} has parent {ParentMasterEntityId} from {ValidFrom}.",
            confirmed.ProposalId,
            confirmed.SubjectMasterEntityId,
            confirmed.ProposedParentMasterEntityId,
            confirmed.ValidFrom);
        return confirmed;
    }

    /// <summary>
    /// Rejects a proposal at the expected version with a reason. Nothing reaches the entity master. Refused when an
    /// interrupted confirmation already applied the link and the proposal can still be confirmed, so the record matches
    /// the entity master; once the merger or either link has moved, the stale proposal can always be closed.
    /// </summary>
    public async Task<EntityMasterLinkProposalDto> RejectAsync(Guid proposalId, DecideEntityMasterLinkProposalRequestDto request, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var tenant = Tenant();
        var who = RequireActor(actor);
        var reason = Required(request.Reason, "A reason is required to reject an entity-master link proposal.");
        var proposal = await RequireProposalAsync(tenant, proposalId, ct).ConfigureAwait(false);
        if (IsRetry(proposal, request, who, reason, EntityMasterLinkProposalStatusDto.Rejected))
            return proposal;
        RequireDecidable(proposal, request.ExpectedVersion);
        await RequireEntityAsync(proposal.FundStructureEntityId, ct).ConfigureAwait(false);
        if (IsApplied(await _entityMaster.GetParentAsync(proposal.SubjectMasterEntityId, proposal.ValidFrom, ct).ConfigureAwait(false), proposal)
            && await IsConfirmableAsync(tenant, proposal, ct).ConfigureAwait(false))
            throw new InvalidOperationException("The entity master already holds this parent link. Confirm the proposal, then record any later correction in the entity master.");
        return await _links.AppendProposalAsync(Decide(proposal, EntityMasterLinkProposalStatusDto.Rejected, who, reason),
            proposal.Version, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Compares the fund-structure ownership tree with the entity-master legal-parent tree as of
    /// <paramref name="asOf"/>. Fund structure groups legal entities under the fund that owns them (an
    /// ownership link in force on the date; it records no entity-to-entity ownership), and the entity master
    /// groups them under their ultimate legal parent. Reported: every linked entity of a fund whose linked
    /// entities resolve to more than one ultimate parent, and every linked entity owned by more than one fund.
    /// Unlinked entities are counted, not compared. Writes nothing.
    /// </summary>
    public async Task<EntityMasterDivergenceReportDto> GetDivergenceReportAsync(DateOnly asOf, CancellationToken ct = default)
    {
        if (asOf == default)
            throw new ArgumentException("A divergence report states the date it compares.", nameof(asOf));
        var tenant = Tenant();
        var instant = new DateTimeOffset(asOf.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var graph = await _structure.GetOrganizationStructureAsync(new OrganizationStructureQuery(ActiveOnly: false, AsOf: instant), ct).ConfigureAwait(false);
        var entities = graph.Entities.ToDictionary(static entity => entity.EntityId);
        var funds = graph.Funds.Select(static fund => fund.FundId).ToHashSet();
        var links = (await _links.ListCurrentLinksAsync(tenant, ct).ConfigureAwait(false))
            .Where(link => entities.ContainsKey(link.FundStructureEntityId) && link.MasterEntityId.HasValue)
            .ToDictionary(static link => link.FundStructureEntityId, static link => link.MasterEntityId!.Value);
        var ownerFunds = graph.OwnershipLinks
            .Where(link => link.RelationshipType == OwnershipRelationshipTypeDto.Owns && funds.Contains(link.ParentNodeId)
                && entities.ContainsKey(link.ChildNodeId)
                && link.EffectiveFrom <= instant && (link.EffectiveTo is null || instant < link.EffectiveTo.Value))
            .GroupBy(static link => link.ChildNodeId)
            .ToDictionary(static group => group.Key, static group => group.Select(static link => link.ParentNodeId).Distinct().Order().ToArray());

        var ultimate = new Dictionary<Guid, Guid?>();
        foreach (var (entityId, masterId) in links.OrderBy(static pair => pair.Key))
        {
            ct.ThrowIfCancellationRequested();
            ultimate[entityId] = (await _entityMaster.GetUltimateParentAsync(masterId, asOf, ct).ConfigureAwait(false))?.EntityId;
        }

        var groupParents = ownerFunds
            .SelectMany(static pair => pair.Value.Select(fund => (Fund: fund, Entity: pair.Key)))
            .Where(item => ultimate.ContainsKey(item.Entity))
            .GroupBy(static item => item.Fund)
            .ToDictionary(
                static group => group.Key,
                group => group.Select(item => ultimate[item.Entity]).Where(static id => id.HasValue).Select(static id => id!.Value).Distinct().Order().ToArray());

        var rows = new List<EntityMasterDivergenceRowDto>();
        foreach (var entityId in links.Keys.Order())
        {
            var owners = ownerFunds.GetValueOrDefault(entityId) ?? [];
            var parent = ultimate[entityId];
            var entity = entities[entityId];
            if (owners.Length > 1)
            {
                rows.Add(new(entityId, entity.Name, links[entityId], owners, parent, [], EntityMasterDivergenceKindDto.OwnedByMoreThanOneFund));
                continue;
            }

            if (owners.Length == 1 && groupParents.TryGetValue(owners[0], out var parents) && parents.Length > 1)
                rows.Add(new(entityId, entity.Name, links[entityId], owners, parent, parents, EntityMasterDivergenceKindDto.OwnershipGroupSpansLegalGroups));
        }

        return new EntityMasterDivergenceReportDto(asOf, links.Count, entities.Count - links.Count, rows);
    }

    private static bool IsApplied(EntityParentLinkDto? link, EntityMasterLinkProposalDto proposal)
        => link is not null && link.ParentEntityId == proposal.ProposedParentMasterEntityId && link.ValidFrom == proposal.ValidFrom;

    private async Task<bool> IsConfirmableAsync(string tenant, EntityMasterLinkProposalDto proposal, CancellationToken ct)
    {
        var revision = await _lifecycle.GetLatestAsync(tenant, proposal.FundStructureEntityId, ct).ConfigureAwait(false);
        var subject = (await _links.GetLinkHistoryAsync(tenant, proposal.FundStructureEntityId, ct).ConfigureAwait(false)).LastOrDefault();
        var parent = (await _links.GetLinkHistoryAsync(tenant, proposal.SuccessorFundStructureEntityId, ct).ConfigureAwait(false)).LastOrDefault();
        return revision is not null && revision.Revision == proposal.LifecycleRevision && revision.ContentHash == proposal.LifecycleContentHash
            && subject?.MasterEntityId == proposal.SubjectMasterEntityId && parent?.MasterEntityId == proposal.ProposedParentMasterEntityId;
    }

    /// <summary>
    /// Refuses a parent that is the entity itself or already sits under it: a cycle would leave every ultimate-parent
    /// lookup of the group unresolvable. Checked on the date the link starts and today; the entity master exposes no
    /// link history, so a parent recorded only for some other date range is not detected here.
    /// </summary>
    private async Task RequireNoHierarchyCycleAsync(Guid subject, Guid parent, DateOnly validFrom, CancellationToken ct)
    {
        const int maximumDepth = 32;
        var today = DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);
        foreach (var date in new[] { validFrom, today > validFrom ? today : validFrom }.Distinct())
        {
            Guid? current = parent;
            for (var depth = 0; current is { } entity; depth++)
            {
                if (entity == subject)
                    throw new InvalidOperationException("The successor already sits under the merged entity in the entity master. Give the successor a different parent from the merger date first; making it a top-level entity is not supported yet.");
                if (depth >= maximumDepth)
                    throw new InvalidOperationException("The successor's entity-master hierarchy cannot be resolved; correct it before proposing or confirming.");
                current = (await _entityMaster.GetParentAsync(entity, date, ct).ConfigureAwait(false))?.ParentEntityId;
            }
        }
    }

    private async Task RecordLifecycleEventAsync(LegalEntitySummaryDto entity, FundStructureEntityMasterLinkDto link, CancellationToken ct)
    {
        if (entity.LifecycleEvents?.Any(item => item.EventId == link.LifecycleEventId) == true)
            return;
        var summary = link.MasterEntityId is { } master
            ? $"Linked to entity-master entity {master:D} (link version {link.Version}): {link.Reason}"
            : $"Unlinked from the entity master (link version {link.Version}): {link.Reason}";
        await _structure.UpdateLegalEntityProfileAsync(new UpdateLegalEntityProfileRequest(
            link.FundStructureEntityId,
            link.RecordedBy,
            LifecycleEvent: new LegalEntityLifecycleEventDto(link.LifecycleEventId, LegalEntityLifecycleEventKindDto.Other,
                link.RecordedAtUtc, link.RecordedBy, summary, link.EvidenceReference)), ct).ConfigureAwait(false);
    }

    private async Task<Guid> CurrentMasterAsync(string tenant, Guid entityId, string role, CancellationToken ct)
        => (await _links.GetLinkHistoryAsync(tenant, entityId, ct).ConfigureAwait(false)).LastOrDefault()?.MasterEntityId
            ?? throw new InvalidOperationException($"The {role} is not linked to the entity master; link it before proposing.");

    private async Task<EntityMasterLinkProposalDto> RequireProposalAsync(string tenant, Guid proposalId, CancellationToken ct)
        => await _links.GetProposalAsync(tenant, proposalId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The entity-master link proposal was not found in the calling tenant scope.");

    private async Task<LegalEntitySummaryDto> RequireEntityAsync(Guid entityId, CancellationToken ct)
    {
        var graph = await _structure.GetOrganizationStructureAsync(new OrganizationStructureQuery(ActiveOnly: false), ct).ConfigureAwait(false);
        return graph.Entities.FirstOrDefault(entity => entity.EntityId == entityId)
            ?? throw new InvalidOperationException("The legal entity was not found in the calling tenant scope.");
    }

    private static bool IsRetry(EntityMasterLinkProposalDto proposal, DecideEntityMasterLinkProposalRequestDto request, string actor, string reason,
        EntityMasterLinkProposalStatusDto status)
        => proposal.Status == status && proposal.Version == request.ExpectedVersion + 1 && proposal.DecidedBy == actor && proposal.DecisionReason == reason;

    private static void RequireDecidable(EntityMasterLinkProposalDto proposal, long expectedVersion)
    {
        if (proposal.Version != expectedVersion)
            throw new InvalidOperationException("The entity-master link proposal changed since it was read. Reload it before acting.");
        if (proposal.Status != EntityMasterLinkProposalStatusDto.Proposed)
            throw new InvalidOperationException("Only a proposed entity-master link can be confirmed or rejected.");
    }

    private EntityMasterLinkProposalDto Decide(EntityMasterLinkProposalDto proposal, EntityMasterLinkProposalStatusDto status, string actor, string reason)
        => proposal with
        {
            Version = proposal.Version + 1,
            Status = status,
            DecidedBy = actor,
            DecidedAtUtc = _clock.GetUtcNow(),
            DecisionReason = reason
        };

    private string Tenant()
    {
        var tenant = _tenants.ResolveCallerTenant();
        return !string.IsNullOrWhiteSpace(tenant) && !tenant.Trim().Equals("all", StringComparison.OrdinalIgnoreCase)
            ? tenant.Trim().ToLowerInvariant()
            : throw new FundStructureTenantScopeException("An explicit tenant is required for entity-master links.");
    }

    private static string RequireActor(string actor)
        => string.IsNullOrWhiteSpace(actor) ? throw new InvalidOperationException("An authenticated actor is required.") : actor.Trim();

    private static string Required(string? value, string message)
        => string.IsNullOrWhiteSpace(value) ? throw new ArgumentException(message) : value.Trim();

    private static bool Same(string a, string? b) => b is not null && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    private static Guid DeterministicId(string value)
        => new(Sha256Digest.ComputeBytesUtf8(value).AsSpan(0, 16));
}
