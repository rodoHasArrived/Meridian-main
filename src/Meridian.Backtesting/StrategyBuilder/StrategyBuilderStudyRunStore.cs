using System.Text.Json;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Contracts.Integrity;
using Meridian.Core.IO;
using Meridian.Storage.Archival;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>
/// Files of the background walk-forward studies: one record per study, replaced atomically as its
/// state changes, and one result file for each completed study.
/// </summary>
/// <remarks>
/// This is operational state, not a financial record or research evidence. Concurrency posture:
/// single writer. <see cref="StrategyBuilderStudyRunService"/> writes only while it holds
/// <see cref="WorkerLockPath"/>, one change at a time; any process may read. A record that cannot
/// be read, or that does not belong where it is, is counted, never run and never overwritten.
/// </remarks>
public sealed class StrategyBuilderStudyRunStore
{
    /// <summary>Finished studies kept for one tenant and company.</summary>
    public const int MaxFinished = 50;

    /// <summary>Largest request stored, in bytes. Every list reads the records, so they stay small.</summary>
    public const int MaxRequestBytes = 512 * 1024;

    /// <summary>Largest result stored, in bytes. A larger one is refused, never cut short.</summary>
    public const int MaxResultBytes = 8 * 1024 * 1024;

    internal const int RecordVersion = 1;
    private const string ResultSuffix = ".result.json";

    private readonly RootedPathGuard _paths;
    private readonly string _root;

    /// <param name="dataRoot">Data root under which the studies are kept.</param>
    public StrategyBuilderStudyRunStore(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        _paths = new RootedPathGuard(dataRoot);
        _root = Path.Combine(_paths.RootPath, "strategies", "builder-study-runs");
    }

    internal string WorkerLockPath => Path.Combine(_root, ".worker.lock");

    /// <summary>The company's readable records, oldest first, and how many could not be read. Opens no result.</summary>
    internal Task<(IReadOnlyList<StrategyBuilderStudyRunRecord> Records, int Unreadable)> ListAsync(
        string tenantId, string companyId, CancellationToken ct) =>
        ListDirectoryAsync(Path.Combine(_root, StrategyDefinitionStore.ScopeKey(tenantId, companyId)), ct);

    /// <summary>
    /// Every tenant's readable records, oldest first. For the worker's start-up only.
    /// </summary>
    /// <param name="throwOnReadFailure">
    /// True to throw when a file cannot be read now, so the caller can try again. A record whose
    /// content is not usable is always left out.
    /// </param>
    internal async Task<IReadOnlyList<StrategyBuilderStudyRunRecord>> ListAllAsync(bool throwOnReadFailure, CancellationToken ct)
    {
        var records = new List<StrategyBuilderStudyRunRecord>();
        if (Directory.Exists(_root))
        {
            foreach (var directory in Directory.EnumerateDirectories(_root))
                records.AddRange((await ListDirectoryAsync(directory, ct, throwOnReadFailure).ConfigureAwait(false)).Records);
        }

        return Sort(records);
    }

    /// <summary>One record, or whether a file is there that cannot be read. An identifier not in the stored form names nothing.</summary>
    internal async Task<(StrategyBuilderStudyRunRecord? Record, bool Unreadable)> ReadAsync(
        string tenantId, string companyId, string runId, CancellationToken ct) =>
        IsRunId(runId) ? await ReadFileAsync(RecordPath(tenantId, companyId, runId), ct).ConfigureAwait(false) : (null, false);

    /// <summary>
    /// One record for the worker, which must not take a file that is locked for a moment for a damaged
    /// one: a read failure throws, and only content that is not usable is reported as unreadable.
    /// </summary>
    internal Task<(StrategyBuilderStudyRunRecord? Record, bool Unreadable)> ReadForWorkerAsync(
        string tenantId, string companyId, string runId, CancellationToken ct) =>
        ReadFileAsync(RecordPath(tenantId, companyId, runId), ct, throwOnReadFailure: true);

    internal async Task WriteAsync(StrategyBuilderStudyRunRecord record, CancellationToken ct)
    {
        var path = Prepare(RecordPath(record.TenantId, record.CompanyId, record.RunId));
        await AtomicFileWriter.WriteAsync(
            path, JsonSerializer.Serialize(record, StrategyBuilderJsonContext.Default.StrategyBuilderStudyRunRecord), ct).ConfigureAwait(false);
    }

    /// <summary>Stores a result and returns the hash its record must carry before it is served.</summary>
    internal async Task<string> WriteResultAsync(StrategyBuilderStudyRunRecord record, byte[] result, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(result.Length, MaxResultBytes);
        var path = Prepare(ResultPath(record.TenantId, record.CompanyId, record.RunId));
        await AtomicFileWriter.WriteAsync(path, result, ct).ConfigureAwait(false);
        return Sha256Digest.Compute(result);
    }

    /// <summary>The stored result bytes, or null when they are missing, unreadable or not the ones the record names.</summary>
    internal async Task<byte[]?> ReadResultAsync(StrategyBuilderStudyRunRecord record, CancellationToken ct)
    {
        try
        {
            var path = ResultPath(record.TenantId, record.CompanyId, record.RunId);
            _paths.EnsurePath(path);
            if (new FileInfo(path) is not { Exists: true, Length: <= MaxResultBytes })
                return null;
            var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            return string.Equals(Sha256Digest.Compute(bytes), record.ResultSha256, StringComparison.Ordinal) ? bytes : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Removes the oldest finished studies beyond <see cref="MaxFinished"/>. Outstanding and unreadable ones stay.</summary>
    internal async Task PruneAsync(string tenantId, string companyId, CancellationToken ct)
    {
        var (records, _) = await ListAsync(tenantId, companyId, ct).ConfigureAwait(false);
        foreach (var record in records.Where(static record => record.IsFinished)
            .OrderByDescending(static record => record.FinishedAt ?? record.InterruptionNoticedAt ?? record.SubmittedAt)
            .ThenBy(static record => record.RunId, StringComparer.Ordinal)
            .Skip(MaxFinished))
        {
            // The record goes first: a result without a record is never served, and is cleared at the next start.
            Delete(RecordPath(tenantId, companyId, record.RunId));
            Delete(ResultPath(tenantId, companyId, record.RunId));
        }
    }

    /// <summary>Deletes results no completed record can vouch for: the host stopped between writing the two.</summary>
    internal void DeleteResult(StrategyBuilderStudyRunRecord record) =>
        Delete(ResultPath(record.TenantId, record.CompanyId, record.RunId));

    /// <summary>Deletes result files that have no record beside them.</summary>
    internal void DeleteOrphanResults()
    {
        if (!Directory.Exists(_root))
            return;
        foreach (var result in Directory.EnumerateDirectories(_root).SelectMany(static directory => Directory.EnumerateFiles(directory, "*" + ResultSuffix)))
        {
            if (!File.Exists(result[..^ResultSuffix.Length] + ".json"))
                Delete(result);
        }
    }

    internal static bool IsRunId(string? runId) =>
        Guid.TryParseExact(runId, "N", out var parsed) && string.Equals(parsed.ToString("N"), runId, StringComparison.Ordinal);

    private async Task<(IReadOnlyList<StrategyBuilderStudyRunRecord> Records, int Unreadable)> ListDirectoryAsync(
        string directory, CancellationToken ct, bool throwOnReadFailure = false)
    {
        var records = new List<StrategyBuilderStudyRunRecord>();
        var unreadable = 0;
        if (Directory.Exists(directory))
        {
            foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
            {
                if (path.EndsWith(ResultSuffix, StringComparison.Ordinal))
                    continue;
                var (record, failed) = await ReadFileAsync(path, ct, throwOnReadFailure).ConfigureAwait(false);
                if (record is not null)
                    records.Add(record);
                else if (failed)
                    unreadable++;
            }
        }

        return (Sort(records), unreadable);
    }

    private async Task<(StrategyBuilderStudyRunRecord? Record, bool Unreadable)> ReadFileAsync(
        string path, CancellationToken ct, bool throwOnReadFailure = false)
    {
        try
        {
            _paths.EnsurePath(path);
            var record = JsonSerializer.Deserialize(
                await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false),
                StrategyBuilderJsonContext.Default.StrategyBuilderStudyRunRecord);
            var usable = record is { Version: RecordVersion, Request.Backtest.Definition: not null }
                && IsRunId(record.RunId)
                && string.Equals(record.RunId, Path.GetFileNameWithoutExtension(path), StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(record.TenantId) && !string.IsNullOrWhiteSpace(record.CompanyId)
                && string.Equals(
                    StrategyDefinitionStore.ScopeKey(record.TenantId, record.CompanyId),
                    Path.GetFileName(Path.GetDirectoryName(path)), StringComparison.Ordinal)
                && Enum.IsDefined(record.Status)
                && (record.Status == StrategyBuilderStudyRunStatus.Completed) == (record.ResultSha256 is not null);
            return usable ? (record, false) : (null, true);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return (null, false);
        }
        catch (Exception ex) when (throwOnReadFailure && ex is (IOException or UnauthorizedAccessException))
        {
            throw;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException
            or InvalidOperationException or ArgumentException or StrategyDefinitionException)
        {
            return (null, true);
        }
    }

    private static IReadOnlyList<StrategyBuilderStudyRunRecord> Sort(IEnumerable<StrategyBuilderStudyRunRecord> records) =>
        [.. records.OrderBy(static record => record.SubmittedAt).ThenBy(static record => record.RunId, StringComparer.Ordinal)];

    private string Prepare(string path)
    {
        var directory = Path.GetDirectoryName(path)!;
        _paths.EnsurePath(directory);
        Directory.CreateDirectory(directory);
        _paths.EnsurePath(path);
        return path;
    }

    private void Delete(string path)
    {
        _paths.EnsurePath(path);
        if (File.Exists(path))
            File.Delete(path);
    }

    private string RecordPath(string tenantId, string companyId, string runId) => FilePath(tenantId, companyId, runId, ".json");

    private string ResultPath(string tenantId, string companyId, string runId) => FilePath(tenantId, companyId, runId, ResultSuffix);

    private string FilePath(string tenantId, string companyId, string runId, string suffix) =>
        IsRunId(runId)
            ? Path.Combine(_root, StrategyDefinitionStore.ScopeKey(tenantId, companyId), runId + suffix)
            : throw new ArgumentException("The study identifier is not usable.", nameof(runId));
}
