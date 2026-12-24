using Meridian.Infrastructure.Adapters.Core;

namespace Meridian.Storage.Backfill;

/// <summary>Historical bars left out of a daily read because their file declares another granularity.</summary>
public sealed record NonDailyBarExclusion(string Symbol, DataGranularity Granularity, long Bars);

/// <summary>
/// The <c>bar_{granularity}</c> file prefix. A <c>HistoricalBar</c> carries only a session date, so
/// for bars in these files the name is the only record of a non-daily granularity.
/// </summary>
public static class BackfillBarFiles
{
    private static readonly (DataGranularity Granularity, string Name)[] Names =
    [
        (DataGranularity.Daily, "daily"),
        (DataGranularity.Hour1, "hourly"),
        (DataGranularity.Minute1, "1min"),
        (DataGranularity.Minute5, "5min"),
        (DataGranularity.Minute15, "15min"),
        (DataGranularity.Minute30, "30min"),
        (DataGranularity.Hour4, "4hour"),
        (DataGranularity.Weekly, "weekly"),
        (DataGranularity.Monthly, "monthly")
    ];

    /// <summary>The file prefix for a granularity.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The granularity has no prefix.</exception>
    public static string Prefix(DataGranularity granularity)
    {
        foreach (var (known, name) in Names)
        {
            if (known == granularity)
                return $"bar_{name}";
        }

        throw new ArgumentOutOfRangeException(nameof(granularity), granularity, "Unsupported backfill bar granularity.");
    }

    /// <summary>The granularity a file name declares, or null when it declares none.</summary>
    public static DataGranularity? DeclaredGranularity(string path)
    {
        var tokens = Path.GetFileName(path).Split('_', '.');
        for (var index = 0; index < tokens.Length - 1; index++)
        {
            if (tokens[index] != "bar")
                continue;
            foreach (var (granularity, name) in Names)
            {
                if (tokens[index + 1] == name)
                    return granularity;
            }
        }

        return null;
    }

    /// <summary>The declared granularity when it is not daily; otherwise null.</summary>
    public static DataGranularity? DeclaredNonDaily(string path) =>
        DeclaredGranularity(path) is { } granularity && granularity != DataGranularity.Daily ? granularity : null;
}
