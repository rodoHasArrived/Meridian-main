namespace Meridian.Platform.Diagnostics;

/// <summary>
/// Result of the shutdown operation.
/// </summary>
public readonly record struct ShutdownResult(
    bool Success,
    ShutdownReason Reason,
    DateTimeOffset StartedAt = default,
    DateTimeOffset CompletedAt = default,
    double DurationMs = 0,
    long EventsFlushed = 0,
    bool FlushTimeoutOccurred = false,
    int ComponentsDisposed = 0,
    string? ErrorMessage = null,
    string[]? Warnings = null,
    string CorrelationId = ""
);

/// <summary>
/// Reason for shutdown.
/// </summary>
public enum ShutdownReason : byte
{
    Unknown,
    UserRequested,
    ProcessExit,
    SignalReceived,
    Error,
    MaintenanceWindow,
    ConfigurationChange,
    HealthCheckFailed,
    ResourceExhausted
}
