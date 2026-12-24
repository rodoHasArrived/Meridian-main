using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.Storage.Archival;

namespace Meridian.Storage.Ledger;

/// <summary>
/// Durable single-process local counterpart of the append-only PostgreSQL settlement store. Instructions, netting
/// permissions and netting runs are kept in three files under one directory, every version is retained, each file is
/// replaced atomically, and one gate per directory serializes writes so the confirmed-amount check cannot race.
/// </summary>
public sealed class FileIntercompanySettlementStore(string directory, IFundScopeTenantAccessor tenants) : IIntercompanySettlementStore
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = Gates.GetOrAdd(Path.GetFullPath(directory), static _ => new SemaphoreSlim(1, 1));
    private string Instructions => Path.Combine(directory, "instructions.json");
    private string Permissions => Path.Combine(directory, "netting-permissions.json");
    private string Runs => Path.Combine(directory, "netting-runs.json");

    public async Task<IntercompanySettlementInstructionDto?> GetInstructionAsync(Guid instructionId, string? companyId, CancellationToken ct = default)
    {
        var tenant = RequireTenant();
        return LatestInstructions(await ReadAsync(Instructions, InstructionList, ct).ConfigureAwait(false), tenant)
            .SingleOrDefault(item => item.InstructionId == instructionId && item.IsVisibleTo(companyId));
    }

    public async Task<IReadOnlyList<IntercompanySettlementInstructionDto>> ListInstructionsAsync(Guid accountingArrangementId, string? companyId,
        CancellationToken ct = default)
    {
        var tenant = RequireTenant();
        return LatestInstructions(await ReadAsync(Instructions, InstructionList, ct).ConfigureAwait(false), tenant)
            .Where(item => item.AccountingArrangementId == accountingArrangementId && item.IsVisibleTo(companyId)).ToArray();
    }

    public async Task<IReadOnlyList<IntercompanySettlementInstructionDto>> ListNettingRunInstructionsAsync(Guid runId, string? companyId,
        CancellationToken ct = default)
    {
        var tenant = RequireTenant();
        return LatestInstructions(await ReadAsync(Instructions, InstructionList, ct).ConfigureAwait(false), tenant)
            .Where(item => item.NettingRunId == runId && item.IsVisibleTo(companyId)).ToArray();
    }

    public async Task<IntercompanySettlementInstructionDto> AppendInstructionAsync(IntercompanySettlementInstructionDto next, long expectedVersion,
        IReadOnlyCollection<Guid>? reflectedInstructionIds = null, CancellationToken ct = default)
    {
        RequireOwnTenant(next.TenantId);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var all = await ReadAsync(Instructions, InstructionList, ct).ConfigureAwait(false);
            var versions = all.Where(item => item.TenantId == next.TenantId && item.InstructionId == next.InstructionId).ToArray();
            var profile = LatestInstructions(all, next.TenantId).Where(item => item.AccountingArrangementId == next.AccountingArrangementId).ToArray();
            if (IntercompanySettlementStoreRules.CheckInstruction(versions, profile, next, expectedVersion, reflectedInstructionIds))
                return versions.Single(item => item.Version == next.Version);
            await WriteAsync(Instructions, [.. all, next], InstructionList, ct).ConfigureAwait(false);
            return next;
        }
        finally { _gate.Release(); }
    }

    public async Task<IntercompanyNettingPermissionDto?> GetNettingPermissionAsync(Guid permissionId, CancellationToken ct = default)
    {
        var tenant = RequireTenant();
        return LatestPermissions(await ReadAsync(Permissions, PermissionList, ct).ConfigureAwait(false), tenant)
            .SingleOrDefault(item => item.PermissionId == permissionId);
    }

    public async Task<IReadOnlyList<IntercompanyNettingPermissionDto>> ListNettingPermissionsAsync(Guid accountingArrangementId, CancellationToken ct = default)
    {
        var tenant = RequireTenant();
        return LatestPermissions(await ReadAsync(Permissions, PermissionList, ct).ConfigureAwait(false), tenant)
            .Where(item => item.AccountingArrangementId == accountingArrangementId).ToArray();
    }

    public async Task<IntercompanyNettingPermissionDto> AppendNettingPermissionAsync(IntercompanyNettingPermissionDto next, long expectedVersion,
        CancellationToken ct = default)
    {
        RequireOwnTenant(next.TenantId);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var all = await ReadAsync(Permissions, PermissionList, ct).ConfigureAwait(false);
            var versions = all.Where(item => item.TenantId == next.TenantId && item.PermissionId == next.PermissionId).ToArray();
            var profile = LatestPermissions(all, next.TenantId).Where(item => item.AccountingArrangementId == next.AccountingArrangementId).ToArray();
            if (IntercompanySettlementStoreRules.CheckPermission(versions, profile, next, expectedVersion))
                return versions.Single(item => item.Version == next.Version);
            await WriteAsync(Permissions, [.. all, next], PermissionList, ct).ConfigureAwait(false);
            return next;
        }
        finally { _gate.Release(); }
    }

    public async Task<IntercompanyNettingRunDto?> GetNettingRunAsync(Guid runId, string? companyId, CancellationToken ct = default)
    {
        var tenant = RequireTenant();
        return (await ReadAsync(Runs, RunList, ct).ConfigureAwait(false)).SingleOrDefault(item => item.TenantId == tenant
            && item.RunId == runId && string.Equals(item.CompanyId, companyId, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<IntercompanyNettingRunDto> SaveNettingRunAsync(IntercompanyNettingRunDto run, CancellationToken ct = default)
    {
        RequireOwnTenant(run.TenantId);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var all = await ReadAsync(Runs, RunList, ct).ConfigureAwait(false);
            var retained = all.SingleOrDefault(item => item.TenantId == run.TenantId && item.RunId == run.RunId);
            if (IntercompanySettlementStoreRules.CheckRun(retained, run))
                return retained!;
            await WriteAsync(Runs, [.. all, run], RunList, ct).ConfigureAwait(false);
            return run;
        }
        finally { _gate.Release(); }
    }

    private static IReadOnlyList<IntercompanySettlementInstructionDto> LatestInstructions(IEnumerable<IntercompanySettlementInstructionDto> all, string tenant)
        => IntercompanySettlementStoreRules.Latest(all.Where(item => item.TenantId == tenant), item => item.InstructionId, item => item.Version,
            item => item.Events[0].RecordedAt);

    private static IReadOnlyList<IntercompanyNettingPermissionDto> LatestPermissions(IEnumerable<IntercompanyNettingPermissionDto> all, string tenant)
        => IntercompanySettlementStoreRules.Latest(all.Where(item => item.TenantId == tenant), item => item.PermissionId, item => item.Version,
            item => item.Events[0].RecordedAt);

    private static JsonTypeInfo<IReadOnlyList<IntercompanySettlementInstructionDto>> InstructionList
        => IntercompanySettlementJsonContext.Default.IReadOnlyListIntercompanySettlementInstructionDto;
    private static JsonTypeInfo<IReadOnlyList<IntercompanyNettingPermissionDto>> PermissionList
        => IntercompanySettlementJsonContext.Default.IReadOnlyListIntercompanyNettingPermissionDto;
    private static JsonTypeInfo<IReadOnlyList<IntercompanyNettingRunDto>> RunList
        => IntercompanySettlementJsonContext.Default.IReadOnlyListIntercompanyNettingRunDto;

    private void RequireOwnTenant(string tenantId)
    {
        if (!string.Equals(tenantId, RequireTenant(), StringComparison.Ordinal))
            throw new TenantScopeRejectedException("intercompany settlement record for another tenant");
    }

    private string RequireTenant()
    {
        var tenant = tenants.ResolveCallerTenant() ?? FundScopeTenantAuthority.CurrentTenantId;
        if (!TenantReadPredicate.IsResolvedTenant(tenant))
            throw new TenantScopeRejectedException("intercompany settlement without a concrete tenant");
        return tenant!.Trim();
    }

    private static async Task<IReadOnlyList<T>> ReadAsync<T>(string path, JsonTypeInfo<IReadOnlyList<T>> type, CancellationToken ct)
        => File.Exists(path) ? JsonSerializer.Deserialize(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false), type)
            ?? throw new InvalidOperationException("Invalid retained intercompany settlement history.") : [];

    private static async Task WriteAsync<T>(string path, IReadOnlyList<T> values, JsonTypeInfo<IReadOnlyList<T>> type, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await AtomicFileWriter.WriteAsync(path, JsonSerializer.Serialize(values, type), ct).ConfigureAwait(false);
    }
}
