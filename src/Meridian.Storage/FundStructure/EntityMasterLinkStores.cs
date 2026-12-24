using System.Text.Json;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Tenancy;
using Meridian.Storage.Archival;
using Meridian.Storage.Ledger;

namespace Meridian.Storage.FundStructure;

/// <summary>Append-only checks shared by every entity-master link store (ADR-033 stage 2).</summary>
public static class EntityMasterLinkStoreRules
{
    /// <summary>True when <paramref name="next"/> is an identical retry of the current link; otherwise it must be exactly the next version.</summary>
    public static bool IsIdenticalRetry(FundStructureEntityMasterLinkDto? current, FundStructureEntityMasterLinkDto next, long expectedVersion)
    {
        ArgumentNullException.ThrowIfNull(next);
        if (current is not null && current.Version == next.Version && Serialize(current) == Serialize(next))
            return true;
        if ((current?.Version ?? 0) != expectedVersion)
            throw new InvalidOperationException("The entity-master link changed since it was read. Reload it before acting.");
        if (next.Version != expectedVersion + 1)
            throw new InvalidOperationException("An entity-master link version must follow the version it replaces.");
        if (next.MasterEntityId == Guid.Empty || next.FundStructureEntityId == Guid.Empty || next.LifecycleEventId == Guid.Empty)
            throw new InvalidOperationException("An entity-master link names real identities.");
        if (string.IsNullOrWhiteSpace(next.Reason) || string.IsNullOrWhiteSpace(next.EvidenceReference) || string.IsNullOrWhiteSpace(next.RecordedBy))
            throw new InvalidOperationException("An entity-master link is an audited action: reason, evidence and actor are required.");
        return false;
    }

    /// <summary>True when <paramref name="next"/> is an identical retry of the current proposal; otherwise it must be the next version and keep its identity.</summary>
    public static bool IsIdenticalRetry(EntityMasterLinkProposalDto? current, EntityMasterLinkProposalDto next, long expectedVersion)
    {
        ArgumentNullException.ThrowIfNull(next);
        if (current is not null && current.Version == next.Version && Serialize(current) == Serialize(next))
            return true;
        if ((current?.Version ?? 0) != expectedVersion)
            throw new InvalidOperationException("The entity-master link proposal changed since it was read. Reload it before acting.");
        if (next.Version != expectedVersion + 1)
            throw new InvalidOperationException("A proposal version must follow the version it replaces.");
        if (current is null)
        {
            if (next.Status != EntityMasterLinkProposalStatusDto.Proposed || next.DecidedBy is not null)
                throw new InvalidOperationException("A proposal starts as proposed and undecided.");
            return false;
        }

        if (current.Status != EntityMasterLinkProposalStatusDto.Proposed || next.Status == EntityMasterLinkProposalStatusDto.Proposed)
            throw new InvalidOperationException("Only a proposed link can be confirmed or rejected, once.");
        var identity = current with
        {
            Version = next.Version,
            Status = next.Status,
            DecidedBy = next.DecidedBy,
            DecidedAtUtc = next.DecidedAtUtc,
            DecisionReason = next.DecisionReason
        };
        if (Serialize(identity) != Serialize(next))
            throw new InvalidOperationException("A proposal decision cannot change what was proposed.");
        if (string.IsNullOrWhiteSpace(next.DecidedBy) || string.IsNullOrWhiteSpace(next.DecisionReason) || next.DecidedAtUtc is null)
            throw new InvalidOperationException("A proposal decision records its actor, time and reason.");
        return false;
    }

    /// <summary>One master entity is linked to at most one legal entity per tenant; checked inside each store's write lock.</summary>
    public static void RequireUnclaimedMaster(IEnumerable<FundStructureEntityMasterLinkDto> tenantVersions, FundStructureEntityMasterLinkDto next)
    {
        ArgumentNullException.ThrowIfNull(next);
        if (next.MasterEntityId is { } master && CurrentLinks(tenantVersions)
            .Any(link => link.MasterEntityId == master && link.FundStructureEntityId != next.FundStructureEntityId))
            throw new InvalidOperationException("That master entity is already linked to another legal entity in this tenant.");
    }

    public static void RequireTenant(string tenant, string recordTenant)
    {
        if (!string.Equals(IntercompanyTenantScope.RequireSingle(recordTenant), tenant, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("The record belongs to a different tenant.");
    }

    public static string Scope(string tenantId, IFundScopeTenantAccessor? tenants)
    {
        var tenant = IntercompanyTenantScope.RequireSingle(tenantId);
        if (tenants?.ResolveCallerTenant() is { Length: > 0 } active
            && !string.Equals(IntercompanyTenantScope.RequireSingle(active), tenant, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("The caller is scoped to a different tenant.");
        return tenant;
    }

    public static string Serialize(FundStructureEntityMasterLinkDto link)
        => JsonSerializer.Serialize(link, EntityMasterLinkJsonContext.Default.FundStructureEntityMasterLinkDto);

    public static string Serialize(EntityMasterLinkProposalDto proposal)
        => JsonSerializer.Serialize(proposal, EntityMasterLinkJsonContext.Default.EntityMasterLinkProposalDto);

    internal static IEnumerable<FundStructureEntityMasterLinkDto> CurrentLinks(IEnumerable<FundStructureEntityMasterLinkDto> versions)
        => versions.GroupBy(static item => item.FundStructureEntityId).Select(static group => group.MaxBy(static item => item.Version)!)
            .OrderBy(static item => item.FundStructureEntityId);

    internal static IEnumerable<EntityMasterLinkProposalDto> CurrentProposals(IEnumerable<EntityMasterLinkProposalDto> versions)
        => versions.GroupBy(static item => item.ProposalId).Select(static group => group.MaxBy(static item => item.Version)!)
            .OrderBy(static item => item.ProposedAtUtc).ThenBy(static item => item.ProposalId);
}

/// <summary>Process-local entity-master link store for tests and hosts without durable storage.</summary>
public sealed class InMemoryEntityMasterLinkStore(IFundScopeTenantAccessor? tenants = null) : IEntityMasterLinkStore
{
    private readonly List<FundStructureEntityMasterLinkDto> _links = [];
    private readonly List<EntityMasterLinkProposalDto> _proposals = [];
    private readonly object _gate = new();

    public Task<IReadOnlyList<FundStructureEntityMasterLinkDto>> GetLinkHistoryAsync(string tenantId, Guid fundStructureEntityId, CancellationToken ct = default)
    {
        var tenant = EntityMasterLinkStoreRules.Scope(tenantId, tenants);
        lock (_gate)
            return Task.FromResult<IReadOnlyList<FundStructureEntityMasterLinkDto>>(_links
                .Where(item => item.TenantId == tenant && item.FundStructureEntityId == fundStructureEntityId)
                .OrderBy(static item => item.Version).ToArray());
    }

    public Task<IReadOnlyList<FundStructureEntityMasterLinkDto>> ListCurrentLinksAsync(string tenantId, CancellationToken ct = default)
    {
        var tenant = EntityMasterLinkStoreRules.Scope(tenantId, tenants);
        lock (_gate)
            return Task.FromResult<IReadOnlyList<FundStructureEntityMasterLinkDto>>(
                EntityMasterLinkStoreRules.CurrentLinks(_links.Where(item => item.TenantId == tenant)).ToArray());
    }

    public Task<FundStructureEntityMasterLinkDto> AppendLinkAsync(FundStructureEntityMasterLinkDto next, long expectedVersion, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(next);
        var tenant = EntityMasterLinkStoreRules.Scope(next.TenantId, tenants);
        EntityMasterLinkStoreRules.RequireTenant(tenant, next.TenantId);
        lock (_gate)
        {
            var current = _links.Where(item => item.TenantId == tenant && item.FundStructureEntityId == next.FundStructureEntityId)
                .MaxBy(static item => item.Version);
            if (EntityMasterLinkStoreRules.IsIdenticalRetry(current, next, expectedVersion))
                return Task.FromResult(current!);
            EntityMasterLinkStoreRules.RequireUnclaimedMaster(_links.Where(item => item.TenantId == tenant), next);
            _links.Add(next);
            return Task.FromResult(next);
        }
    }

    public Task<EntityMasterLinkProposalDto?> GetProposalAsync(string tenantId, Guid proposalId, CancellationToken ct = default)
    {
        var tenant = EntityMasterLinkStoreRules.Scope(tenantId, tenants);
        lock (_gate)
            return Task.FromResult(_proposals.Where(item => item.TenantId == tenant && item.ProposalId == proposalId).MaxBy(static item => item.Version));
    }

    public Task<IReadOnlyList<EntityMasterLinkProposalDto>> ListProposalsAsync(string tenantId, CancellationToken ct = default)
    {
        var tenant = EntityMasterLinkStoreRules.Scope(tenantId, tenants);
        lock (_gate)
            return Task.FromResult<IReadOnlyList<EntityMasterLinkProposalDto>>(
                EntityMasterLinkStoreRules.CurrentProposals(_proposals.Where(item => item.TenantId == tenant)).ToArray());
    }

    public Task<EntityMasterLinkProposalDto> AppendProposalAsync(EntityMasterLinkProposalDto next, long expectedVersion, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(next);
        var tenant = EntityMasterLinkStoreRules.Scope(next.TenantId, tenants);
        EntityMasterLinkStoreRules.RequireTenant(tenant, next.TenantId);
        lock (_gate)
        {
            var current = _proposals.Where(item => item.TenantId == tenant && item.ProposalId == next.ProposalId).MaxBy(static item => item.Version);
            if (EntityMasterLinkStoreRules.IsIdenticalRetry(current, next, expectedVersion))
                return Task.FromResult(current!);
            _proposals.Add(next);
            return Task.FromResult(next);
        }
    }
}

/// <summary>
/// Local durable entity-master link store: every version of every link and proposal, one document per tenant,
/// published atomically. Nothing is rewritten; each write appends a version and republishes the document.
/// </summary>
public sealed class FileEntityMasterLinkStore(string rootDirectory, IFundScopeTenantAccessor? tenants = null) : IEntityMasterLinkStore
{
    private readonly string _root = Path.GetFullPath(rootDirectory);
    private readonly SemaphoreSlim _gate = new(1, 1);

    private string PathFor(string tenant) => Path.Combine(_root, Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(tenant)).ToLowerInvariant() + ".json");

    public async Task<IReadOnlyList<FundStructureEntityMasterLinkDto>> GetLinkHistoryAsync(string tenantId, Guid fundStructureEntityId, CancellationToken ct = default)
    {
        var tenant = EntityMasterLinkStoreRules.Scope(tenantId, tenants);
        return (await ReadAsync(tenant, ct).ConfigureAwait(false)).Links
            .Where(item => item.FundStructureEntityId == fundStructureEntityId).OrderBy(static item => item.Version).ToArray();
    }

    public async Task<IReadOnlyList<FundStructureEntityMasterLinkDto>> ListCurrentLinksAsync(string tenantId, CancellationToken ct = default)
    {
        var tenant = EntityMasterLinkStoreRules.Scope(tenantId, tenants);
        return EntityMasterLinkStoreRules.CurrentLinks((await ReadAsync(tenant, ct).ConfigureAwait(false)).Links).ToArray();
    }

    public async Task<FundStructureEntityMasterLinkDto> AppendLinkAsync(FundStructureEntityMasterLinkDto next, long expectedVersion, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(next);
        var tenant = EntityMasterLinkStoreRules.Scope(next.TenantId, tenants);
        EntityMasterLinkStoreRules.RequireTenant(tenant, next.TenantId);
        return await WriteAsync(tenant, document =>
        {
            var current = document.Links.Where(item => item.FundStructureEntityId == next.FundStructureEntityId).MaxBy(static item => item.Version);
            if (EntityMasterLinkStoreRules.IsIdenticalRetry(current, next, expectedVersion))
                return (current!, null);
            EntityMasterLinkStoreRules.RequireUnclaimedMaster(document.Links, next);
            return (next, document with { Links = [.. document.Links, next] });
        }, ct).ConfigureAwait(false);
    }

    public async Task<EntityMasterLinkProposalDto?> GetProposalAsync(string tenantId, Guid proposalId, CancellationToken ct = default)
    {
        var tenant = EntityMasterLinkStoreRules.Scope(tenantId, tenants);
        return (await ReadAsync(tenant, ct).ConfigureAwait(false)).Proposals.Where(item => item.ProposalId == proposalId).MaxBy(static item => item.Version);
    }

    public async Task<IReadOnlyList<EntityMasterLinkProposalDto>> ListProposalsAsync(string tenantId, CancellationToken ct = default)
    {
        var tenant = EntityMasterLinkStoreRules.Scope(tenantId, tenants);
        return EntityMasterLinkStoreRules.CurrentProposals((await ReadAsync(tenant, ct).ConfigureAwait(false)).Proposals).ToArray();
    }

    public async Task<EntityMasterLinkProposalDto> AppendProposalAsync(EntityMasterLinkProposalDto next, long expectedVersion, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(next);
        var tenant = EntityMasterLinkStoreRules.Scope(next.TenantId, tenants);
        EntityMasterLinkStoreRules.RequireTenant(tenant, next.TenantId);
        return await WriteAsync(tenant, document =>
        {
            var current = document.Proposals.Where(item => item.ProposalId == next.ProposalId).MaxBy(static item => item.Version);
            return EntityMasterLinkStoreRules.IsIdenticalRetry(current, next, expectedVersion)
                ? (current!, null)
                : (next, document with { Proposals = [.. document.Proposals, next] });
        }, ct).ConfigureAwait(false);
    }

    private async Task<T> WriteAsync<T>(string tenant, Func<EntityMasterLinkStoreDocumentDto, (T Result, EntityMasterLinkStoreDocumentDto? Next)> apply, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(_root);
            await using var writer = new FileStream(Path.Combine(_root, ".writer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var (result, next) = apply(await ReadAsync(tenant, ct).ConfigureAwait(false));
            if (next is not null)
                await AtomicFileWriter.WriteAsync(PathFor(tenant),
                    JsonSerializer.Serialize(next, EntityMasterLinkJsonContext.Default.EntityMasterLinkStoreDocumentDto), ct).ConfigureAwait(false);
            return result;
        }
        finally { _gate.Release(); }
    }

    private async Task<EntityMasterLinkStoreDocumentDto> ReadAsync(string tenant, CancellationToken ct)
    {
        var path = PathFor(tenant);
        if (!File.Exists(path))
            return new EntityMasterLinkStoreDocumentDto([], []);
        var document = JsonSerializer.Deserialize(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false),
            EntityMasterLinkJsonContext.Default.EntityMasterLinkStoreDocumentDto) ?? new EntityMasterLinkStoreDocumentDto([], []);
        foreach (var link in document.Links)
            EntityMasterLinkStoreRules.RequireTenant(tenant, link.TenantId);
        foreach (var proposal in document.Proposals)
            EntityMasterLinkStoreRules.RequireTenant(tenant, proposal.TenantId);
        return document;
    }
}
