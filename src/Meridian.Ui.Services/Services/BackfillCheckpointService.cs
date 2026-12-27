using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using DataGranularityExtensions = Meridian.Infrastructure.Adapters.Core.DataGranularityExtensions;
using Meridian.Storage.Archival;

namespace Meridian.Ui.Services;

/// <summary>
/// Service that tracks backfill job progress with checkpoint/resume support.
/// Persists per-symbol progress to disk so interrupted jobs can be resumed.
/// </summary>
public sealed class BackfillCheckpointService
{
    private static readonly Lazy<BackfillCheckpointService> _instance = new(() => new BackfillCheckpointService());
    private readonly string _checkpointDir;
    private readonly Dictionary<string, JobGate> _jobGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _jobGateSync = new();
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static BackfillCheckpointService Instance => _instance.Value;

    private BackfillCheckpointService() : this(null) { }

    internal BackfillCheckpointService(string? checkpointDirectory)
    {
        _checkpointDir = checkpointDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Meridian",
            "backfill-checkpoints");

        if (!Directory.Exists(_checkpointDir))
        {
            Directory.CreateDirectory(_checkpointDir);
        }
    }

    /// <summary>
    /// Creates a new checkpoint for a backfill job.
    /// </summary>
    public Task<BackfillCheckpoint> CreateCheckpointAsync(
        string jobId,
        string provider,
        string[] symbols,
        DateTime fromDate,
        DateTime toDate,
        CancellationToken ct = default) =>
        CreateCheckpointAsync(jobId, provider, symbols, fromDate, toDate, granularity: null, hostKey: null, ct);

    /// <summary>Only versioned requests with a known interval are safe to resume.</summary>
    public Task<BackfillCheckpoint> CreateCheckpointAsync(
        string jobId,
        string provider,
        string[] symbols,
        DateTime fromDate,
        DateTime toDate,
        string? granularity,
        string? hostKey,
        CancellationToken ct = default) =>
        CreateCheckpointAsync(jobId, provider, symbols, fromDate, toDate, granularity, hostKey, null, ct);

    internal async Task<BackfillCheckpoint> CreateCheckpointAsync(
        string jobId,
        string provider,
        string[] symbols,
        DateTime fromDate,
        DateTime toDate,
        string? granularity,
        string? hostKey,
        string? operatorKey,
        CancellationToken ct = default)
    {
        if (granularity is not null && !DataGranularityExtensions.TryParseValue(granularity, out _))
            throw new ArgumentException("Select a supported backfill interval.", nameof(granularity));

        var gate = await AcquireJobGateAsync(jobId, ct).ConfigureAwait(false);
        try
        {
            var checkpoint = new BackfillCheckpoint
            {
                JobId = jobId,
                RequestVersion = granularity is null ? null : BackfillCheckpoint.CurrentRequestVersion,
                Granularity = granularity,
                HostKey = hostKey,
                OperatorKey = operatorKey,
                Provider = provider,
                FromDate = fromDate,
                ToDate = toDate,
                CreatedAt = DateTime.UtcNow,
                Status = CheckpointStatus.InProgress,
                SymbolCheckpoints = symbols.Select(s => new SymbolCheckpoint
                {
                    Symbol = s,
                    Status = SymbolCheckpointStatus.Pending,
                    BarsDownloaded = 0,
                    RetryCount = 0
                }).ToList()
            };

            await SaveCheckpointAsync(checkpoint, ct);
            return checkpoint;
        }
        finally
        {
            gate.Dispose();
        }
    }

    /// <summary>
    /// Updates the progress for a specific symbol within a job.
    /// </summary>
    public async Task UpdateSymbolProgressAsync(
        string jobId,
        string symbol,
        SymbolCheckpointStatus status,
        int barsDownloaded,
        string? lastDate = null,
        string? errorMessage = null,
        CancellationToken ct = default)
    {
        var gate = await AcquireJobGateAsync(jobId, ct).ConfigureAwait(false);
        try
        {
            var checkpoint = await LoadCheckpointAsync(jobId, ct);
            if (checkpoint == null)
                return;

            var symbolCp = checkpoint.SymbolCheckpoints.FirstOrDefault(
                s => string.Equals(s.Symbol, symbol, StringComparison.OrdinalIgnoreCase));

            if (symbolCp != null)
            {
                symbolCp.Status = status;
                symbolCp.BarsDownloaded = barsDownloaded;
                symbolCp.LastProcessedDate = lastDate;
                symbolCp.ErrorMessage = errorMessage;
                symbolCp.LastUpdated = DateTime.UtcNow;

                if (status == SymbolCheckpointStatus.Completed)
                {
                    symbolCp.CompletedAt = DateTime.UtcNow;
                }
                else if (status == SymbolCheckpointStatus.Failed)
                {
                    symbolCp.RetryCount++;
                }
            }

            // Update overall status
            var allCompleted = checkpoint.SymbolCheckpoints.All(
                s => s.Status is SymbolCheckpointStatus.Completed or SymbolCheckpointStatus.Skipped);
            var anyFailed = checkpoint.SymbolCheckpoints.Any(
                s => s.Status == SymbolCheckpointStatus.Failed);

            if (allCompleted)
            {
                checkpoint.Status = CheckpointStatus.Completed;
                checkpoint.CompletedAt = DateTime.UtcNow;
            }
            else if (anyFailed && checkpoint.SymbolCheckpoints.All(
                s => s.Status is SymbolCheckpointStatus.Completed or SymbolCheckpointStatus.Failed or SymbolCheckpointStatus.Skipped))
            {
                checkpoint.Status = CheckpointStatus.PartiallyCompleted;
                checkpoint.CompletedAt = DateTime.UtcNow;
            }

            if (checkpoint.RequestVersion is null)
                checkpoint.TotalBarsDownloaded = checkpoint.SymbolCheckpoints.Sum(s => (long)s.BarsDownloaded);
            await SaveCheckpointAsync(checkpoint, ct);
        }
        finally
        {
            gate.Dispose();
        }
    }

    /// <summary>
    /// Record one response atomically. An interrupted retry keeps its original job ID
    /// and all previously confirmed symbols. Only this request's rows may advance.
    /// </summary>
    internal async Task RecordAttemptAsync(BackfillProgress progress, CancellationToken ct = default)
    {
        using var gate = await AcquireJobGateAsync(progress.JobId, ct).ConfigureAwait(false);
        var checkpoint = await LoadCheckpointAsync(progress.JobId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The local recovery file is unavailable. Review host coverage before retrying.");
        var updates = (progress.SymbolProgress ?? []).ToDictionary(s => s.Symbol, StringComparer.OrdinalIgnoreCase);
        var now = DateTime.UtcNow;
        foreach (var row in checkpoint.SymbolCheckpoints)
        {
            if (row.Status is SymbolCheckpointStatus.Completed or SymbolCheckpointStatus.Skipped ||
                !updates.TryGetValue(row.Symbol, out var update))
                continue;

            row.Status = update.Status switch
            {
                SymbolBackfillStatus.Completed => SymbolCheckpointStatus.Completed,
                SymbolBackfillStatus.Skipped => SymbolCheckpointStatus.Skipped,
                SymbolBackfillStatus.Failed => SymbolCheckpointStatus.Failed,
                _ => SymbolCheckpointStatus.Pending
            };
            row.LastUpdated = now;
            row.ErrorMessage = update.ErrorMessage;
            row.BarsDownloaded = update.BarsDownloaded;
            row.CompletedAt = update.CompletedAt;
            if (row.Status == SymbolCheckpointStatus.Failed)
                row.RetryCount++;
        }

        var pending = checkpoint.PendingCount;
        checkpoint.Status = pending == 0 && progress.Status == BackfillJobStatus.Completed ? CheckpointStatus.Completed
            : pending > 0 && pending < checkpoint.SymbolCheckpoints.Count ? CheckpointStatus.PartiallyCompleted
            : CheckpointStatus.Failed;
        checkpoint.ErrorMessage = progress.ErrorMessage;
        checkpoint.CompletedAt = now;
        // The host reports new writes for the whole attempt. Symbol counts include
        // revalidated, already-durable rows and therefore cannot be summed as writes.
        checkpoint.TotalBarsDownloaded = checked(checkpoint.TotalBarsDownloaded + progress.DownloadedBars);
        await SaveCheckpointAsync(checkpoint, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Marks a job as failed.
    /// </summary>
    public async Task MarkJobFailedAsync(
        string jobId,
        string errorMessage,
        CancellationToken ct = default)
    {
        var gate = await AcquireJobGateAsync(jobId, ct).ConfigureAwait(false);
        try
        {
            var checkpoint = await LoadCheckpointAsync(jobId, ct);
            if (checkpoint == null)
                return;

            checkpoint.Status = CheckpointStatus.Failed;
            checkpoint.ErrorMessage = errorMessage;
            checkpoint.CompletedAt = DateTime.UtcNow;

            await SaveCheckpointAsync(checkpoint, ct);
        }
        finally
        {
            gate.Dispose();
        }
    }

    /// <summary>
    /// Gets all incomplete jobs that can be resumed.
    /// </summary>
    public async Task<IReadOnlyList<BackfillCheckpoint>> GetResumableJobsAsync(
        CancellationToken ct = default)
    {
        var jobs = await ReadCheckpointsAsync(ct).ConfigureAwait(false);
        return jobs.Where(c => c.Status is CheckpointStatus.InProgress or CheckpointStatus.Failed or CheckpointStatus.PartiallyCompleted)
            .OrderByDescending(c => c.CreatedAt).ToList();
    }

    /// <summary>
    /// Gets the symbols that still need processing for a resumable job.
    /// </summary>
    public async Task<string[]> GetPendingSymbolsAsync(
        string jobId,
        CancellationToken ct = default)
    {
        var checkpoint = await LoadCheckpointAsync(jobId, ct);
        if (checkpoint == null)
            return Array.Empty<string>();

        return checkpoint.GetRemainingSymbols();
    }

    /// <summary>
    /// Gets the last checkpoint for a specific job.
    /// </summary>
    public Task<BackfillCheckpoint?> LoadCheckpointAsync(
        string jobId,
        CancellationToken ct = default)
    {
        return LoadCheckpointFromFileAsync(GetCheckpointPath(jobId), ct);
    }

    /// <summary>
    /// Gets execution history with optional limit.
    /// </summary>
    public async Task<IReadOnlyList<BackfillCheckpoint>> GetHistoryAsync(
        int limit = 20,
        CancellationToken ct = default)
    {
        var all = await ReadCheckpointsAsync(ct).ConfigureAwait(false);
        return all.OrderByDescending(c => c.CreatedAt).Take(limit).ToList();
    }

    private async Task<List<BackfillCheckpoint>> ReadCheckpointsAsync(CancellationToken ct)
    {
        var all = new List<BackfillCheckpoint>();
        if (!Directory.Exists(_checkpointDir))
            return all;

        foreach (var file in Directory.EnumerateFiles(_checkpointDir, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            if (await LoadCheckpointFromFileAsync(file, ct).ConfigureAwait(false) is { } checkpoint)
                all.Add(checkpoint);
        }

        return all;
    }

    /// <summary>
    /// Deletes old completed checkpoints beyond retention period.
    /// </summary>
    public Task CleanupOldCheckpointsAsync(
        int retentionDays = 30,
        CancellationToken ct = default)
    {
        if (!Directory.Exists(_checkpointDir))
            return Task.CompletedTask;

        var cutoff = DateTime.UtcNow.AddDays(-retentionDays);

        foreach (var file in Directory.GetFiles(_checkpointDir, "*.json"))
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                var lastWrite = File.GetLastWriteTimeUtc(file);
                if (lastWrite < cutoff)
                {
                    File.Delete(file);
                }
            }
            catch
            {
                // Skip files we can't access
            }
        }

        return Task.CompletedTask;
    }

    internal int ActiveJobGateCount
    {
        get
        {
            lock (_jobGateSync)
                return _jobGates.Count;
        }
    }

    internal async Task<IDisposable> AcquireJobGateAsync(string jobId, CancellationToken ct = default)
    {
        JobGate gate;
        lock (_jobGateSync)
        {
            if (!_jobGates.TryGetValue(jobId, out gate!))
            {
                gate = new JobGate();
                _jobGates.Add(jobId, gate);
            }
            // Waiters own a reference before they wait, including cancellable waiters.
            gate.References++;
        }

        try
        {
            await gate.Semaphore.WaitAsync(ct).ConfigureAwait(false);
            return new JobGateLease(this, jobId, gate);
        }
        catch
        {
            ReleaseJobGateReference(jobId, gate);
            throw;
        }
    }

    private void ReleaseJobGateReference(string jobId, JobGate gate)
    {
        lock (_jobGateSync)
        {
            if (--gate.References == 0)
            {
                _jobGates.Remove(jobId);
                gate.Semaphore.Dispose();
            }
        }
    }

    private sealed class JobGate
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int References { get; set; }
    }

    private sealed class JobGateLease(BackfillCheckpointService owner, string jobId, JobGate gate) : IDisposable
    {
        private BackfillCheckpointService? _owner = owner;

        public void Dispose()
        {
            var currentOwner = Interlocked.Exchange(ref _owner, null);
            if (currentOwner == null)
                return;
            gate.Semaphore.Release();
            currentOwner.ReleaseJobGateReference(jobId, gate);
        }
    }

    private string GetCheckpointPath(string jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId) || jobId.IndexOfAny(['/', '\\', ':']) >= 0 || jobId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("Invalid checkpoint identifier.", nameof(jobId));
        return Path.Combine(_checkpointDir, $"{jobId}.json");
    }

    private async Task SaveCheckpointAsync(BackfillCheckpoint checkpoint, CancellationToken ct)
    {
        var path = GetCheckpointPath(checkpoint.JobId);
        var json = JsonSerializer.Serialize(checkpoint, _jsonOptions);
        await AtomicFileWriter.WriteAsync(path, json, ct).ConfigureAwait(false);
    }

    private async Task<BackfillCheckpoint?> LoadCheckpointFromFileAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path))
            return null;

        try
        {
            var json = await File.ReadAllTextAsync(path, ct);
            var checkpoint = JsonSerializer.Deserialize<BackfillCheckpoint>(json, _jsonOptions);
            if (checkpoint?.SymbolCheckpoints is null || checkpoint.SymbolCheckpoints.Any(s => s is null) ||
                string.IsNullOrWhiteSpace(checkpoint.JobId) ||
                !string.Equals(checkpoint.JobId, Path.GetFileNameWithoutExtension(path), StringComparison.Ordinal))
                return null;
            return checkpoint;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>
/// Represents a full backfill job checkpoint with per-symbol progress.
/// </summary>
public sealed class BackfillCheckpoint
{
    public const int CurrentRequestVersion = 1;

    // Absent on older checkpoints. A missing interval cannot be reconstructed from the
    // current workspace filter or from the host's default for a new request.
    [JsonPropertyName("requestVersion")]
    public int? RequestVersion { get; set; }

    [JsonPropertyName("granularity")]
    public string? Granularity { get; set; }

    [JsonPropertyName("hostKey")]
    public string? HostKey { get; set; }

    // Partition local recovery by company and operator without retaining their names.
    // This is a display and replay guard. The host still authorizes every request.
    [JsonPropertyName("operatorKey")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OperatorKey { get; set; }

    public string? CheckResumeHost(string currentHostKey) => ResumeBlockReason ??
        (string.Equals(HostKey, currentHostKey, StringComparison.Ordinal)
            ? null : "Different host. Reconnect to the original host or start a new request.");

    [JsonIgnore]
    public string? ResumeBlockReason
    {
        get
        {
            if (RequestVersion != CurrentRequestVersion || !DataGranularityExtensions.TryParseValue(Granularity, out _))
                return "Original interval unavailable. Review the dates and select an interval for a new request.";
            if (string.IsNullOrWhiteSpace(HostKey))
                return "Original host unavailable. Review the request on this host before starting again.";
            if (string.IsNullOrWhiteSpace(Provider) || FromDate == default || ToDate < FromDate ||
                SymbolCheckpoints.Any(s => string.IsNullOrWhiteSpace(s.Symbol) || !Enum.IsDefined(s.Status)) ||
                SymbolCheckpoints.Select(s => s.Symbol).Distinct(StringComparer.OrdinalIgnoreCase).Count() != SymbolCheckpoints.Count)
                return "Incomplete request details. Review the provider, symbols and dates for a new request.";
            if (Status is not (CheckpointStatus.InProgress or CheckpointStatus.PartiallyCompleted or CheckpointStatus.Failed) ||
                PendingCount == 0)
                return "This checkpoint has no remaining work to resume.";
            return null;
        }
    }

    [JsonPropertyName("jobId")]
    public string JobId { get; set; } = string.Empty;

    [JsonPropertyName("provider")]
    public string Provider { get; set; } = string.Empty;

    [JsonPropertyName("fromDate")]
    public DateTime FromDate { get; set; }

    [JsonPropertyName("toDate")]
    public DateTime ToDate { get; set; }

    [JsonPropertyName("createdAt")]
    public DateTime CreatedAt { get; set; }

    [JsonPropertyName("completedAt")]
    public DateTime? CompletedAt { get; set; }

    [JsonPropertyName("status")]
    public CheckpointStatus Status { get; set; }

    [JsonPropertyName("errorMessage")]
    public string? ErrorMessage
    {
        get;
        set => field = BackfillResultEvidence.SafeDiagnostic(value);
    }

    [JsonPropertyName("totalBarsDownloaded")]
    public long TotalBarsDownloaded { get; set; }

    [JsonPropertyName("symbolCheckpoints")]
    public List<SymbolCheckpoint> SymbolCheckpoints { get; set; } = new();

    /// <summary>
    /// Gets the number of completed symbols.
    /// </summary>
    [JsonIgnore]
    public int CompletedCount => SymbolCheckpoints.Count(
        s => s.Status == SymbolCheckpointStatus.Completed);

    /// <summary>
    /// Gets the number of failed symbols.
    /// </summary>
    [JsonIgnore]
    public int FailedCount => SymbolCheckpoints.Count(
        s => s.Status == SymbolCheckpointStatus.Failed);

    /// <summary>
    /// Gets the number of pending symbols.
    /// </summary>
    [JsonIgnore]
    public int PendingCount => SymbolCheckpoints.Count(NeedsRecovery);

    public string[] GetRemainingSymbols() => SymbolCheckpoints.Where(NeedsRecovery).Select(s => s.Symbol).ToArray();

    private static bool NeedsRecovery(SymbolCheckpoint symbol) =>
        symbol.Status is SymbolCheckpointStatus.Pending or SymbolCheckpointStatus.Downloading or SymbolCheckpointStatus.Failed;

    /// <summary>
    /// Gets overall progress as a percentage.
    /// </summary>
    [JsonIgnore]
    public double ProgressPercent => SymbolCheckpoints.Count > 0
        ? (SymbolCheckpoints.Count - PendingCount) * 100.0 / SymbolCheckpoints.Count
        : 0;
}

/// <summary>
/// Per-symbol checkpoint within a backfill job.
/// </summary>
public sealed class SymbolCheckpoint
{
    [JsonPropertyName("symbol")]
    public string Symbol { get; set; } = string.Empty;

    [JsonPropertyName("status")]
    public SymbolCheckpointStatus Status { get; set; }

    [JsonPropertyName("barsDownloaded")]
    public int BarsDownloaded { get; set; }

    [JsonPropertyName("lastProcessedDate")]
    public string? LastProcessedDate { get; set; }

    [JsonPropertyName("errorMessage")]
    public string? ErrorMessage
    {
        get;
        set => field = BackfillResultEvidence.SafeDiagnostic(value);
    }

    [JsonPropertyName("retryCount")]
    public int RetryCount { get; set; }

    [JsonPropertyName("lastUpdated")]
    public DateTime? LastUpdated { get; set; }

    [JsonPropertyName("completedAt")]
    public DateTime? CompletedAt { get; set; }
}

/// <summary>
/// Overall checkpoint status.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CheckpointStatus : byte
{
    InProgress,
    Completed,
    PartiallyCompleted,
    Failed,
    Cancelled
}

/// <summary>
/// Per-symbol checkpoint status.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SymbolCheckpointStatus : byte
{
    Pending,
    Downloading,
    Completed,
    Failed,
    Skipped
}
