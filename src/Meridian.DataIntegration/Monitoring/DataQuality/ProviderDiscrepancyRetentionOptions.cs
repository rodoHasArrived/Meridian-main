using System.Globalization;

namespace Meridian.DataIntegration.Monitoring.DataQuality;

/// <summary>
/// Bounds for durable retention of live cross-provider discrepancies and for the dispute window the
/// order path consults. Read from the <c>ProviderDiscrepancyRetention</c> configuration section.
/// </summary>
public sealed record ProviderDiscrepancyRetentionOptions
{
    /// <summary>Configuration section the host reads these options from.</summary>
    public const string SectionKey = "ProviderDiscrepancyRetention";

    public const int MaxRetentionDays = 90;
    public const int MaxPendingRecordsLimit = 1_000_000;
    public const int MaxRecordsPerDayLimit = 5_000_000;
    public const int MaxRecordIntervalMilliseconds = 60_000;
    public const int MaxDisputeWindowSeconds = 3_600;

    /// <summary>When false, discrepancies are not written to disk (the dispute query still works in memory).</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>UTC days of discrepancy files kept; older day files are deleted.</summary>
    public int RetentionDays { get; init; } = 7;

    /// <summary>Discrepancies that may wait in memory for the writer; later ones are dropped and counted.</summary>
    public int MaxPendingRecords { get; init; } = 10_000;

    /// <summary>Records written per UTC day file; later ones are dropped and counted.</summary>
    public int MaxRecordsPerDay { get; init; } = 200_000;

    /// <summary>
    /// Minimum spacing between two persisted records for the same symbol, field and provider pair.
    /// A persistent disagreement raises a discrepancy on every compared tick; this keeps one per interval.
    /// Zero persists every discrepancy.
    /// </summary>
    public int MinRecordIntervalMilliseconds { get; init; } = 1_000;

    /// <summary>How far before an instant a retained disagreement still counts as current.</summary>
    public int DisputeWindowSeconds { get; init; } = 60;

    public static ProviderDiscrepancyRetentionOptions Default { get; } = new();

    /// <summary>Throws <see cref="ArgumentException"/> when any bound is outside its supported range.</summary>
    public void Validate()
    {
        Require(RetentionDays, 1, MaxRetentionDays, nameof(RetentionDays));
        Require(MaxPendingRecords, 1, MaxPendingRecordsLimit, nameof(MaxPendingRecords));
        Require(MaxRecordsPerDay, 1, MaxRecordsPerDayLimit, nameof(MaxRecordsPerDay));
        Require(MinRecordIntervalMilliseconds, 0, MaxRecordIntervalMilliseconds, nameof(MinRecordIntervalMilliseconds));
        Require(DisputeWindowSeconds, 1, MaxDisputeWindowSeconds, nameof(DisputeWindowSeconds));
    }

    /// <summary>
    /// Builds options from flat configuration values (<c>Section:Key</c> lookups). Absent keys keep
    /// the defaults; malformed or out-of-range values throw <see cref="ArgumentException"/>.
    /// </summary>
    public static ProviderDiscrepancyRetentionOptions Parse(Func<string, string?> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        var defaults = Default;
        var options = new ProviderDiscrepancyRetentionOptions
        {
            Enabled = ReadBool(read, nameof(Enabled), defaults.Enabled),
            RetentionDays = ReadInt(read, nameof(RetentionDays), defaults.RetentionDays),
            MaxPendingRecords = ReadInt(read, nameof(MaxPendingRecords), defaults.MaxPendingRecords),
            MaxRecordsPerDay = ReadInt(read, nameof(MaxRecordsPerDay), defaults.MaxRecordsPerDay),
            MinRecordIntervalMilliseconds = ReadInt(read, nameof(MinRecordIntervalMilliseconds), defaults.MinRecordIntervalMilliseconds),
            DisputeWindowSeconds = ReadInt(read, nameof(DisputeWindowSeconds), defaults.DisputeWindowSeconds)
        };
        options.Validate();
        return options;
    }

    private static int ReadInt(Func<string, string?> read, string key, int fallback)
    {
        var raw = read($"{SectionKey}:{key}");
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;
        return int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new ArgumentException($"{SectionKey}:{key} must be a whole number.");
    }

    private static bool ReadBool(Func<string, string?> read, string key, bool fallback)
    {
        var raw = read($"{SectionKey}:{key}");
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;
        return bool.TryParse(raw.Trim(), out var value)
            ? value
            : throw new ArgumentException($"{SectionKey}:{key} must be true or false.");
    }

    private static void Require(int value, int min, int max, string name)
    {
        if (value < min || value > max)
            throw new ArgumentException($"{SectionKey}:{name} must be between {min} and {max}.");
    }
}
