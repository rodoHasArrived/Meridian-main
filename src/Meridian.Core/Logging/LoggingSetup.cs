using Microsoft.Extensions.Configuration;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Json;

namespace Meridian.Core.Logging;

/// <summary>
/// Configures Serilog logging infrastructure for the Meridian.
/// Supports structured logging with console and file sinks, and runtime log level toggling (QW-53).
/// </summary>
public static class LoggingSetup
{
    private const long LogFileSizeLimitBytes = 16L * 1024L * 1024L;
    private const int RetainedLogFileCountLimit = 30;

    /// <summary>
    /// The file sink's output template. <c>{TraceId}</c>/<c>{SpanId}</c> carry the ambient
    /// <see cref="System.Diagnostics.Activity"/>, and <c>{Properties:j}</c> renders the remaining
    /// event and scope properties (for example the pipeline's <c>CorrelationId</c> and <c>Symbol</c>)
    /// that the message text does not already show.
    /// </summary>
    public const string FileOutputTemplate =
        "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] [{ThreadId}] {SourceContext} {Message:lj} {Properties:j} {TraceId} {SpanId}{NewLine}{Exception}";

    /// <summary>
    /// Environment switch for the JSON file sink, equivalent to <c>Serilog:JsonFile = true</c>.
    /// </summary>
    public const string JsonFileEnvironmentVariable = "MDC_LOG_JSON";

    private static ILogger? _logger;
    private static LoggingLevelSwitch? _levelSwitch;

    /// <summary>
    /// Gets the configured logger instance.
    /// </summary>
    public static ILogger Logger => _logger ?? Log.Logger;

    /// <summary>
    /// Gets the current minimum log level.
    /// </summary>
    public static LogEventLevel CurrentLevel => _levelSwitch?.MinimumLevel ?? LogEventLevel.Information;

    /// <summary>
    /// Sets the minimum log level at runtime (QW-53: Log Level Runtime Toggle).
    /// </summary>
    /// <param name="level">The new minimum log level.</param>
    public static void SetLogLevel(LogEventLevel level)
    {
        if (_levelSwitch != null)
        {
            var previousLevel = _levelSwitch.MinimumLevel;
            _levelSwitch.MinimumLevel = level;
            Log.Information("Log level changed from {PreviousLevel} to {NewLevel}", previousLevel, level);
        }
    }

    /// <summary>
    /// Sets the minimum log level at runtime using a string (case-insensitive).
    /// Valid values: Verbose, Debug, Information, Warning, Error, Fatal
    /// </summary>
    /// <param name="levelName">The log level name.</param>
    /// <returns>True if the level was set successfully.</returns>
    public static bool SetLogLevel(string levelName)
    {
        if (Enum.TryParse<LogEventLevel>(levelName, ignoreCase: true, out var level))
        {
            SetLogLevel(level);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Toggles between Information and Debug log levels.
    /// </summary>
    public static void ToggleDebug()
    {
        if (_levelSwitch == null)
            return;

        var newLevel = _levelSwitch.MinimumLevel == LogEventLevel.Debug
            ? LogEventLevel.Information
            : LogEventLevel.Debug;

        SetLogLevel(newLevel);
    }

    /// <summary>
    /// Gets whether debug logging is currently enabled.
    /// </summary>
    public static bool IsDebugEnabled => _levelSwitch?.MinimumLevel <= LogEventLevel.Debug;

    /// <summary>
    /// Initializes the logging infrastructure with bounded default file logging.
    /// Call this early in application startup.
    /// </summary>
    /// <param name="configuration">
    /// Optional configuration; its <c>Serilog</c> section supplies levels and the JSON switch
    /// (see <see cref="LoggingOptions"/>).
    /// </param>
    /// <param name="dataRoot">Root directory for log files.</param>
    public static void Initialize(IConfiguration? configuration = null, string dataRoot = "data")
        => Initialize(LoggingOptions.FromConfiguration(configuration), dataRoot);

    /// <summary>
    /// Initializes the logging infrastructure from already-read <see cref="LoggingOptions"/>.
    /// </summary>
    /// <param name="options">Levels and sink switches read from the <c>Serilog</c> section.</param>
    /// <param name="dataRoot">Root directory for log files.</param>
    public static void Initialize(LoggingOptions options, string dataRoot = "data")
    {
        ArgumentNullException.ThrowIfNull(options);

        // Create the level switch for runtime control (QW-53). Precedence, lowest to highest:
        // code default, Serilog:MinimumLevel:Default, MDC_DEBUG, MDC_LOG_LEVEL.
        _levelSwitch = new LoggingLevelSwitch(options.DefaultLevel ?? LogEventLevel.Information);

        // Check for debug mode from environment
        var debugEnv = Environment.GetEnvironmentVariable("MDC_DEBUG");
        if (debugEnv?.Equals("true", StringComparison.OrdinalIgnoreCase) == true)
        {
            _levelSwitch.MinimumLevel = LogEventLevel.Debug;
        }

        // Check for specific log level from environment
        var levelEnv = Environment.GetEnvironmentVariable("MDC_LOG_LEVEL");
        if (!string.IsNullOrWhiteSpace(levelEnv) && Enum.TryParse<LogEventLevel>(levelEnv, ignoreCase: true, out var envLevel))
        {
            _levelSwitch.MinimumLevel = envLevel;
        }

        _logger = CreateConfiguration(options, dataRoot, _levelSwitch).CreateLogger();
        Log.Logger = _logger;

        foreach (var warning in options.Warnings)
            _logger.Warning("Logging configuration: {LoggingConfigurationWarning}", warning);
    }

    /// <summary>
    /// Builds the logger configuration: level overrides, enrichers and the code-owned sinks.
    /// Separate from <see cref="Initialize(LoggingOptions, string)"/> so it can be exercised
    /// without replacing the process-wide logger.
    /// </summary>
    internal static LoggerConfiguration CreateConfiguration(
        LoggingOptions options,
        string dataRoot,
        LoggingLevelSwitch levelSwitch)
    {
        var logPath = Path.Combine(dataRoot, "_logs", "meridian-.log");
        var overrides = new Dictionary<string, LogEventLevel>(StringComparer.Ordinal)
        {
            ["Microsoft"] = LogEventLevel.Warning,
            ["System"] = LogEventLevel.Warning
        };
        foreach (var (source, level) in options.Overrides)
            overrides[source] = level;

        var loggerConfig = new LoggerConfiguration()
            .MinimumLevel.ControlledBy(levelSwitch);
        foreach (var (source, level) in overrides)
            loggerConfig = loggerConfig.MinimumLevel.Override(source, level);

        loggerConfig = loggerConfig
            .Enrich.FromLogContext()
            .Enrich.With<ThreadIdEnricher>()
            .Enrich.WithProperty("Application", "Meridian")
            .Enrich.With<SensitiveDataEnricher>()
            .WriteTo.Console(
                outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}",
                levelSwitch: levelSwitch)
            .WriteTo.File(
                path: logPath,
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: RetainedLogFileCountLimit,
                fileSizeLimitBytes: LogFileSizeLimitBytes,
                rollOnFileSizeLimit: true,
                outputTemplate: FileOutputTemplate,
                shared: true,
                flushToDiskInterval: TimeSpan.FromSeconds(1))
            // Error and Fatal events also reach in-process subscribers (the /api/errors buffer).
            .WriteTo.Sink(ErrorLogTap.Instance, LogEventLevel.Error);

        var jsonFile = options.JsonFile || IsJsonFileRequestedByEnvironment();
        if (jsonFile)
        {
            // Newline-delimited JSON with every property, TraceId and SpanId, for log shippers.
            // Same bounds as the text file; a separate path so text-log readers are unaffected.
            loggerConfig = loggerConfig.WriteTo.File(
                new JsonFormatter(renderMessage: true),
                path: Path.Combine(dataRoot, "_logs", "meridian-.json"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: RetainedLogFileCountLimit,
                fileSizeLimitBytes: LogFileSizeLimitBytes,
                rollOnFileSizeLimit: true,
                shared: true,
                flushToDiskInterval: TimeSpan.FromSeconds(1));
        }

        return loggerConfig;
    }

    private static bool IsJsonFileRequestedByEnvironment()
        => bool.TryParse(Environment.GetEnvironmentVariable(JsonFileEnvironmentVariable), out var enabled) && enabled;

    /// <summary>
    /// Creates a contextual logger for a specific component.
    /// </summary>
    public static ILogger ForContext<T>() => Logger.ForContext<T>();

    /// <summary>
    /// Creates a contextual logger with a custom source context.
    /// </summary>
    public static ILogger ForContext(string sourceContext) => Logger.ForContext("SourceContext", sourceContext);

    /// <summary>
    /// Creates a contextual logger for a specific type.
    /// </summary>
    public static ILogger ForContext(Type sourceType) => Logger.ForContext(sourceType);

    /// <summary>
    /// Flushes any buffered log entries and closes the logger.
    /// Call this during application shutdown.
    /// </summary>
    public static void CloseAndFlush()
    {
        Log.CloseAndFlush();
    }
}
