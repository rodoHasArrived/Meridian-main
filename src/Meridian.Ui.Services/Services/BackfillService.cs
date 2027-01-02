using System;
using System.Collections.ObjectModel;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Integrity;

namespace Meridian.Ui.Services;

/// <summary>
/// Service for managing backfill operations with progress tracking.
/// Uses real API integration with the core Meridian service.
/// </summary>
public sealed class BackfillService
{
    private static readonly Lazy<BackfillService> _instance = new(() => new BackfillService());
    private readonly NotificationService _notificationService;
    private readonly BackfillApiService _backfillApiService;
    private readonly BackfillCheckpointService _checkpointService;
    private readonly Func<(string? Company, string Actor, bool Development)?>? _operatorScope;
    private BackfillProgress? _currentProgress;
    private CancellationTokenSource? _cancellationTokenSource;
    private string? _operationOperatorKey;
    private DateTime _startTime;
    private long _totalBarsDownloaded;
    private readonly object _operationLock = new();

    public static BackfillService Instance => _instance.Value;

    private BackfillService() : this(new BackfillApiService(), BackfillCheckpointService.Instance) { }

    public BackfillService(BackfillApiService backfillApiService, BackfillCheckpointService checkpointService,
        Func<(string? Company, string Actor, bool Development)?>? operatorScope = null)
    {
        _notificationService = NotificationService.Instance;
        _backfillApiService = backfillApiService;
        _checkpointService = checkpointService;
        _operatorScope = operatorScope;
    }

    private string? OperatorKey()
    {
        if (_operatorScope?.Invoke() is not { } identity || string.IsNullOrWhiteSpace(identity.Actor))
            return null;
        var material = System.Text.Json.JsonSerializer.Serialize(new
        {
            identity.Development,
            Company = identity.Company?.Trim(),
            Actor = identity.Actor.Trim()
        });
        return Sha256Digest.ComputeUtf8(material);
    }

    private string? RequiredOperatorKey() => _operatorScope is null ? null :
        OperatorKey() ?? throw new InvalidOperationException("Sign in before starting or resuming a backfill.");

    private bool IsCurrentOperator(string? key) =>
        _operatorScope is null ? key is null : key is not null && key == OperatorKey();

    /// <summary>A local partition for invalidating restored views. Never grants access to a host.</summary>
    public string? CurrentOperatorKey => OperatorKey();

    /// <summary>
    /// Public constructor for direct instantiation.
    /// </summary>
    public BackfillService(bool useInstance = false) : this()
    {
        if (useInstance)
        {
            throw new InvalidOperationException("Use BackfillService.Instance for singleton access");
        }
    }

    /// <summary>
    /// Gets the current backfill progress.
    /// </summary>
    public BackfillProgress? CurrentProgress => IsCurrentOperator(_requestOperatorKey) ? _currentProgress : null;

    /// <summary>True only when the displayed request belongs to the currently configured service.</summary>
    public bool IsCurrentRequestOnActiveHost =>
        _requestHostKey is not null && _requestHostKey == _backfillApiService.CurrentHostKey &&
        IsCurrentOperator(_requestOperatorKey);

    private string? _requestHostKey;
    private string? _requestOperatorKey;
    private RequestScope? _requestScope;
    public sealed record RequestScope(DateTime From, DateTime To, string Interval, bool UseRetainedCoverage);

    /// <summary>Retain the submitted range across view activation, only for the selected host.</summary>
    public RequestScope? CurrentRequestScope => IsCurrentRequestOnActiveHost ? _requestScope : null;

    /// <summary>
    /// Gets whether a backfill is currently running.
    /// </summary>
    public bool IsRunning => _currentProgress?.Status == BackfillJobStatus.Running;

    /// <summary>
    /// Gets whether a backfill is paused.
    /// </summary>
    public bool IsPaused => _currentProgress?.Status == BackfillJobStatus.Paused;

    /// <summary>
    /// Gets the download speed in bars per second.
    /// </summary>
    public double BarsPerSecond
    {
        get
        {
            if (_currentProgress == null || !IsRunning)
                return 0;
            var elapsed = DateTime.UtcNow - _startTime;
            return elapsed.TotalSeconds > 0
                ? _totalBarsDownloaded / elapsed.TotalSeconds
                : 0;
        }
    }

    /// <summary>
    /// Gets the estimated time remaining.
    /// </summary>
    public TimeSpan? EstimatedTimeRemaining
    {
        get
        {
            if (_currentProgress == null || !IsRunning)
                return null;
            var speed = BarsPerSecond;
            if (speed <= 0 || _currentProgress.TotalBars <= _currentProgress.DownloadedBars)
                return null;

            var remainingBars = _currentProgress.TotalBars - _currentProgress.DownloadedBars;
            return TimeSpan.FromSeconds(remainingBars / speed);
        }
    }

    /// <summary>
    /// Starts a new backfill operation using the real API.
    /// </summary>
    public Task StartBackfillAsync(
        string[] symbols,
        string provider,
        DateTime fromDate,
        DateTime toDate,
        string granularity = "Daily",
        Action<BackfillProgress>? progressCallback = null, CancellationToken ct = default) =>
        StartBackfillAsync(symbols, provider, fromDate, toDate, granularity, resumeFromCheckpoint: false, progressCallback, ct);

    public Task StartBackfillAsync(
        string[] symbols,
        string provider,
        DateTime fromDate,
        DateTime toDate,
        string granularity,
        bool resumeFromCheckpoint,
        Action<BackfillProgress>? progressCallback = null,
        CancellationToken ct = default) =>
        RunExclusiveAsync(async (owner, token) =>
        {
            var requested = symbols.Select(s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (requested.Length == 0 || requested.Any(string.IsNullOrWhiteSpace) ||
                string.IsNullOrWhiteSpace(provider) || fromDate == default || toDate < fromDate ||
                string.IsNullOrWhiteSpace(granularity))
                throw new ArgumentException("Select a provider, symbols, interval and valid date range.");
            var endpoint = _backfillApiService.Endpoint;
            var checkpoint = await _checkpointService.CreateCheckpointAsync(
                Guid.NewGuid().ToString(), provider, requested, fromDate, toDate, granularity,
                BackfillApiService.HostKey(endpoint.BaseUrl), owner, token);
            await RunBackfillAsync(endpoint, checkpoint, resumeFromCheckpoint, progressCallback, token);
        }, ct);

    private async Task RunExclusiveAsync(Func<string?, CancellationToken, Task> run, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var owner = RequiredOperatorKey();
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_operationLock)
        {
            if (_cancellationTokenSource is not null)
                throw new InvalidOperationException("A backfill operation is already running");
            // Cancellation belongs to the operator who began checkpoint I/O.
            // The visible progress may still describe the previous request.
            _operationOperatorKey = owner;
            _cancellationTokenSource = operation;
        }

        try
        {
            await run(owner, operation.Token);
        }
        finally
        {
            lock (_operationLock)
            {
                _cancellationTokenSource = null;
                _operationOperatorKey = null;
            }
        }
    }

    private async Task RunBackfillAsync(
        ApiEndpointConfiguration endpoint,
        BackfillCheckpoint checkpoint,
        bool resumeFromCheckpoint,
        Action<BackfillProgress>? progressCallback,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsCurrentOperator(checkpoint.OperatorKey))
            throw new InvalidOperationException("Recovery requires the original operator and company.");
        var symbols = checkpoint.GetRemainingSymbols();
        _startTime = DateTime.UtcNow;
        _totalBarsDownloaded = 0;
        var progress = new BackfillProgress
        {
            JobId = checkpoint.JobId,
            Status = BackfillJobStatus.Running,
            TotalSymbols = symbols.Length,
            StartedAt = _startTime,
            CurrentProvider = checkpoint.Provider,
            SymbolProgress = symbols.Select(s => new SymbolBackfillProgress { Symbol = s }).ToArray()
        };
        _requestHostKey = checkpoint.HostKey;
        _requestOperatorKey = checkpoint.OperatorKey;
        _requestScope = new(checkpoint.FromDate, checkpoint.ToDate, checkpoint.Granularity!, resumeFromCheckpoint);
        _currentProgress = progress;
        ProgressUpdated?.Invoke(this, new BackfillProgressEventArgs { Progress = progress });

        Exception? error = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!IsCurrentOperator(checkpoint.OperatorKey))
                throw new InvalidOperationException("The operator changed before submission. Review the original request.");
            var result = await _backfillApiService.RunAtHostAsync(
                endpoint, checkpoint.Provider, symbols,
                checkpoint.FromDate.ToString(FormatHelpers.IsoDateFormat, System.Globalization.CultureInfo.InvariantCulture),
                checkpoint.ToDate.ToString(FormatHelpers.IsoDateFormat, System.Globalization.CultureInfo.InvariantCulture),
                checkpoint.Granularity!, resumeFromCheckpoint, ct)
                ?? throw new InvalidOperationException("No backfill result received. Check host coverage before retrying.");

            BackfillResultEvidence.Apply(progress, result, checkpoint);
            _totalBarsDownloaded = progress.DownloadedBars;
            var elapsedSeconds = (progress.CompletedAt.GetValueOrDefault() - _startTime).TotalSeconds;
            if (elapsedSeconds > 0)
                progress.BarsPerSecond = (float)(_totalBarsDownloaded / elapsedSeconds);
            if (progress.ErrorMessage is not null)
                error = new InvalidOperationException(progress.ErrorMessage);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            progress.Status = BackfillJobStatus.Cancelled;
            progress.CompletedAt = DateTime.UtcNow;
            progress.ErrorMessage = "Local request cancelled. Verify host coverage before resuming.";
        }
        catch (Exception ex)
        {
            progress.Status = BackfillJobStatus.Failed;
            progress.ErrorMessage = BackfillResultEvidence.SafeDiagnostic(ex.Message)
                ?? "Backfill outcome unknown. Check host coverage before retrying.";
            error = new InvalidOperationException(progress.ErrorMessage);
            progress.CompletedAt = DateTime.UtcNow;
        }

        // Commit once per response, even if the view closed. A disk failure cannot
        // change the host's result, suppress completion events, or imply a safe retry.
        try
        {
            await _checkpointService.RecordAttemptAsync(progress, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or OverflowException)
        {
            progress.ErrorMessage = $"{progress.ErrorMessage} Local recovery file could not be updated. Verify host coverage before retrying.".Trim();
            error = new InvalidOperationException(progress.ErrorMessage, ex);
            if (progress.Status != BackfillJobStatus.Cancelled)
                progress.Status = BackfillJobStatus.Failed;
        }

        var success = progress.Status == BackfillJobStatus.Completed;
        var cancelled = progress.Status == BackfillJobStatus.Cancelled;
        var visible = IsCurrentOperator(checkpoint.OperatorKey);
        if (visible)
            ProgressUpdated?.Invoke(this, new BackfillProgressEventArgs { Progress = progress });
        BackfillCompleted?.Invoke(this, new BackfillCompletedEventArgs
        {
            Success = visible && success,
            WasCancelled = visible && cancelled,
            Progress = visible ? progress : null,
            Error = visible ? error : null
        });
        if (visible)
            progressCallback?.Invoke(progress);
        if (!cancelled && IsCurrentRequestOnActiveHost)
            await _notificationService.NotifyBackfillCompleteAsync(success, progress.CompletedSymbols,
                progress.DownloadedBars, DateTime.UtcNow - _startTime);
    }

    /// <summary>
    /// Runs the existing quick-fill preset through the same host validation path
    /// as a manual request. Days are inclusive and end on the current UTC date.
    /// </summary>
    public Task StartGapFillAsync(
        string[] symbols,
        int lookbackDays = 30,
        Action<BackfillProgress>? progressCallback = null, CancellationToken ct = default)
    {
        var range = BackfillApiService.QuickFillRange(lookbackDays);
        return StartBackfillAsync(symbols, BackfillApiService.QuickFillProvider, range.From, range.To,
            "Daily", resumeFromCheckpoint: true, progressCallback, ct);
    }

    /// <summary>
    /// Gets available backfill providers from the API.
    /// </summary>
    public async Task<List<BackfillProviderInfo>> GetProvidersAsync(CancellationToken ct = default)
    {
        return await _backfillApiService.GetProvidersAsync(ct);
    }

    /// <summary>
    /// Gets backfill presets from the API.
    /// </summary>
    public async Task<List<BackfillPreset>> GetPresetsAsync(CancellationToken ct = default)
    {
        return await _backfillApiService.GetPresetsAsync(ct);
    }

    /// <summary>
    /// Checks provider health.
    /// </summary>
    public async Task<BackfillHealthResponse?> CheckProviderHealthAsync(CancellationToken ct = default)
    {
        return await _backfillApiService.CheckProviderHealthAsync(ct);
    }

    /// <summary>
    /// Gets execution history.
    /// </summary>
    public async Task<List<BackfillExecution>> GetExecutionHistoryAsync(int limit = 50, CancellationToken ct = default)
    {
        return await _backfillApiService.GetExecutionHistoryAsync(limit, ct);
    }

    /// <summary>
    /// Gets backfill statistics.
    /// </summary>
    public async Task<BackfillStatistics?> GetStatisticsAsync(int? hours = null, CancellationToken ct = default)
    {
        return await _backfillApiService.GetStatisticsAsync(hours, ct);
    }

    /// <summary>
    /// Pauses the current backfill operation.
    /// </summary>
    public void Pause()
    {
        if (IsCurrentOperator(_requestOperatorKey) && _currentProgress?.Status == BackfillJobStatus.Running)
        {
            _currentProgress.Status = BackfillJobStatus.Paused;
            ProgressUpdated?.Invoke(this, new BackfillProgressEventArgs { Progress = _currentProgress });
        }
    }

    /// <summary>
    /// Resumes a paused backfill operation.
    /// </summary>
    public void Resume()
    {
        if (IsCurrentOperator(_requestOperatorKey) && _currentProgress?.Status == BackfillJobStatus.Paused)
        {
            _currentProgress.Status = BackfillJobStatus.Running;
            ProgressUpdated?.Invoke(this, new BackfillProgressEventArgs { Progress = _currentProgress });
        }
    }

    /// <summary>
    /// Cancels the current backfill operation.
    /// </summary>
    public void Cancel()
    {
        var owner = OperatorKey();
        if (_operatorScope is not null && owner is null)
            return;
        lock (_operationLock)
        {
            if (owner == _operationOperatorKey)
                _cancellationTokenSource?.Cancel();
        }
    }

    /// <summary>
    /// Reorders the symbol queue (drag-drop priority).
    /// </summary>
    public void ReorderQueue(int oldIndex, int newIndex)
    {
        if (!IsCurrentOperator(_requestOperatorKey) || _currentProgress?.SymbolProgress == null)
            return;

        var symbols = _currentProgress.SymbolProgress.ToList();
        if (oldIndex < 0 || oldIndex >= symbols.Count || newIndex < 0 || newIndex >= symbols.Count)
            return;

        // Only reorder pending symbols
        if (symbols[oldIndex].Status != SymbolBackfillStatus.Pending)
            return;

        var item = symbols[oldIndex];
        symbols.RemoveAt(oldIndex);
        symbols.Insert(newIndex, item);
        _currentProgress.SymbolProgress = symbols.ToArray();

        ProgressUpdated?.Invoke(this, new BackfillProgressEventArgs { Progress = _currentProgress });
    }

    /// <summary>
    /// Gets a formatted ETA string.
    /// </summary>
    public string GetFormattedEta()
    {
        var eta = EstimatedTimeRemaining;
        if (!eta.HasValue)
            return "Calculating...";

        if (eta.Value.TotalHours >= 1)
            return $"{(int)eta.Value.TotalHours}h {eta.Value.Minutes}m remaining";
        if (eta.Value.TotalMinutes >= 1)
            return $"{eta.Value.Minutes}m {eta.Value.Seconds}s remaining";
        return $"{eta.Value.Seconds}s remaining";
    }

    /// <summary>
    /// Gets a formatted speed string.
    /// </summary>
    public string GetFormattedSpeed()
    {
        var speed = BarsPerSecond;
        if (speed >= 1000)
            return $"{speed / 1000:F1}k bars/s";
        return $"{speed:F0} bars/s";
    }

    /// <summary>
    /// Gets the last backfill status from the backend API.
    /// </summary>
    public Task<BackfillResultDto?> GetLastStatusAsync(CancellationToken ct = default)
        => _backfillApiService.GetLastStatusAsync(ct);

    /// <summary>
    /// Runs a backfill operation via the backend API (convenience overload).
    /// Delegates to <see cref="BackfillApiService"/> with Daily granularity.
    /// </summary>
    public Task<BackfillResultDto?> RunBackfillAsync(
        string provider,
        string[] symbols,
        string? from,
        string? to,
        CancellationToken ct = default)
        => _backfillApiService.RunBackfillAsync(provider, symbols, from, to, "Daily", ct);

    /// <summary>
    /// Gets historical bars for a symbol by reading from local storage.
    /// Falls back to triggering a backfill if no stored data is found.
    /// </summary>
    public async Task<List<HistoricalBar>> GetHistoricalBarsAsync(
        string symbol,
        DateOnly fromDate,
        DateOnly toDate,
        CancellationToken ct = default)
    {
        var configService = new ConfigService();
        var config = await configService.LoadConfigAsync(ct);
        var dataRoot = configService.ResolveDataRoot(config);

        // Try reading from local storage first
        var bars = await ReadStoredBarsAsync(dataRoot, symbol, fromDate, toDate, ct);
        if (bars.Count > 0)
            return bars;

        // No stored data found — attempt a backfill via the API
        try
        {
            var result = await _backfillApiService.RunBackfillAsync(
                "composite",
                new[] { symbol },
                fromDate.ToString(FormatHelpers.IsoDateFormat),
                toDate.ToString(FormatHelpers.IsoDateFormat),
                ct: ct);

            if (result?.Success == true && result.BarsWritten > 0)
            {
                // Re-read from storage after backfill
                bars = await ReadStoredBarsAsync(dataRoot, symbol, fromDate, toDate, ct);
            }
        }
        catch
        {
            // API unavailable — return whatever we have
        }

        return bars;
    }

    private static async Task<List<HistoricalBar>> ReadStoredBarsAsync(
        string dataRoot,
        string symbol,
        DateOnly fromDate,
        DateOnly toDate,
        CancellationToken ct)
    {
        var bars = new List<HistoricalBar>();

        // Scan common storage layouts for bar data files
        var searchPaths = new[]
        {
            Path.Combine(dataRoot, "historical"),
            Path.Combine(dataRoot, symbol),
            Path.Combine(dataRoot, "live"),
            dataRoot
        };

        foreach (var basePath in searchPaths)
        {
            if (!Directory.Exists(basePath))
                continue;

            var files = Directory.GetFiles(basePath, "*.jsonl*", SearchOption.AllDirectories)
                .Where(f =>
                {
                    var name = f.ToLowerInvariant();
                    return name.Contains(symbol.ToLowerInvariant()) &&
                           (name.Contains("bar") || name.Contains("historical") || name.Contains("ohlc"));
                })
                .ToArray();

            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                bars.AddRange(await ParseBarsFromFileAsync(file, symbol, fromDate, toDate, ct));
            }

            if (bars.Count > 0)
                break;
        }

        return bars.OrderBy(b => b.SessionDate).ToList();
    }

    internal static async Task<List<HistoricalBar>> ParseBarsFromFileAsync(
        string filePath,
        string symbol,
        DateOnly fromDate,
        DateOnly toDate,
        CancellationToken ct)
    {
        var bars = new List<HistoricalBar>();

        try
        {
            using var stream = File.OpenRead(filePath);
            Stream readStream = filePath.EndsWith(".gz")
                ? new System.IO.Compression.GZipStream(stream, System.IO.Compression.CompressionMode.Decompress)
                : stream;

            using var reader = new StreamReader(readStream);
            string? line;
            long seq = 0;

            while ((line = await reader.ReadLineAsync(ct)) != null)
            {
                ct.ThrowIfCancellationRequested();

                if (string.IsNullOrWhiteSpace(line))
                    continue;

                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(line);
                    var root = doc.RootElement;

                    if (!TryGetDecimal(root, "Open", out var open) ||
                        !TryGetDecimal(root, "High", out var high) ||
                        !TryGetDecimal(root, "Low", out var low) ||
                        !TryGetDecimal(root, "Close", out var close))
                        continue;

                    DateOnly sessionDate;
                    if (root.TryGetProperty("SessionDate", out var sd) && sd.ValueKind == System.Text.Json.JsonValueKind.String)
                    {
                        if (!DateOnly.TryParse(sd.GetString(), out sessionDate))
                            continue;
                    }
                    else if (root.TryGetProperty("Timestamp", out var ts) && ts.ValueKind == System.Text.Json.JsonValueKind.String)
                    {
                        if (!DateTime.TryParse(ts.GetString(), out var dt))
                            continue;
                        sessionDate = DateOnly.FromDateTime(dt);
                    }
                    else
                    {
                        continue;
                    }

                    if (sessionDate < fromDate || sessionDate > toDate)
                        continue;

                    var hasVolume = root.TryGetProperty("Volume", out var v) || root.TryGetProperty("volume", out v);
                    var volume = hasVolume ? v.GetInt64() : 0L;
                    var volumeStatus = hasVolume ? VolumeAvailability.Available : VolumeAvailability.Unavailable;
                    if (root.TryGetProperty("VolumeStatus", out var status) || root.TryGetProperty("volumeStatus", out status))
                    {
                        if (!Enum.TryParse<VolumeAvailability>(status.GetString(), out volumeStatus) ||
                            !Enum.IsDefined(volumeStatus) || (!hasVolume && volumeStatus == VolumeAvailability.Available))
                            continue;
                    }
                    var source = root.TryGetProperty("Source", out var src) ? src.GetString() ?? "storage" : "storage";
                    if (root.EnumerateObject().Count(property => property.Name.Equals("PriceBasis", StringComparison.OrdinalIgnoreCase)) > 1 ||
                        root.EnumerateObject().Count(property => property.Name.Equals("IsAdjusted", StringComparison.OrdinalIgnoreCase)) > 1)
                        continue;
                    var priceBasis = HistoricalPriceBasis.Unknown;
                    if (root.TryGetProperty("PriceBasis", out var basis) || root.TryGetProperty("priceBasis", out basis))
                    {
                        if (basis.ValueKind == System.Text.Json.JsonValueKind.Number && basis.TryGetInt32(out var numericBasis))
                            priceBasis = (HistoricalPriceBasis)numericBasis;
                        else if (!HistoricalPriceBasisValues.TryParse(basis.GetString(), out priceBasis))
                            continue;
                        if (!Enum.IsDefined(priceBasis))
                            continue;
                    }
                    bool? isAdjusted = null;
                    if (root.TryGetProperty("IsAdjusted", out var adjusted) || root.TryGetProperty("isAdjusted", out adjusted))
                    {
                        isAdjusted = adjusted.ValueKind switch
                        {
                            System.Text.Json.JsonValueKind.True => true,
                            System.Text.Json.JsonValueKind.False => false,
                            System.Text.Json.JsonValueKind.Null => null,
                            _ => throw new System.Text.Json.JsonException("Invalid historical adjustment flag.")
                        };
                    }

                    bars.Add(new HistoricalBar(
                        Symbol: symbol,
                        SessionDate: sessionDate,
                        Open: open,
                        High: high,
                        Low: low,
                        Close: close,
                        Volume: volume,
                        Source: source,
                        SequenceNumber: seq++,
                        IsAdjusted: isAdjusted,
                        PriceBasis: priceBasis)
                    {
                        VolumeStatus = volumeStatus,
                        ExactVolume = TryGetDecimal(root, "ExactVolume", out var exactVolume) ||
                            TryGetDecimal(root, "exactVolume", out exactVolume) ? exactVolume : null
                    });
                }
                catch
                {
                    // Skip malformed lines
                }
            }
        }
        catch
        {
            // File read error — return whatever we've parsed so far
        }

        return bars;
    }

    private static bool TryGetDecimal(System.Text.Json.JsonElement root, string propertyName, out decimal value)
    {
        value = 0;
        if (!root.TryGetProperty(propertyName, out var prop))
        {
            // Try lowercase variant
            var lower = char.ToLowerInvariant(propertyName[0]) + propertyName[1..];
            if (!root.TryGetProperty(lower, out prop))
                return false;
        }

        if (prop.TryGetDecimal(out value))
            return true;

        if (prop.ValueKind == System.Text.Json.JsonValueKind.Number && prop.TryGetDouble(out var d))
        {
            value = (decimal)d;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Resumes a previously interrupted backfill job from its checkpoint.
    /// Preserves the original interval and reuses the checkpoint for every attempt.
    /// </summary>
    public Task ResumeBackfillAsync(
        string checkpointJobId,
        Action<BackfillProgress>? progressCallback = null, CancellationToken ct = default) =>
        RunExclusiveAsync(async (owner, token) =>
        {
            var endpoint = _backfillApiService.Endpoint;
            var checkpoint = await _checkpointService.LoadCheckpointAsync(checkpointJobId, token)
                ?? throw new InvalidOperationException("Checkpoint unavailable. Review the original request before restarting.");
            if (checkpoint.OperatorKey != owner)
                throw new InvalidOperationException("Recovery requires the original operator and company.");
            if (checkpoint.CheckResumeHost(BackfillApiService.HostKey(endpoint.BaseUrl)) is { } reason)
                throw new InvalidOperationException(reason);
            await RunBackfillAsync(endpoint, checkpoint, resumeFromCheckpoint: true, progressCallback, token);
        }, ct);

    /// <summary>
    /// The last host result may belong to a different request. It is history only.
    /// </summary>
    public Task<BackfillResultDto?> PollBackendStatusAsync(CancellationToken ct = default) =>
        _backfillApiService.GetLastStatusAsync(ct);

    /// <summary>
    /// Gets resumable jobs from the checkpoint store.
    /// </summary>
    public async Task<IReadOnlyList<BackfillCheckpoint>> GetResumableJobsAsync(
        CancellationToken ct = default)
    {
        var jobs = await _checkpointService.GetResumableJobsAsync(ct);
        var owner = RequiredOperatorKey();
        return jobs.Where(job => job.OperatorKey == owner).ToArray();
    }

    /// <summary>
    /// Gets job history from checkpoints.
    /// </summary>
    public async Task<IReadOnlyList<BackfillCheckpoint>> GetCheckpointHistoryAsync(
        int limit = 20,
        CancellationToken ct = default)
    {
        var jobs = await _checkpointService.GetHistoryAsync(int.MaxValue, ct);
        var owner = RequiredOperatorKey();
        return jobs.Where(job => job.OperatorKey == owner).Take(limit).ToArray();
    }

    /// <summary>
    /// Event raised when progress is updated.
    /// </summary>
    public event EventHandler<BackfillProgressEventArgs>? ProgressUpdated;

    /// <summary>
    /// Event raised when backfill completes.
    /// </summary>
    public event EventHandler<BackfillCompletedEventArgs>? BackfillCompleted;
}

/// <summary>
/// Backfill progress event args.
/// </summary>
public sealed class BackfillProgressEventArgs : EventArgs
{
    public BackfillProgress? Progress { get; set; }
}

/// <summary>
/// Backfill completed event args.
/// </summary>
public sealed class BackfillCompletedEventArgs : EventArgs
{
    public bool Success { get; set; }
    public BackfillProgress? Progress { get; set; }
    public bool WasCancelled { get; set; }
    public Exception? Error { get; set; }
}
