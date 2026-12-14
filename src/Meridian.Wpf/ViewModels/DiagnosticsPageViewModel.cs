using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using Meridian.Contracts.Services;
using Meridian.DataIntegration.Monitoring;
using Meridian.Platform.Performance;
using Meridian.Ui.Services;
using Meridian.Wpf.ViewModels;

namespace Meridian.Wpf.ViewModels;

/// <summary>
/// Holds the result of a single diagnostic status check (pass / fail / warning).
/// </summary>
public sealed class DiagnosticCheckResult
{
    /// <summary>true = success, false = failure, null = warning / unknown.</summary>
    public bool? Success { get; init; }

    /// <summary>Human-readable status message.</summary>
    public string Message { get; init; } = string.Empty;

    public static DiagnosticCheckResult Ok(string message) => new() { Success = true, Message = message };
    public static DiagnosticCheckResult Fail(string message) => new() { Success = false, Message = message };
    public static DiagnosticCheckResult Warn(string message) => new() { Success = null, Message = message };
}

/// <summary>
/// ViewModel for the Diagnostics page.
/// Holds connectivity state, colocation profile status, and latency metrics.
/// </summary>
public sealed class DiagnosticsPageViewModel : BindableBase, IDisposable
{
    private readonly IConnectivityProbeService? _connectivityProbe;
    private readonly ICoLocationProfileActivator? _coLocationProfileActivator;
    private readonly ProviderLatencyService? _latencyService;
    private bool _isOnline;
    private string _connectivityStatus = "Unknown";
    private bool _coLocationActive;
    private string _p50Ms = "—";
    private string _p95Ms = "—";
    private string _p99Ms = "—";
    private string _diagnosticOutput = "Run a diagnostic check to see output here.";
    private string _runtimeVersion = string.Empty;
    private string _osVersion = string.Empty;
    private string _workingDirectory = string.Empty;
    private string _processId = string.Empty;
    private string _memoryUsage = string.Empty;
    private DiagnosticCheckResult _configStatus = DiagnosticCheckResult.Warn("Not checked");
    private DiagnosticCheckResult _storageStatus = DiagnosticCheckResult.Warn("Not checked");
    private DiagnosticCheckResult _apiStatus = DiagnosticCheckResult.Warn("Not checked");
    private DiagnosticCheckResult _providerStatus = DiagnosticCheckResult.Warn("Not checked");
    private bool _disposed;
    private RelayCommand? _refreshLatencyCommand;
    private RelayCommand? _runQuickCheckCommand;
    private RelayCommand? _runFullDiagnosticsCommand;
    private RelayCommand? _openLogsFolderCommand;
    private readonly Func<DiagnosticBundleRequest, string, CancellationToken, Task<DiagnosticBundleExportOutcome>> _exportBundle;
    private readonly string _bundleSaveDirectory;
    private bool _bundleIncludeLogs = true;
    private bool _bundleIncludeConfiguration = true;
    private bool _bundleIncludeMetrics = true;
    private bool _bundleIncludeEnvironment = true;
    private int _bundleLogDays = 3;
    private bool _isExportingBundle;
    private string _bundleExportStatus = "No bundle exported in this session. Secrets, tokens, account identifiers, and connection strings are always redacted by the host.";
    private string? _lastSavedBundlePath;
    private DiagnosticBundleExportOutcome? _lastBundleOutcome;
    private AsyncRelayCommand? _exportBundleCommand;
    private RelayCommand? _openBundleFolderCommand;

    /// <summary>
    /// Single source of truth for the application version shown in the UI — read from the
    /// real assembly metadata so displayed versions can never drift from the build.
    /// </summary>
    internal static string AppVersion { get; } =
        typeof(DiagnosticsPageViewModel).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    private const string ConfigFileName = "appsettings.json";
    private const string DefaultStoragePath = "data";
    private const string DefaultLogsPath = "logs";

    /// <summary>
    /// Gets or sets whether the system is online.
    /// </summary>
    public bool IsOnline
    {
        get => _isOnline;
        private set => SetProperty(ref _isOnline, value);
    }

    /// <summary>
    /// Gets or sets the connectivity status string ("Online" / "Offline" / "Unknown").
    /// </summary>
    public string ConnectivityStatus
    {
        get => _connectivityStatus;
        private set => SetProperty(ref _connectivityStatus, value);
    }

    /// <summary>
    /// Gets or sets whether the CoLocation profile is active.
    /// </summary>
    public bool CoLocationActive
    {
        get => _coLocationActive;
        private set => SetProperty(ref _coLocationActive, value);
    }

    /// <summary>
    /// Gets or sets the p50 latency in ms.
    /// </summary>
    public string P50Ms
    {
        get => _p50Ms;
        private set => SetProperty(ref _p50Ms, value);
    }

    /// <summary>
    /// Gets or sets the p95 latency in ms.
    /// </summary>
    public string P95Ms
    {
        get => _p95Ms;
        private set => SetProperty(ref _p95Ms, value);
    }

    /// <summary>
    /// Gets or sets the p99 latency in ms.
    /// </summary>
    public string P99Ms
    {
        get => _p99Ms;
        private set => SetProperty(ref _p99Ms, value);
    }

    /// <summary>Gets the command to refresh latency metrics.</summary>
    public ICommand RefreshLatencyCommand
    {
        get
        {
            _refreshLatencyCommand ??= new RelayCommand(() => RefreshLatencyMetrics());
            return _refreshLatencyCommand;
        }
    }

    /// <summary>Gets the command that runs the quick diagnostic check.</summary>
    public ICommand RunQuickCheckCommand
    {
        get
        {
            _runQuickCheckCommand ??= new RelayCommand(RunQuickCheck);
            return _runQuickCheckCommand;
        }
    }

    /// <summary>Gets the command that runs the full diagnostic report.</summary>
    public ICommand RunFullDiagnosticsCommand
    {
        get
        {
            _runFullDiagnosticsCommand ??= new RelayCommand(RunFullDiagnostics);
            return _runFullDiagnosticsCommand;
        }
    }

    /// <summary>Gets the command that opens the logs folder in Explorer.</summary>
    public ICommand OpenLogsFolderCommand
    {
        get
        {
            _openLogsFolderCommand ??= new RelayCommand(OpenLogsFolder);
            return _openLogsFolderCommand;
        }
    }

    /// <summary>Gets or sets the text displayed in the diagnostic output panel.</summary>
    public string DiagnosticOutput
    {
        get => _diagnosticOutput;
        private set => SetProperty(ref _diagnosticOutput, value);
    }

    // ── System info properties ──────────────────────────────────────────────

    /// <summary>Gets the .NET runtime version string.</summary>
    public string RuntimeVersion
    {
        get => _runtimeVersion;
        private set => SetProperty(ref _runtimeVersion, value);
    }

    /// <summary>Gets the OS version string.</summary>
    public string OsVersion
    {
        get => _osVersion;
        private set => SetProperty(ref _osVersion, value);
    }

    /// <summary>Gets the current working directory.</summary>
    public string WorkingDirectory
    {
        get => _workingDirectory;
        private set => SetProperty(ref _workingDirectory, value);
    }

    /// <summary>Gets the current process ID.</summary>
    public string ProcessId
    {
        get => _processId;
        private set => SetProperty(ref _processId, value);
    }

    /// <summary>Gets the managed heap memory usage.</summary>
    public string MemoryUsage
    {
        get => _memoryUsage;
        private set => SetProperty(ref _memoryUsage, value);
    }

    // ── Status indicator properties ────────────────────────────────────────

    /// <summary>Gets the configuration file check result.</summary>
    public DiagnosticCheckResult ConfigStatus
    {
        get => _configStatus;
        private set => SetProperty(ref _configStatus, value);
    }

    /// <summary>Gets the storage directory check result.</summary>
    public DiagnosticCheckResult StorageStatus
    {
        get => _storageStatus;
        private set => SetProperty(ref _storageStatus, value);
    }

    /// <summary>Gets the API credentials check result.</summary>
    public DiagnosticCheckResult ApiStatus
    {
        get => _apiStatus;
        private set => SetProperty(ref _apiStatus, value);
    }

    /// <summary>Gets the provider configuration check result.</summary>
    public DiagnosticCheckResult ProviderStatus
    {
        get => _providerStatus;
        private set => SetProperty(ref _providerStatus, value);
    }

    // ── Diagnostic bundle export ────────────────────────────────────────────

    /// <summary>Smallest and largest log window the host accepts for a bundle.</summary>
    public const int MinBundleLogDays = 1;
    public const int MaxBundleLogDays = 30;

    public bool BundleIncludeLogs
    {
        get => _bundleIncludeLogs;
        set => SetProperty(ref _bundleIncludeLogs, value);
    }

    public bool BundleIncludeConfiguration
    {
        get => _bundleIncludeConfiguration;
        set => SetProperty(ref _bundleIncludeConfiguration, value);
    }

    public bool BundleIncludeMetrics
    {
        get => _bundleIncludeMetrics;
        set => SetProperty(ref _bundleIncludeMetrics, value);
    }

    public bool BundleIncludeEnvironment
    {
        get => _bundleIncludeEnvironment;
        set => SetProperty(ref _bundleIncludeEnvironment, value);
    }

    /// <summary>Days of logs to include; clamped to the range the host accepts.</summary>
    public int BundleLogDays
    {
        get => _bundleLogDays;
        set => SetProperty(ref _bundleLogDays, Math.Clamp(value, MinBundleLogDays, MaxBundleLogDays));
    }

    public bool IsExportingBundle
    {
        get => _isExportingBundle;
        private set
        {
            if (SetProperty(ref _isExportingBundle, value))
            {
                OnPropertyChanged(nameof(CanExportBundle));
                _exportBundleCommand?.NotifyCanExecuteChanged();
            }
        }
    }

    public bool CanExportBundle => !IsExportingBundle;

    /// <summary>Outcome of the latest export, including which stage failed.</summary>
    public string BundleExportStatus
    {
        get => _bundleExportStatus;
        private set => SetProperty(ref _bundleExportStatus, value);
    }

    /// <summary>Local path of the last bundle saved in this session.</summary>
    public string? LastSavedBundlePath
    {
        get => _lastSavedBundlePath;
        private set
        {
            if (SetProperty(ref _lastSavedBundlePath, value))
            {
                OnPropertyChanged(nameof(HasSavedBundle));
                _openBundleFolderCommand?.NotifyCanExecuteChanged();
            }
        }
    }

    public bool HasSavedBundle => !string.IsNullOrWhiteSpace(LastSavedBundlePath);

    /// <summary>Full outcome of the latest export, for callers that notify the operator.</summary>
    public DiagnosticBundleExportOutcome? LastBundleOutcome
    {
        get => _lastBundleOutcome;
        private set => SetProperty(ref _lastBundleOutcome, value);
    }

    /// <summary>Folder bundles are saved into.</summary>
    public string BundleSaveDirectory => _bundleSaveDirectory;

    /// <summary>Generates a redacted bundle on the host, downloads it, and saves it locally.</summary>
    public IAsyncRelayCommand ExportBundleCommand
        => _exportBundleCommand ??= new AsyncRelayCommand(ExportBundleAsync, () => !IsExportingBundle);

    /// <summary>Opens the folder holding the last saved bundle.</summary>
    public ICommand OpenBundleFolderCommand
        => _openBundleFolderCommand ??= new RelayCommand(OpenBundleFolder, () => HasSavedBundle);

    public DiagnosticsPageViewModel(
        IConnectivityProbeService? connectivityProbe = null,
        ICoLocationProfileActivator? coLocationProfileActivator = null,
        ProviderLatencyService? latencyService = null,
        Func<DiagnosticBundleRequest, string, CancellationToken, Task<DiagnosticBundleExportOutcome>>? exportBundle = null,
        string? bundleSaveDirectory = null)
    {
        _exportBundle = exportBundle ?? DiagnosticBundleApiClient.Default.ExportAsync;
        _bundleSaveDirectory = string.IsNullOrWhiteSpace(bundleSaveDirectory)
            ? DiagnosticBundleApiClient.DefaultSaveDirectory
            : bundleSaveDirectory;
        _connectivityProbe = connectivityProbe;
        _coLocationProfileActivator = coLocationProfileActivator;
        _latencyService = latencyService;

        if (_connectivityProbe != null)
        {
            // Initial state
            IsOnline = _connectivityProbe.IsOnline;
            ConnectivityStatus = IsOnline ? "Online" : "Offline";

            // Subscribe to connectivity changes
            _connectivityProbe.ConnectivityChanged += OnConnectivityChanged;
        }
        else
        {
            ConnectivityStatus = "Unknown";
        }

        // Initialize colocation status
        CoLocationActive = _coLocationProfileActivator?.IsActive ?? false;

        // Load initial latency metrics
        RefreshLatencyMetrics();

        // Populate system info properties
        PopulateSystemInfo();
    }

    /// <summary>
    /// Handles connectivity state changes from the probe service.
    /// </summary>
    private void OnConnectivityChanged(object? sender, bool isOnline)
    {
        IsOnline = isOnline;
        ConnectivityStatus = isOnline ? "Online" : "Offline";
    }

    /// <summary>
    /// Refreshes latency metrics from the latency service, leaving metrics unmeasured when unavailable.
    /// </summary>
    private void RefreshLatencyMetrics()
    {
        if (_latencyService != null)
        {
            try
            {
                var stats = _latencyService.GetSummary();
                P50Ms = Math.Round(stats.GlobalP50Ms, 2).ToString("F2");
                P95Ms = Math.Round(stats.GlobalP95Ms, 2).ToString("F2");
                P99Ms = Math.Round(stats.GlobalP99Ms, 2).ToString("F2");
            }
            catch
            {
                UseUnavailableLatencies();
            }
        }
        else
        {
            UseUnavailableLatencies();
        }
    }

    private void UseUnavailableLatencies()
    {
        P50Ms = "--";
        P95Ms = "--";
        P99Ms = "--";
    }

    private void PopulateSystemInfo()
    {
        RuntimeVersion = $".NET {Environment.Version}";
        OsVersion = Environment.OSVersion.ToString();
        WorkingDirectory = Environment.CurrentDirectory;
        ProcessId = Environment.ProcessId.ToString();
        MemoryUsage = FormatBytes(GC.GetTotalMemory(forceFullCollection: false));
    }

    private void RunQuickCheck()
    {
        var output = new StringBuilder();
        output.AppendLine("=== Quick Diagnostic Check ===");
        output.AppendLine($"Timestamp: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        output.AppendLine();

        var (configFound, configPath) = CheckConfigFile();

        if (configFound)
        {
            output.AppendLine($"[PASS] Configuration file found: {configPath}");
            ConfigStatus = DiagnosticCheckResult.Ok($"Found at {configPath}");
        }
        else
        {
            output.AppendLine("[WARN] Configuration file not found in expected locations.");
            ConfigStatus = DiagnosticCheckResult.Fail("File not found");
        }

        // Storage directory
        var storagePath = Path.Combine(Environment.CurrentDirectory, DefaultStoragePath);
        try
        {
            if (Directory.Exists(storagePath))
            {
                output.AppendLine($"[PASS] Storage directory accessible: {storagePath}");
                StorageStatus = DiagnosticCheckResult.Ok($"Accessible at {storagePath}");
            }
            else
            {
                output.AppendLine($"[INFO] Storage directory does not exist yet: {storagePath}");
                StorageStatus = DiagnosticCheckResult.Warn("Directory not created yet");
            }
        }
        catch (Exception ex)
        {
            output.AppendLine($"[FAIL] Storage directory check failed: {ex.Message}");
            StorageStatus = DiagnosticCheckResult.Fail($"Error: {ex.Message}");
        }

        // API credentials
        var (hasAnyKey, credentialSummary) = CheckApiCredentials();
        if (hasAnyKey)
        {
            output.AppendLine($"[PASS] API credentials detected: {credentialSummary}");
            ApiStatus = DiagnosticCheckResult.Ok($"Credentials found: {credentialSummary}");
        }
        else
        {
            output.AppendLine("[WARN] No API credentials found in environment variables.");
            ApiStatus = DiagnosticCheckResult.Warn("No credentials in environment");
        }

        // Provider configuration
        if (configFound && configPath != null)
        {
            try
            {
                var configContent = File.ReadAllText(configPath);
                var hasDataSource = configContent.Contains("\"DataSource\"", StringComparison.OrdinalIgnoreCase);
                if (hasDataSource)
                {
                    output.AppendLine("[PASS] Provider configuration section found in config file.");
                    ProviderStatus = DiagnosticCheckResult.Ok("Configuration section present");
                }
                else
                {
                    output.AppendLine("[WARN] No DataSource section found in configuration file.");
                    ProviderStatus = DiagnosticCheckResult.Warn("DataSource section missing");
                }
            }
            catch (Exception ex)
            {
                output.AppendLine($"[FAIL] Could not read config file: {ex.Message}");
                ProviderStatus = DiagnosticCheckResult.Fail($"Read error: {ex.Message}");
            }
        }
        else
        {
            output.AppendLine("[SKIP] Provider check skipped (no config file found).");
            ProviderStatus = DiagnosticCheckResult.Warn("Skipped (no config file)");
        }

        output.AppendLine();
        output.AppendLine("Quick check complete.");

        DiagnosticOutput = output.ToString();
    }

    private void RunFullDiagnostics()
    {
        var output = new StringBuilder();
        output.AppendLine("=== Full Diagnostic Report ===");
        output.AppendLine($"Timestamp: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        output.AppendLine($"Application: Meridian v{AppVersion}");
        output.AppendLine();

        // System Information
        output.AppendLine("--- System Information ---");
        output.AppendLine($"  .NET Runtime:      {Environment.Version}");
        output.AppendLine($"  OS:                {Environment.OSVersion}");
        output.AppendLine($"  64-bit OS:         {Environment.Is64BitOperatingSystem}");
        output.AppendLine($"  64-bit Process:    {Environment.Is64BitProcess}");
        output.AppendLine($"  Processor Count:   {Environment.ProcessorCount}");
        output.AppendLine($"  Machine Name:      {Environment.MachineName}");
        output.AppendLine($"  User:              {Environment.UserName}");
        output.AppendLine($"  Working Directory: {Environment.CurrentDirectory}");
        output.AppendLine($"  Process ID:        {Environment.ProcessId}");
        output.AppendLine();

        // Memory
        output.AppendLine("--- Memory ---");
        var memoryBytes = GC.GetTotalMemory(forceFullCollection: false);
        output.AppendLine($"  Managed Heap:      {FormatBytes(memoryBytes)}");
        output.AppendLine($"  GC Gen0 Collections: {GC.CollectionCount(0)}");
        output.AppendLine($"  GC Gen1 Collections: {GC.CollectionCount(1)}");
        output.AppendLine($"  GC Gen2 Collections: {GC.CollectionCount(2)}");

        try
        {
            using var currentProcess = Process.GetCurrentProcess();
            output.AppendLine($"  Working Set:       {FormatBytes(currentProcess.WorkingSet64)}");
            output.AppendLine($"  Private Memory:    {FormatBytes(currentProcess.PrivateMemorySize64)}");
            output.AppendLine($"  Thread Count:      {currentProcess.Threads.Count}");
            output.AppendLine($"  Handle Count:      {currentProcess.HandleCount}");
            output.AppendLine($"  Start Time:        {currentProcess.StartTime:yyyy-MM-dd HH:mm:ss}");
            var uptime = DateTime.Now - currentProcess.StartTime;
            output.AppendLine($"  Process Uptime:    {uptime.Hours}h {uptime.Minutes}m {uptime.Seconds}s");
        }
        catch (Exception ex)
        {
            output.AppendLine($"  [Process info unavailable: {ex.Message}]");
        }
        output.AppendLine();

        // Configuration
        output.AppendLine("--- Configuration ---");
        var configPaths = GetConfigPaths();
        var configFound = false;
        foreach (var path in configPaths)
        {
            var exists = File.Exists(path);
            output.AppendLine($"  {path}: {(exists ? "FOUND" : "not found")}");
            if (exists)
            {
                configFound = true;
                try
                {
                    var info = new FileInfo(path);
                    output.AppendLine($"    Size: {FormatBytes(info.Length)}, Modified: {info.LastWriteTime:yyyy-MM-dd HH:mm:ss}");
                }
                catch (Exception ex)
                {
                    output.AppendLine($"    [Could not read file info: {ex.Message}]");
                }
            }
        }
        if (!configFound)
            output.AppendLine("  WARNING: No configuration file found. Run --wizard or --auto-config to create one.");
        output.AppendLine();

        // Storage
        output.AppendLine("--- Storage ---");
        foreach (var dir in new[] { "data", "data/live", "data/historical", "data/_wal", "data/_archive" })
        {
            var fullPath = Path.Combine(Environment.CurrentDirectory, dir);
            var exists = Directory.Exists(fullPath);
            output.Append($"  {dir}: {(exists ? "EXISTS" : "not found")}");
            if (exists)
            {
                try
                {
                    var fileCount = new DirectoryInfo(fullPath).GetFiles("*", SearchOption.TopDirectoryOnly).Length;
                    output.Append($" ({fileCount} files)");
                }
                catch (Exception ex)
                {
                    // ignore
                    global::Meridian.Wpf.Services.LoggingService.Instance.LogDebug(
                        "Diagnostics directory file count failed.",
                        ("exception", ex.GetType().Name),
                        ("message", ex.Message));
                }
            }
            output.AppendLine();
        }
        output.AppendLine();

        // Environment Variables
        output.AppendLine("--- API Credentials (presence check only) ---");
        foreach (var varName in new[]
        {
            "ALPACA__KEYID", "ALPACA__SECRETKEY", "POLYGON__APIKEY",
            "NYSE__APIKEY", "TIINGO__TOKEN", "FINNHUB__TOKEN", "ALPHAVANTAGE__APIKEY"
        })
        {
            var value = Environment.GetEnvironmentVariable(varName);
            output.AppendLine($"  {varName}: {(string.IsNullOrEmpty(value) ? "NOT SET" : "SET")}");
        }
        output.AppendLine();

        // Logs
        output.AppendLine("--- Logs ---");
        var logsPath = Path.Combine(Environment.CurrentDirectory, DefaultLogsPath);
        if (Directory.Exists(logsPath))
        {
            output.AppendLine($"  Logs directory: {logsPath}");
            try
            {
                var logFiles = Directory.GetFiles(logsPath, "*.log", SearchOption.TopDirectoryOnly);
                output.AppendLine($"  Log files: {logFiles.Length}");
                if (logFiles.Length > 0)
                {
                    var latestLog = new FileInfo(logFiles[^1]);
                    output.AppendLine($"  Latest: {latestLog.Name} ({FormatBytes(latestLog.Length)}, {latestLog.LastWriteTime:yyyy-MM-dd HH:mm:ss})");
                }
            }
            catch (Exception ex)
            {
                output.AppendLine($"  [Could not enumerate logs: {ex.Message}]");
            }
        }
        else
        {
            output.AppendLine($"  Logs directory not found at: {logsPath}");
        }
        output.AppendLine();
        output.AppendLine("=== End of Diagnostic Report ===");

        DiagnosticOutput = output.ToString();

        // Also update status indicators
        RunQuickCheck();
    }

    private void OpenLogsFolder()
    {
        var logsPath = Path.Combine(Environment.CurrentDirectory, DefaultLogsPath);
        if (!Directory.Exists(logsPath))
        {
            try
            { Directory.CreateDirectory(logsPath); }
            catch (Exception ex)
            {
                DiagnosticOutput = $"Could not create logs folder: {ex.Message}";
                return;
            }
        }

        try
        {
            Process.Start(new ProcessStartInfo { FileName = logsPath, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            DiagnosticOutput = $"Could not open logs folder: {ex.Message}";
        }
    }

    internal async Task ExportBundleAsync()
    {
        if (IsExportingBundle)
            return;

        IsExportingBundle = true;
        BundleExportStatus = "Generating a redacted diagnostic bundle on the Meridian host…";
        try
        {
            var request = new DiagnosticBundleRequest(
                IncludeLogs: BundleIncludeLogs,
                IncludeConfiguration: BundleIncludeConfiguration,
                IncludeMetrics: BundleIncludeMetrics,
                IncludeEnvironmentVariables: BundleIncludeEnvironment,
                LogDays: BundleLogDays);
            var outcome = await _exportBundle(request, _bundleSaveDirectory, CancellationToken.None).ConfigureAwait(true);
            LastBundleOutcome = outcome;
            BundleExportStatus = outcome.Message;
            if (outcome.Success)
            {
                LastSavedBundlePath = outcome.SavedPath;
            }

            DiagnosticOutput = FormatBundleReport(outcome);
        }
        catch (Exception ex)
        {
            LastBundleOutcome = DiagnosticBundleExportOutcome.Failed(DiagnosticBundleExportStage.Generate, ex.Message, null);
            BundleExportStatus = $"Diagnostic bundle export failed: {ex.Message}";
        }
        finally
        {
            IsExportingBundle = false;
        }
    }

    internal static string FormatBundleReport(DiagnosticBundleExportOutcome outcome)
    {
        var report = new StringBuilder();
        report.AppendLine("=== DIAGNOSTIC BUNDLE ===");
        report.AppendLine(outcome.Success ? "Status:    Saved" : $"Status:    Stopped at {outcome.Stage}");
        if (outcome.Receipt is { } receipt)
        {
            report.AppendLine($"Bundle:    {receipt.BundleId}");
            if (receipt.GeneratedAtUtc is { } generatedAt)
                report.AppendLine($"Generated: {generatedAt:yyyy-MM-dd HH:mm:ss} UTC");
            report.AppendLine($"Size:      {receipt.SizeBytes:N0} bytes");
            report.AppendLine($"Redaction: {(receipt.RedactionApplied ? "applied by host" : "not reported by host")}");
        }

        if (outcome.SavedPath is { } savedPath)
            report.AppendLine($"Saved to:  {savedPath}");

        report.AppendLine();
        report.AppendLine(outcome.Message);
        if (outcome.FilesIncluded.Count > 0)
        {
            report.AppendLine();
            report.AppendLine("Files included:");
            foreach (var file in outcome.FilesIncluded)
                report.AppendLine($"  {file}");
        }

        return report.ToString();
    }

    private void OpenBundleFolder()
    {
        var folder = Path.GetDirectoryName(LastSavedBundlePath);
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            BundleExportStatus = "The folder of the last saved bundle no longer exists.";
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            BundleExportStatus = $"Could not open bundle folder: {ex.Message}";
        }
    }

    // ── Private helpers ─────────────────────────────────────────────────────

    private static (bool found, string? path) CheckConfigFile()
    {
        foreach (var path in GetConfigPaths())
        {
            if (File.Exists(path))
                return (true, path);
        }
        return (false, null);
    }

    private static IEnumerable<string> GetConfigPaths()
    {
        yield return Path.Combine(Environment.CurrentDirectory, "config", ConfigFileName);
        yield return Path.Combine(Environment.CurrentDirectory, ConfigFileName);
    }

    private static (bool hasAny, string summary) CheckApiCredentials()
    {
        var hasAlpaca = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ALPACA__KEYID"));
        var hasPolygon = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("POLYGON__APIKEY"));

        if (!hasAlpaca && !hasPolygon)
            return (false, string.Empty);

        var sb = new StringBuilder();
        if (hasAlpaca)
            sb.Append("Alpaca ");
        if (hasPolygon)
            sb.Append("Polygon ");
        return (true, sb.ToString().Trim());
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
            return $"{bytes} B";
        if (bytes < 1024 * 1024)
            return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024 * 1024 * 1024)
            return $"{bytes / (1024.0 * 1024):F1} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        if (_connectivityProbe != null)
        {
            _connectivityProbe.ConnectivityChanged -= OnConnectivityChanged;
        }

        _disposed = true;
    }
}

