using System.Text;
using System.Text.Json;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Integrity;
using Meridian.Storage.Archival;

namespace Meridian.Storage.Integrations;

/// <summary>
/// File-backed provider-integration manifest, connection, payload, quarantine, and staging store.
/// </summary>
/// <remarks>
/// <para>
/// Manifest versions are immutable, digest-verified records. A per-manifest operating-system
/// file lock serializes version creation, legacy migration, and compare-and-set pointer updates
/// across store instances and processes. The lock remains held throughout durable writes.
/// </para>
/// <para>
/// Other entity saves use per-entity atomic replacement through <c>AtomicFileWriter</c>.
/// </para>
/// </remarks>
public sealed partial class FileProviderIntegrationManifestStore :
    IProviderIntegrationManifestStore,
    IProviderIntegrationIdentityDecisionStore,
    IIntegrationReviewStore,
    IProviderIntegrationTenantManifestStoreFactory
{
    private readonly string _rootPath;

    public FileProviderIntegrationManifestStore(string dataRoot)
    {
        var root = string.IsNullOrWhiteSpace(dataRoot) ? "data" : dataRoot;
        _rootPath = Path.Combine(root, "_integrations");
        Directory.CreateDirectory(_rootPath);
    }

    private FileProviderIntegrationManifestStore(string rootPath, bool useResolvedRootPath)
    {
        _rootPath = useResolvedRootPath
            ? rootPath
            : Path.Combine(rootPath, "_integrations");
        Directory.CreateDirectory(_rootPath);
    }

    public IProviderIntegrationManifestStore ForTenant(string tenantId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        return new FileProviderIntegrationManifestStore(
            Path.Combine(_rootPath, "tenants", HashSegment(tenantId.Trim())),
            useResolvedRootPath: true);
    }

    public Task SaveConnectionAsync(ProviderConnectionDto connection, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(connection.ConnectionId);

        return WriteAsync(GetConnectionPath(connection.ConnectionId), connection, ProviderIntegrationContractsJsonContext.Default.ProviderConnectionDto, ct);
    }

    public Task<ProviderConnectionDto?> GetConnectionAsync(string connectionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        return ReadAsync(GetConnectionPath(connectionId), ProviderIntegrationContractsJsonContext.Default.ProviderConnectionDto, ct);
    }

    public Task<IReadOnlyList<ProviderConnectionDto>> ListConnectionsAsync(CancellationToken ct = default)
        => ListAsync(GetDirectory("connections"), ProviderIntegrationContractsJsonContext.Default.ProviderConnectionDto, ct);

    public Task SaveConnectionLinkAsync(ManifestConnectionLinkDto link, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(link);
        ArgumentException.ThrowIfNullOrWhiteSpace(link.ConnectionId);
        return WriteAsync(
            Path.Combine(GetDirectory("connection-links"), $"{HashSegment(link.ConnectionId)}.json"),
            link, ProviderIntegrationContractsJsonContext.Default.ManifestConnectionLinkDto, ct);
    }

    public Task<IReadOnlyList<ManifestConnectionLinkDto>> ListConnectionLinksAsync(CancellationToken ct = default)
        => ListAsync(GetDirectory("connection-links"), ProviderIntegrationContractsJsonContext.Default.ManifestConnectionLinkDto, ct);

    public Task<RawIngestionPayloadDto?> GetRawPayloadAsync(string syncRunId, string payloadId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(syncRunId);
        ArgumentException.ThrowIfNullOrWhiteSpace(payloadId);

        return ReadAsync(
            GetSyncRunScopedPath("raw-payloads", syncRunId, payloadId),
            ProviderIntegrationContractsJsonContext.Default.RawIngestionPayloadDto,
            ct);
    }

    public Task SaveQuarantinedRecordAsync(QuarantinedRecordDto record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentException.ThrowIfNullOrWhiteSpace(record.SyncRunId);
        ArgumentException.ThrowIfNullOrWhiteSpace(record.QuarantineRecordId);

        return WriteAsync(
            GetSyncRunScopedPath("quarantine", record.SyncRunId, record.QuarantineRecordId),
            record,
            ProviderIntegrationContractsJsonContext.Default.QuarantinedRecordDto,
            ct);
    }

    public Task<IReadOnlyList<QuarantinedRecordDto>> ListQuarantinedRecordsAsync(string syncRunId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(syncRunId);
        return ListAsync(
            GetSyncRunScopedDirectory("quarantine", syncRunId),
            ProviderIntegrationContractsJsonContext.Default.QuarantinedRecordDto,
            ct);
    }

    public Task SaveQuarantineDecisionAsync(ProviderIntegrationQuarantineDecisionDto decision, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(decision);
        ArgumentException.ThrowIfNullOrWhiteSpace(decision.SyncRunId);
        ArgumentException.ThrowIfNullOrWhiteSpace(decision.DecisionId);

        return WriteAsync(
            GetSyncRunScopedPath("quarantine-decisions", decision.SyncRunId, decision.DecisionId),
            decision,
            ProviderIntegrationContractsJsonContext.Default.ProviderIntegrationQuarantineDecisionDto,
            ct);
    }

    public Task<IReadOnlyList<ProviderIntegrationQuarantineDecisionDto>> ListQuarantineDecisionsAsync(string syncRunId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(syncRunId);
        return ListAsync(
            GetSyncRunScopedDirectory("quarantine-decisions", syncRunId),
            ProviderIntegrationContractsJsonContext.Default.ProviderIntegrationQuarantineDecisionDto,
            ct);
    }

    public Task SaveStagingRecordAsync(IntegrationStagingRecordDto record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentException.ThrowIfNullOrWhiteSpace(record.SyncRunId);
        ArgumentException.ThrowIfNullOrWhiteSpace(record.StagingRecordId);

        return WriteAsync(
            GetSyncRunScopedPath("staging", record.SyncRunId, record.StagingRecordId),
            record,
            ProviderIntegrationContractsJsonContext.Default.IntegrationStagingRecordDto,
            ct);
    }

    public Task<IReadOnlyList<IntegrationStagingRecordDto>> ListStagingRecordsAsync(string syncRunId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(syncRunId);
        return ListAsync(
            GetSyncRunScopedDirectory("staging", syncRunId),
            ProviderIntegrationContractsJsonContext.Default.IntegrationStagingRecordDto,
            ct);
    }

    public Task SaveReconciliationHandoffRecordAsync(ProviderIntegrationReconciliationHandoffRecordDto record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentException.ThrowIfNullOrWhiteSpace(record.ConnectionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(record.HandoffId);
        ArgumentException.ThrowIfNullOrWhiteSpace(record.StagingRecordId);

        return WriteAsync(
            GetConnectionScopedPath("reconciliation-handoffs", record.ConnectionId, $"{record.HandoffId}-{record.StagingRecordId}"),
            record,
            ProviderIntegrationContractsJsonContext.Default.ProviderIntegrationReconciliationHandoffRecordDto,
            ct);
    }

    public async Task<IReadOnlyList<ProviderIntegrationReconciliationHandoffRecordDto>> ListReconciliationHandoffRecordsAsync(
        string connectionId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        var legacy = await ListAsync(GetConnectionScopedDirectory("reconciliation-handoffs", connectionId),
            ProviderIntegrationContractsJsonContext.Default.ProviderIntegrationReconciliationHandoffRecordDto, ct).ConfigureAwait(false);
        var groups = await ListAsync(GetConnectionScopedDirectory("review-groups", connectionId),
            ProviderIntegrationContractsJsonContext.Default.IReadOnlyListProviderIntegrationReconciliationHandoffRecordDto, ct).ConfigureAwait(false);
        return [.. legacy, .. groups.SelectMany(group => group)];
    }

    public async Task<bool> TryRetainAsync(IReadOnlyList<ProviderIntegrationReconciliationHandoffRecordDto> records, CancellationToken ct)
    {
        var first = records.First();
        if (records.Any(row => row.ConnectionId != first.ConnectionId || row.HandoffId != first.HandoffId || row.Destination is null))
            throw new InvalidDataException("A review group must have one connection, one approval and a destination for every row.");
        var directory = GetConnectionScopedDirectory("review-groups", first.ConnectionId);
        await using var lease = await Meridian.Core.IO.ExclusiveFileLock.AcquireAsync(
            Path.Combine(directory, "review.lock"), TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        var existing = await ListReconciliationHandoffRecordsAsync(first.ConnectionId, ct).ConfigureAwait(false);
        var staged = existing.Select(row => row.StagingRecordId).ToHashSet(StringComparer.Ordinal);
        var transactions = existing.Select(row => row.Destination?.TransactionKey).OfType<string>().ToHashSet(StringComparer.Ordinal);
        if (existing.Any(row => row.HandoffId == first.HandoffId) ||
            records.Any(row => !staged.Add(row.StagingRecordId) ||
                (row.Destination?.TransactionKey is { } key && !transactions.Add(key))))
            return false;
        await WriteAsync(GetConnectionScopedPath("review-groups", first.ConnectionId, first.HandoffId), records,
            ProviderIntegrationContractsJsonContext.Default.IReadOnlyListProviderIntegrationReconciliationHandoffRecordDto, ct).ConfigureAwait(false);
        return true;
    }

    public Task<ProviderIntegrationSyncRunDto?> GetSyncRunAsync(string syncRunId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(syncRunId);
        return ReadAsync(GetSyncRunPath(syncRunId), ProviderIntegrationContractsJsonContext.Default.ProviderIntegrationSyncRunDto, ct);
    }

    public async Task<IReadOnlyList<ProviderIntegrationSyncRunDto>> ListSyncRunsAsync(string connectionId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        var syncRuns = await ListAsync(
            GetDirectory("sync-runs"),
            ProviderIntegrationContractsJsonContext.Default.ProviderIntegrationSyncRunDto,
            ct).ConfigureAwait(false);
        return syncRuns
            .Where(syncRun => StringComparer.Ordinal.Equals(syncRun.ConnectionId, connectionId))
            .OrderByDescending(syncRun => syncRun.StartedAt)
            .ThenBy(syncRun => syncRun.SyncRunId, StringComparer.Ordinal)
            .ToArray();
    }

    private string GetManifestPath(string manifestId) => Path.Combine(GetDirectory("manifests"), $"{HashSegment(manifestId)}.json");

    private string GetConnectionPath(string connectionId) => Path.Combine(GetDirectory("connections"), $"{HashSegment(connectionId)}.json");

    private string GetSyncRunPath(string syncRunId) => Path.Combine(GetDirectory("sync-runs"), $"{HashSegment(syncRunId)}.json");

    private string GetSyncRunScopedPath(string category, string syncRunId, string recordId)
        => Path.Combine(GetSyncRunScopedDirectory(category, syncRunId), $"{HashSegment(recordId)}.json");

    private string GetSyncRunScopedDirectory(string category, string syncRunId)
        => Path.Combine(GetDirectory(category), HashSegment(syncRunId));

    private string GetConnectionScopedPath(string category, string connectionId, string recordId)
        => Path.Combine(GetConnectionScopedDirectory(category, connectionId), $"{HashSegment(recordId)}.json");

    private string GetConnectionScopedDirectory(string category, string connectionId)
        => Path.Combine(GetDirectory(category), HashSegment(connectionId));

    private string GetDirectory(string category)
    {
        var directory = Path.Combine(_rootPath, category);
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static async Task WriteAsync<TValue>(
        string path,
        TValue value,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TValue> jsonTypeInfo,
        CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(value, jsonTypeInfo);
        await AtomicFileWriter.WriteAsync(path, json, ct).ConfigureAwait(false);
    }

    private static async Task<TValue?> ReadAsync<TValue>(
        string path,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TValue> jsonTypeInfo,
        CancellationToken ct)
    {
        if (!File.Exists(path))
        {
            return default;
        }

        var json = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize(json, jsonTypeInfo);
    }

    private static async Task<IReadOnlyList<TValue>> ListAsync<TValue>(
        string directory,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TValue> jsonTypeInfo,
        CancellationToken ct)
    {
        if (!Directory.Exists(directory))
        {
            return Array.Empty<TValue>();
        }

        var records = new List<TValue>();
        foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            var record = await ReadAsync(file, jsonTypeInfo, ct).ConfigureAwait(false);
            if (record is not null)
            {
                records.Add(record);
            }
        }

        return records;
    }

    private static string HashSegment(string value)
        => Sha256Digest.ComputeUtf8(value);
}
