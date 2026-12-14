using System.Text.Json;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.Storage.Archival;

namespace Meridian.Storage.Ledger;

/// <summary>Local durable horizon-setting history: every version of every setting, published atomically in one file.</summary>
public sealed class FileIntercompanyObligationHorizonStore(string path, IFundScopeTenantAccessor tenants) : IIntercompanyObligationHorizonStore
{
    private readonly string _path = Path.GetFullPath(path);
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<IntercompanyObligationHorizonSettingDto?> GetAsync(string tenantId, Guid settingId, CancellationToken ct = default)
    {
        var tenant = Scope(tenantId);
        return Current(await ReadAsync(ct).ConfigureAwait(false))
            .FirstOrDefault(item => item.SettingId == settingId && IntercompanyObligationHorizonStoreRules.Tenant(item.TenantId) == tenant);
    }

    public async Task<IReadOnlyList<IntercompanyObligationHorizonSettingDto>> ListAsync(string tenantId, CancellationToken ct = default)
    {
        var tenant = Scope(tenantId);
        return Current(await ReadAsync(ct).ConfigureAwait(false))
            .Where(item => IntercompanyObligationHorizonStoreRules.Tenant(item.TenantId) == tenant).OrderBy(item => item.SettingId).ToArray();
    }

    public async Task<IntercompanyObligationHorizonSettingDto> AppendAsync(IntercompanyObligationHorizonSettingDto next, long expectedVersion, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(next);
        var tenant = Scope(next.TenantId);
        IntercompanyObligationHorizonStoreRules.RequireTenant(tenant, next);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            await using var writer = new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var versions = (await ReadAsync(ct).ConfigureAwait(false)).ToList();
            var current = Current(versions).FirstOrDefault(item => item.SettingId == next.SettingId);
            if (current is not null)
                IntercompanyObligationHorizonStoreRules.RequireTenant(tenant, current);
            if (IntercompanyObligationHorizonStoreRules.IsIdenticalRetry(current, next, expectedVersion))
                return current!;
            versions.Add(next);
            await AtomicFileWriter.WriteAsync(_path,
                JsonSerializer.Serialize(versions.ToArray(), IntercompanyAmendmentJsonContext.Default.IntercompanyObligationHorizonSettingDtoArray), ct).ConfigureAwait(false);
            return next;
        }
        finally { _gate.Release(); }
    }

    private string Scope(string tenantId)
    {
        var tenant = IntercompanyObligationHorizonStoreRules.Tenant(tenantId);
        if (tenants.ResolveCallerTenant() is { Length: > 0 } active && IntercompanyObligationHorizonStoreRules.Tenant(active) != tenant)
            throw new UnauthorizedAccessException("The caller is scoped to a different tenant.");
        return tenant;
    }

    private async Task<IReadOnlyList<IntercompanyObligationHorizonSettingDto>> ReadAsync(CancellationToken ct)
        => File.Exists(_path)
            ? JsonSerializer.Deserialize(await File.ReadAllTextAsync(_path, ct).ConfigureAwait(false),
                IntercompanyAmendmentJsonContext.Default.IntercompanyObligationHorizonSettingDtoArray) ?? []
            : [];

    private static IEnumerable<IntercompanyObligationHorizonSettingDto> Current(IEnumerable<IntercompanyObligationHorizonSettingDto> versions)
        => versions.GroupBy(item => item.SettingId).Select(group => group.MaxBy(item => item.Version)!);
}

/// <summary>Append-only checks shared by the file and PostgreSQL horizon-setting stores.</summary>
public static class IntercompanyObligationHorizonStoreRules
{
    public static string Tenant(string tenantId) => string.IsNullOrWhiteSpace(tenantId) || tenantId.Trim().Equals("all", StringComparison.OrdinalIgnoreCase)
        ? throw new UnauthorizedAccessException("A single tenant scope is required.")
        : tenantId.Trim().ToLowerInvariant();

    /// <summary>True for an identical retry of the current version; otherwise <paramref name="next"/> must append exactly one step.</summary>
    public static bool IsIdenticalRetry(IntercompanyObligationHorizonSettingDto? current, IntercompanyObligationHorizonSettingDto next, long expectedVersion)
    {
        ArgumentNullException.ThrowIfNull(next);
        if (current is not null && current.Version == next.Version && Serialize(current) == Serialize(next))
            return true;
        if ((current?.Version ?? 0) != expectedVersion)
            throw new InvalidOperationException("The horizon setting changed since it was read. Reload it before acting.");
        if (next.Version != expectedVersion + 1 || next.Events.Count != (current?.Events.Count ?? 0) + 1
            || next.ExpiryHorizonDays is < 0 or > IntercompanyObligationHorizonDefaults.MaximumDays
            || (current is not null && (current.SettingId != next.SettingId || current.CompanyId != next.CompanyId
                || current.ExpiryHorizonDays != next.ExpiryHorizonDays || !current.Events.SequenceEqual(next.Events.Take(current.Events.Count)))))
            throw new InvalidOperationException("A horizon setting version must append exactly one step and keep its retained identity, value and history.");
        return false;
    }

    public static void RequireTenant(string tenant, IntercompanyObligationHorizonSettingDto setting)
    {
        if (!string.Equals(Tenant(setting.TenantId), tenant, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("The horizon setting belongs to a different tenant.");
    }

    public static string Serialize(IntercompanyObligationHorizonSettingDto setting)
        => JsonSerializer.Serialize(setting, IntercompanyAmendmentJsonContext.Default.IntercompanyObligationHorizonSettingDto);

    public static IntercompanyObligationHorizonSettingDto Deserialize(string json)
        => JsonSerializer.Deserialize(json, IntercompanyAmendmentJsonContext.Default.IntercompanyObligationHorizonSettingDto)
            ?? throw new InvalidDataException("A retained horizon-setting payload is empty.");
}
