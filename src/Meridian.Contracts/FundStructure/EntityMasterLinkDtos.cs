using System.Text.Json.Serialization;

namespace Meridian.Contracts.FundStructure;

/// <summary>
/// ADR-033 stage 2: one immutable version of a fund-structure legal entity's link to the entity master.
/// The latest version is the entity's current <c>MasterEntityId</c>; a null <see cref="MasterEntityId"/>
/// records an explicit unlink. Every version is an operator action with a reason and evidence, and is also
/// recorded on the legal entity's lifecycle events as <see cref="LifecycleEventId"/>. A link is identity
/// only: the fund-structure lifecycle stays the authority for whether the tenant may post against the entity.
/// </summary>
public sealed record FundStructureEntityMasterLinkDto(
    string TenantId,
    Guid FundStructureEntityId,
    long Version,
    Guid? MasterEntityId,
    string Reason,
    string EvidenceReference,
    string RecordedBy,
    DateTimeOffset RecordedAtUtc,
    Guid LifecycleEventId);

/// <summary>Links (or, with a null <see cref="MasterEntityId"/>, unlinks) a fund-structure legal entity.</summary>
public sealed record LinkFundStructureEntityToMasterRequestDto(
    Guid? MasterEntityId,
    long ExpectedVersion,
    string Reason,
    string EvidenceReference);

[JsonConverter(typeof(JsonStringEnumConverter<EntityMasterLinkProposalKindDto>))]
public enum EntityMasterLinkProposalKindDto
{
    /// <summary>A retained <c>Merged</c> lifecycle state proposes the successor's master entity as the merged entity's parent.</summary>
    MergerSuccessorParent
}

[JsonConverter(typeof(JsonStringEnumConverter<EntityMasterLinkProposalStatusDto>))]
public enum EntityMasterLinkProposalStatusDto
{
    Proposed,
    Confirmed,
    Rejected
}

/// <summary>
/// One immutable version of a proposed entity-master change derived from fund-structure evidence. A merger in
/// one tenant's books is evidence about the shared entity but not proof of it, so nothing is applied until a
/// second operator confirms. The proposal pins the lifecycle revision and content hash it was derived from;
/// confirmation refuses once that history has moved.
/// </summary>
public sealed record EntityMasterLinkProposalDto(
    string TenantId,
    Guid ProposalId,
    long Version,
    EntityMasterLinkProposalKindDto Kind,
    EntityMasterLinkProposalStatusDto Status,
    Guid FundStructureEntityId,
    Guid SuccessorFundStructureEntityId,
    long LifecycleRevision,
    string LifecycleContentHash,
    string LifecycleRecordedBy,
    Guid SubjectMasterEntityId,
    Guid ProposedParentMasterEntityId,
    DateOnly ValidFrom,
    bool IndependentReviewRequired,
    string ProposedBy,
    DateTimeOffset ProposedAtUtc,
    string? DecidedBy = null,
    DateTimeOffset? DecidedAtUtc = null,
    string? DecisionReason = null);

/// <summary>Confirms or rejects a proposal at the exact version shown.</summary>
public sealed record DecideEntityMasterLinkProposalRequestDto(long ExpectedVersion, string Reason);

[JsonConverter(typeof(JsonStringEnumConverter<EntityMasterDivergenceKindDto>))]
public enum EntityMasterDivergenceKindDto
{
    /// <summary>The fund's linked legal entities resolve to more than one entity-master ultimate parent on the date.</summary>
    OwnershipGroupSpansLegalGroups,

    /// <summary>More than one fund owns the legal entity on the date, so its fund-structure group is ambiguous.</summary>
    OwnedByMoreThanOneFund
}

/// <summary>
/// One linked legal entity where the fund-structure ownership tree and the entity-master legal-parent tree
/// disagree as of the report date. Fund structure groups legal entities under the fund that owns them (it has
/// no entity-to-entity ownership); the entity master groups them under their ultimate legal parent. The two
/// may legitimately differ, so a row is a finding to review, never a correction.
/// </summary>
/// <param name="FundStructureEntityId">The fund-structure legal entity.</param>
/// <param name="FundStructureEntityName">Its name in the fund structure.</param>
/// <param name="MasterEntityId">Its linked entity-master entity.</param>
/// <param name="OwnerFundIds">The funds that own it on the date, in id order.</param>
/// <param name="MasterUltimateParentEntityId">Its entity-master ultimate parent on the date; itself when it has no parent.</param>
/// <param name="GroupUltimateParentEntityIds">For a spanning group, every ultimate parent among the fund's linked entities, in id order.</param>
/// <param name="Kind">Why the row is reported.</param>
public sealed record EntityMasterDivergenceRowDto(
    Guid FundStructureEntityId,
    string FundStructureEntityName,
    Guid MasterEntityId,
    IReadOnlyList<Guid> OwnerFundIds,
    Guid? MasterUltimateParentEntityId,
    IReadOnlyList<Guid> GroupUltimateParentEntityIds,
    EntityMasterDivergenceKindDto Kind);

/// <summary>The ownership-tree versus legal-parent-tree divergence report for the caller's tenant.</summary>
public sealed record EntityMasterDivergenceReportDto(
    DateOnly AsOf,
    int LinkedEntityCount,
    int UnlinkedEntityCount,
    IReadOnlyList<EntityMasterDivergenceRowDto> Divergences);

/// <summary>Current link with its full history.</summary>
public sealed record FundStructureEntityMasterLinkViewDto(
    Guid FundStructureEntityId,
    FundStructureEntityMasterLinkDto? Current,
    IReadOnlyList<FundStructureEntityMasterLinkDto> History);

/// <summary>Tenant-scoped, append-only persistence for entity-master links and link proposals.</summary>
public interface IEntityMasterLinkStore
{
    /// <summary>Every version of one entity's link, in version order.</summary>
    Task<IReadOnlyList<FundStructureEntityMasterLinkDto>> GetLinkHistoryAsync(string tenantId, Guid fundStructureEntityId, CancellationToken ct = default);

    /// <summary>The latest version of every link in the tenant, including explicit unlinks.</summary>
    Task<IReadOnlyList<FundStructureEntityMasterLinkDto>> ListCurrentLinksAsync(string tenantId, CancellationToken ct = default);

    /// <summary>Retains <paramref name="next"/> only when the current version still equals <paramref name="expectedVersion"/>; an identical retry returns the retained version.</summary>
    Task<FundStructureEntityMasterLinkDto> AppendLinkAsync(FundStructureEntityMasterLinkDto next, long expectedVersion, CancellationToken ct = default);

    Task<EntityMasterLinkProposalDto?> GetProposalAsync(string tenantId, Guid proposalId, CancellationToken ct = default);

    /// <summary>The latest version of every proposal in the tenant.</summary>
    Task<IReadOnlyList<EntityMasterLinkProposalDto>> ListProposalsAsync(string tenantId, CancellationToken ct = default);

    /// <summary>Retains <paramref name="next"/> only when the current version still equals <paramref name="expectedVersion"/>; an identical retry returns the retained version.</summary>
    Task<EntityMasterLinkProposalDto> AppendProposalAsync(EntityMasterLinkProposalDto next, long expectedVersion, CancellationToken ct = default);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(FundStructureEntityMasterLinkDto))]
[JsonSerializable(typeof(FundStructureEntityMasterLinkDto[]))]
[JsonSerializable(typeof(EntityMasterLinkProposalDto))]
[JsonSerializable(typeof(EntityMasterLinkProposalDto[]))]
[JsonSerializable(typeof(EntityMasterLinkStoreDocumentDto))]
public sealed partial class EntityMasterLinkJsonContext : JsonSerializerContext;

/// <summary>The local file store's per-tenant document: every version of every link and proposal.</summary>
public sealed record EntityMasterLinkStoreDocumentDto(
    IReadOnlyList<FundStructureEntityMasterLinkDto> Links,
    IReadOnlyList<EntityMasterLinkProposalDto> Proposals);
