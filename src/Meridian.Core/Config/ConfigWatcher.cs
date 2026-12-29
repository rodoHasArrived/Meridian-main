using System.Text.Json;
using System.Threading;
using Meridian.Core.Logging;
using Serilog;

namespace Meridian.Core.Config;

/// <summary>
/// Core-owned watcher for JSON config files that raises debounced change events with the parsed AppConfig.
/// </summary>
public sealed class ConfigWatcher : IDisposable, IAsyncDisposable
{
    private static readonly ILogger Log = LoggingSetup.ForContext<ConfigWatcher>();

    private readonly string _path;
    private readonly FileSystemWatcher _fsw;
    private readonly ITimer _debounce;
    private readonly object _gate = new();
    private readonly HashSet<Task> _flushTasks = [];
    private readonly CancellationTokenSource _disposeCts = new();

    private volatile bool _pending;
    private volatile bool _disposed;

    public event Action<AppConfig>? ConfigChanged;
    public event Action<Exception>? Error;

    public ConfigWatcher(string path, TimeSpan? debounce = null)
        : this(path, debounce, TimeProvider.System) { }

    public ConfigWatcher(string path, TimeSpan? debounce, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        _path = Path.GetFullPath(path);

        var dir = Path.GetDirectoryName(_path) ?? ".";
        var file = Path.GetFileName(_path);

        _fsw = new FileSystemWatcher(dir, file)
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime
        };

        _fsw.Changed += OnChanged;
        _fsw.Created += OnChanged;
        _fsw.Renamed += OnChanged;

        _debounce = clock.CreateTimer(_ => Flush(), state: null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        DebounceInterval = debounce ?? TimeSpan.FromMilliseconds(350);
    }

    public TimeSpan DebounceInterval { get; }

    public void Start()
    {
        _fsw.EnableRaisingEvents = true;
    }

    public void Stop()
    {
        _fsw.EnableRaisingEvents = false;
    }

    private void OnChanged(object sender, FileSystemEventArgs e)
    {
        if (_disposed)
            return;

        lock (_gate)
        {
            // Disposal can win the race between the fast check and this lock.
            if (_disposed)
                return;
            _pending = true;
            _debounce.Change(DebounceInterval, Timeout.InfiniteTimeSpan);
        }
    }

    private void Flush()
    {
        if (_disposed)
            return;

        Task flushTask;
        lock (_gate)
        {
            if (_disposed || !_pending)
                return;
            _pending = false;
            var token = _disposeCts.Token;
            // Register under the same gate as the shutdown snapshot. Always enter the
            // cancellation-aware worker so shutdown cannot surface a cancelled Task.
            flushTask = Task.Run(() => FlushAsyncCore(token), CancellationToken.None);
            _flushTasks.Add(flushTask);
        }

        _ = flushTask.ContinueWith(
            task =>
            {
                lock (_gate)
                {
                    _flushTasks.Remove(task);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task FlushAsyncCore(CancellationToken ct = default)
    {
        try
        {
            // File writes can be non-atomic; retry briefly.
            var cfg = await TryLoadWithRetriesAsync(_path, attempts: 5, delayMs: 120, ct).ConfigureAwait(false);
            if (cfg is not null && !_disposed)
                ConfigChanged?.Invoke(cfg);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _disposed)
        {
            Log.Debug("Config watcher flush cancelled for {ConfigPath}", _path);
        }
        catch (Exception ex)
        {
            if (!_disposed)
                Error?.Invoke(ex);
        }
    }

    private static async Task<AppConfig?> TryLoadWithRetriesAsync(string path, int attempts, int delayMs, CancellationToken ct = default)
    {
        for (int i = 0; i < attempts; i++)
        {
            try
            {
                if (!File.Exists(path))
                    return new AppConfig();
                var json = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
                var cfg = JsonSerializer.Deserialize<AppConfig>(json, AppConfigJsonOptions.Read);
                return cfg ?? new AppConfig();
            }
            catch (Exception ex)
            {
                Log.Debug(
                    ex,
                    "Config load attempt {Attempt}/{MaxAttempts} failed: {ErrorType}",
                    i + 1,
                    attempts,
                    ex.GetType().Name);
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
            }
        }
        return null;
    }

    public void Dispose()
        => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        Task[] flushTasks;
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            _pending = false;
            flushTasks = _flushTasks.ToArray();
        }

        Stop();
        _disposeCts.Cancel();
        _fsw.Dispose();
        _debounce.Dispose();

        if (flushTasks.Length > 0)
        {
            try
            {
                await Task.WhenAll(flushTasks)
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);
            }
            catch (TimeoutException ex)
            {
                Log.Warning(ex, "Timed out waiting for config watcher flush tasks to finish for {ConfigPath}", _path);
            }
            catch (OperationCanceledException)
            {
                Log.Debug("Config watcher flush tasks cancelled for {ConfigPath}", _path);
            }
        }

        _disposeCts.Dispose();
    }
}
