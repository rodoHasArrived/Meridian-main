using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Application.Composition.Startup;
using Meridian.Contracts.Backfill;
using Meridian.Storage.Archival;
using Serilog;

namespace Meridian.Application.Backfill;

/// <summary>
/// Compares free space on the data volume with the data-root readiness threshold before a backfill,
/// and keeps one free-space reading a day so a days-until-full estimate rests on measurements.
/// </summary>
internal static class BackfillStorageChecker
{
    /// <summary>Readings closer together than this do not make a trend.</summary>
    internal static readonly TimeSpan MinimumTrend = TimeSpan.FromDays(3);

    /// <summary>Older readings are dropped, so an old clean-up does not hide present growth.</summary>
    internal static readonly TimeSpan TrendWindow = TimeSpan.FromDays(30);

    /// <summary>Measures the volume and records today's reading. A failure to record never fails the preview.</summary>
    public static BackfillStorageCheck Check(string dataRoot, DateTimeOffset now, ILogger log, Func<string, long?>? freeBytes = null)
    {
        var free = (freeBytes ?? DataRootReadiness.AvailableFreeBytes)(dataRoot);
        if (free is not { } bytes)
            return Evaluate(null, [], now);

        var path = Path.Combine(dataRoot, "_status", "free-space-readings.json");
        var readings = Read(path, now, log);
        var result = Evaluate(bytes, readings, now);
        if (!readings.Any(reading => reading.At.UtcDateTime.Date == now.UtcDateTime.Date))
        {
            try
            {
                AtomicFileWriter.Write(path, JsonSerializer.Serialize([.. readings, new FreeSpaceReading(now, bytes)],
                    FreeSpaceReadingJsonContext.Default.FreeSpaceReadingArray));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.Warning(ex, "Could not record today's free-space reading");
            }
        }
        return result;
    }

    internal static BackfillStorageCheck Evaluate(long? free, IReadOnlyList<FreeSpaceReading> readings, DateTimeOffset now)
    {
        const long threshold = DataRootReadiness.CriticalFreeBytes;
        if (free is not { } bytes)
            return new(null, threshold, false, null, null, "Free space on the data volume could not be measured.");

        double? days = null;
        DateTimeOffset? since = null;
        if (readings.OrderBy(reading => reading.At).FirstOrDefault() is { } oldest && now - oldest.At >= MinimumTrend &&
            oldest.FreeBytes > bytes)
        {
            days = bytes / ((oldest.FreeBytes - bytes) / (now - oldest.At).TotalDays);
            since = oldest.At;
        }

        var low = bytes < threshold;
        var message = string.Create(CultureInfo.InvariantCulture, $"{ToGb(bytes):F1} GB free on the data volume.");
        if (low)
            message += string.Create(CultureInfo.InvariantCulture,
                $" That is below the {ToGb(threshold):F0} GB warning level; writes fail when the volume fills. Free some space first.");
        if (days is { } left)
            message += string.Create(CultureInfo.InvariantCulture,
                $" Estimate: full in about {Math.Floor(left):N0} days at the rate measured since {since:yyyy-MM-dd}.");
        return new(bytes, threshold, low, days, since, message);
    }

    private static double ToGb(long bytes) => bytes / (1024d * 1024d * 1024d);

    private static FreeSpaceReading[] Read(string path, DateTimeOffset now, ILogger log)
    {
        try
        {
            var stored = JsonSerializer.Deserialize(File.ReadAllText(path), FreeSpaceReadingJsonContext.Default.FreeSpaceReadingArray) ?? [];
            return [.. stored.Where(reading => reading is { FreeBytes: >= 0 } && reading.At <= now && now - reading.At <= TrendWindow)];
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            log.Warning(ex, "Could not read the recorded free-space readings; no trend is shown");
            return [];
        }
    }
}

/// <summary>Free bytes on the data volume at one time.</summary>
internal sealed record FreeSpaceReading(DateTimeOffset At, long FreeBytes);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(FreeSpaceReading[]))]
internal sealed partial class FreeSpaceReadingJsonContext : JsonSerializerContext;
