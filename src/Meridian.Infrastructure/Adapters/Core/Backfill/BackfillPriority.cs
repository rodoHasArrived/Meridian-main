namespace Meridian.Infrastructure.Adapters.Core;

/// <summary>
/// Priority level for backfill jobs.
/// </summary>
public enum BackfillPriority : byte
{
    /// <summary>System-critical gaps (highest priority).</summary>
    Critical = 0,

    /// <summary>User-requested immediate backfill.</summary>
    High = 10,

    /// <summary>Standard backfill operations.</summary>
    Normal = 50,

    /// <summary>Background fill when idle.</summary>
    Low = 100,

    /// <summary>Fill when no other work is pending.</summary>
    Deferred = 200
}
