using System.Threading;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Meridian.Contracts.Pipeline;
using Meridian.Contracts.Monitoring;

namespace Meridian.Platform.Monitoring;

/// <summary>
/// Monitors pipeline backpressure and sends alerts when thresholds are exceeded.
/// Implements MON-18: Backpressure Alert.
/// </summary>
public sealed class BackpressureAlertService : IDisposable, IAsyncDisposable
{
    private readonly ILogger<BackpressureAlertService> _log;
    private readonly BackpressureAlertConfig _config;
    private readonly Timer _checkTimer;
    private readonly IMonitoringWebhookSink? _webhook;
    private readonly object _lifecycleGate = new();
    private readonly CancellationTokenSource _shutdown = new();
    private bool _isDisposed;
    private Task _activeCheck = Task.CompletedTask;
    private Task? _shutdownTask;

    // State tracking
    private Func<PipelineStatistics>? _pipelineStatsProvider;
    private long _lastDroppedCount;
    private bool _isInBackpressureState;
    private DateTimeOffset _backpressureStartTime;
    private int _consecutiveHighUtilization;
    private DateTimeOffset _lastAlertTime = DateTimeOffset.MinValue;

    /// <summary>
    /// Event raised when backpressure is detected.
    /// </summary>
    public event Action<BackpressureAlert>? OnBackpressureDetected;

    /// <summary>
    /// Event raised when backpressure is resolved.
    /// </summary>
    public event Action<BackpressureResolvedEvent>? OnBackpressureResolved;

    public BackpressureAlertService(
        BackpressureAlertConfig? config = null,
        IMonitoringWebhookSink? webhook = null,
        ILogger<BackpressureAlertService>? logger = null)
    {
        _config = config ?? BackpressureAlertConfig.Default;
        _webhook = webhook;
        _log = logger ?? NullLogger<BackpressureAlertService>.Instance;
        _checkTimer = new Timer(
            CheckBackpressure,
            null,
            TimeSpan.FromSeconds(_config.CheckIntervalSeconds),
            TimeSpan.FromSeconds(_config.CheckIntervalSeconds));

        _log.LogInformation(
            "BackpressureAlertService initialized. Thresholds: warning={WarningPercent}%, critical={CriticalPercent}%",
            _config.WarningUtilizationPercent,
            _config.CriticalUtilizationPercent);
    }

    /// <summary>
    /// Registers the pipeline statistics provider.
    /// </summary>
    public void RegisterPipelineProvider(Func<PipelineStatistics> provider)
    {
        Volatile.Write(ref _pipelineStatsProvider, provider ?? throw new ArgumentNullException(nameof(provider)));
    }

    /// <summary>
    /// Gets the current backpressure status.
    /// </summary>
    public BackpressureStatus GetStatus()
    {
        var stats = Volatile.Read(ref _pipelineStatsProvider)?.Invoke();
        if (stats == null)
        {
            return new BackpressureStatus(
                IsActive: false,
                Level: BackpressureLevel.None,
                QueueUtilization: 0,
                DroppedEvents: 0,
                DropRate: 0,
                Duration: TimeSpan.Zero,
                Message: "Pipeline statistics not available");
        }

        var dropRate = stats.Value.PublishedCount > 0
            ? (double)stats.Value.DroppedCount / stats.Value.PublishedCount * 100
            : 0;

        var level = GetBackpressureLevel(stats.Value.QueueUtilization, dropRate);
        bool isActive;
        TimeSpan duration;
        lock (_lifecycleGate)
        {
            isActive = _isInBackpressureState;
            duration = isActive ? DateTimeOffset.UtcNow - _backpressureStartTime : TimeSpan.Zero;
        }

        return new BackpressureStatus(
            IsActive: isActive,
            Level: level,
            QueueUtilization: stats.Value.QueueUtilization,
            DroppedEvents: stats.Value.DroppedCount,
            DropRate: dropRate,
            Duration: duration,
            Message: GetStatusMessage(level, stats.Value.QueueUtilization, dropRate));
    }

    private void CheckBackpressure(object? state)
    {
        TaskCompletionSource completion;
        lock (_lifecycleGate)
        {
            // Periodic samples are not a work queue. A slow notification keeps the
            // current sample active; subsequent ticks do not overlap or accumulate.
            if (_isDisposed || !_activeCheck.IsCompleted)
                return;

            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _activeCheck = completion.Task;
        }

        // Reserve the completion before invoking external providers/subscribers so
        // even a reentrant Dispose observes and drains this admitted operation.
        _ = RunAdmittedCheckAsync(completion);
    }

    private async Task RunAdmittedCheckAsync(TaskCompletionSource completion)
    {
        try
        {
            await CheckBackpressureCoreAsync(_shutdown.Token).ConfigureAwait(false);
        }
        finally
        {
            completion.TrySetResult();
        }
    }

    private async Task CheckBackpressureCoreAsync(CancellationToken ct = default)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            var stats = Volatile.Read(ref _pipelineStatsProvider)?.Invoke();
            if (stats == null)
                return;

            BackpressureResolvedEvent? resolved = null;
            BackpressureAlert? alert = null;
            lock (_lifecycleGate)
            {
                if (_isDisposed)
                    return;
                ct.ThrowIfCancellationRequested();
                var utilization = stats.Value.QueueUtilization;
                var droppedDelta = stats.Value.DroppedCount - _lastDroppedCount;
                var dropRate = stats.Value.PublishedCount > 0
                    ? (double)stats.Value.DroppedCount / stats.Value.PublishedCount * 100
                    : 0;
                _lastDroppedCount = stats.Value.DroppedCount;
                var level = GetBackpressureLevel(utilization, dropRate);

                if (utilization >= _config.WarningUtilizationPercent || droppedDelta > 0)
                {
                    _consecutiveHighUtilization++;
                    if (!_isInBackpressureState && _consecutiveHighUtilization >= _config.ConsecutiveChecksBeforeAlert)
                    {
                        _isInBackpressureState = true;
                        _backpressureStartTime = DateTimeOffset.UtcNow;
                    }
                }
                else
                {
                    _consecutiveHighUtilization = 0;
                    if (_isInBackpressureState)
                    {
                        _isInBackpressureState = false;
                        resolved = new BackpressureResolvedEvent(
                            ResolvedAt: DateTimeOffset.UtcNow,
                            Duration: DateTimeOffset.UtcNow - _backpressureStartTime,
                            TotalDropped: stats.Value.DroppedCount);
                    }
                }

                if (_isInBackpressureState && ShouldSendAlert(level))
                {
                    alert = new BackpressureAlert(
                        Level: level,
                        QueueUtilization: utilization,
                        DroppedEventsRecent: droppedDelta,
                        TotalDropped: stats.Value.DroppedCount,
                        DropRate: dropRate,
                        Duration: DateTimeOffset.UtcNow - _backpressureStartTime,
                        Timestamp: DateTimeOffset.UtcNow,
                        Message: GetAlertMessage(level, utilization, droppedDelta));
                }
            }

            // User callbacks and network waits must not run under the lifecycle lock.
            ct.ThrowIfCancellationRequested();
            if (resolved is { } resolution)
            {
                _log.LogInformation("Backpressure resolved after {Duration}", resolution.Duration);
                try
                {
                    OnBackpressureResolved?.Invoke(resolution);
                }
                catch (Exception ex)
                {
                    _log.LogDebug(ex, "Error invoking OnBackpressureResolved event");
                }

                if (_webhook != null && _config.SendWebhookOnResolved)
                    await SendWebhookAsync($"Backpressure resolved after {resolution.Duration.TotalMinutes:F1} minutes", ct).ConfigureAwait(false);
            }

            if (alert is { } detected)
            {
                _log.LogWarning(
                    "Backpressure {Level}: utilization={Utilization:F1}%, dropped={DroppedRecent} (rate: {DropRate:F2}%)",
                    detected.Level, detected.QueueUtilization, detected.DroppedEventsRecent, detected.DropRate);
                try
                {
                    OnBackpressureDetected?.Invoke(detected);
                }
                catch (Exception ex)
                {
                    _log.LogDebug(ex, "Error invoking OnBackpressureDetected event");
                }

                ct.ThrowIfCancellationRequested();
                if (_webhook != null && detected.Level >= BackpressureLevel.Warning)
                    await SendWebhookAsync(detected.Message, ct).ConfigureAwait(false);
                _lastAlertTime = DateTimeOffset.UtcNow;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutdown interrupts the notification wait; admitted work is still drained.
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Error checking backpressure");
        }
    }

    private BackpressureLevel GetBackpressureLevel(double utilization, double dropRate)
    {
        if (utilization >= _config.CriticalUtilizationPercent || dropRate >= _config.CriticalDropRatePercent)
            return BackpressureLevel.Critical;

        if (utilization >= _config.WarningUtilizationPercent || dropRate >= _config.WarningDropRatePercent)
            return BackpressureLevel.Warning;

        return BackpressureLevel.None;
    }

    private bool ShouldSendAlert(BackpressureLevel level)
    {
        if (level == BackpressureLevel.None)
            return false;

        var timeSinceLastAlert = DateTimeOffset.UtcNow - _lastAlertTime;
        var minInterval = level == BackpressureLevel.Critical
            ? TimeSpan.FromSeconds(_config.CriticalAlertIntervalSeconds)
            : TimeSpan.FromSeconds(_config.WarningAlertIntervalSeconds);

        return timeSinceLastAlert >= minInterval;
    }

    private async Task SendWebhookAsync(string message, CancellationToken ct = default)
    {
        if (_webhook == null)
            return;

        try
        {
            await _webhook.SendMonitoringMessageAsync(message, "Backpressure Alert", ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Failed to send backpressure webhook");
        }
    }

    private static string GetStatusMessage(BackpressureLevel level, double utilization, double dropRate)
    {
        return level switch
        {
            BackpressureLevel.Critical => $"Critical backpressure: {utilization:F1}% queue, {dropRate:F2}% drop rate",
            BackpressureLevel.Warning => $"Warning: {utilization:F1}% queue, {dropRate:F2}% drop rate",
            _ => $"Normal: {utilization:F1}% queue utilization"
        };
    }

    private static string GetAlertMessage(BackpressureLevel level, double utilization, long droppedRecent)
    {
        var prefix = level == BackpressureLevel.Critical ? "CRITICAL" : "WARNING";
        return $"{prefix}: Pipeline backpressure detected. Queue at {utilization:F1}%, {droppedRecent} events dropped in last check.";
    }

    /// <summary>
    /// Stops admission and requests cancellation. Use <see cref="DisposeAsync"/>
    /// when the owner must wait for an admitted provider/callback/webhook to finish.
    /// </summary>
    public void Dispose() => _ = ObserveShutdownAsync(BeginShutdown());

    /// <summary>Stops admission, requests cancellation, and drains the timer and admitted check.</summary>
    public ValueTask DisposeAsync() => new(BeginShutdown());

    private Task BeginShutdown()
    {
        TaskCompletionSource completion;
        Task activeCheck;
        lock (_lifecycleGate)
        {
            if (_shutdownTask != null)
                return _shutdownTask;
            _isDisposed = true;
            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _shutdownTask = completion.Task;
            activeCheck = _activeCheck;
        }

        _ = CompleteShutdownAsync(activeCheck, completion);
        return completion.Task;
    }

    private async Task CompleteShutdownAsync(Task activeCheck, TaskCompletionSource completion)
    {
        Exception? failure = null;
        try
        {
            var cancellation = _shutdown.CancelAsync();
            var timerDrain = _checkTimer.DisposeAsync().AsTask();
            await Task.WhenAll(cancellation, timerDrain, activeCheck).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            _shutdown.Dispose();
        }

        if (failure != null)
            completion.TrySetException(failure);
        else
            completion.TrySetResult();
    }

    private async Task ObserveShutdownAsync(Task shutdown)
    {
        try
        {
            await shutdown.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Error draining backpressure monitoring");
        }
    }
}

/// <summary>
/// Configuration for backpressure alerts.
/// </summary>
public sealed record BackpressureAlertConfig
{
    /// <summary>
    /// Interval between backpressure checks in seconds.
    /// </summary>
    public int CheckIntervalSeconds { get; init; } = 5;

    /// <summary>
    /// Queue utilization percentage that triggers a warning.
    /// </summary>
    public double WarningUtilizationPercent { get; init; } = 70;

    /// <summary>
    /// Queue utilization percentage that triggers a critical alert.
    /// </summary>
    public double CriticalUtilizationPercent { get; init; } = 90;

    /// <summary>
    /// Drop rate percentage that triggers a warning.
    /// </summary>
    public double WarningDropRatePercent { get; init; } = 1;

    /// <summary>
    /// Drop rate percentage that triggers a critical alert.
    /// </summary>
    public double CriticalDropRatePercent { get; init; } = 5;

    /// <summary>
    /// Number of consecutive checks with high utilization before alerting.
    /// </summary>
    public int ConsecutiveChecksBeforeAlert { get; init; } = 3;

    /// <summary>
    /// Minimum interval between warning alerts in seconds.
    /// </summary>
    public int WarningAlertIntervalSeconds { get; init; } = 300;

    /// <summary>
    /// Minimum interval between critical alerts in seconds.
    /// </summary>
    public int CriticalAlertIntervalSeconds { get; init; } = 60;

    /// <summary>
    /// Whether to send webhook when backpressure is resolved.
    /// </summary>
    public bool SendWebhookOnResolved { get; init; } = true;

    public static BackpressureAlertConfig Default => new();
}

/// <summary>
/// Backpressure severity level.
/// </summary>
public enum BackpressureLevel : byte
{
    None,
    Warning,
    Critical
}

/// <summary>
/// Current backpressure status.
/// </summary>
public readonly record struct BackpressureStatus(
    bool IsActive,
    BackpressureLevel Level,
    double QueueUtilization,
    long DroppedEvents,
    double DropRate,
    TimeSpan Duration,
    string Message
);

/// <summary>
/// Backpressure alert event.
/// </summary>
public readonly record struct BackpressureAlert(
    BackpressureLevel Level,
    double QueueUtilization,
    long DroppedEventsRecent,
    long TotalDropped,
    double DropRate,
    TimeSpan Duration,
    DateTimeOffset Timestamp,
    string Message
);

/// <summary>
/// Event raised when backpressure is resolved.
/// </summary>
public readonly record struct BackpressureResolvedEvent(
    DateTimeOffset ResolvedAt,
    TimeSpan Duration,
    long TotalDropped
);
