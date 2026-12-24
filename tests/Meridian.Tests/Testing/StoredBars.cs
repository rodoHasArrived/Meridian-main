using System.Globalization;
using System.Text;
using Meridian.Contracts.Domain.Models;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Storage.Backfill;

namespace Meridian.Testing;

/// <summary>Stores daily bars through Meridian's own writers, so tests exercise their real layouts.</summary>
internal static class StoredBars
{
    internal static readonly DateOnly First = new(2026, 1, 5);

    /// <summary>Imports consecutive weekday bars from <see cref="First"/>, as <c>--import-bars-csv</c> does.</summary>
    internal static async Task WriteAsync(string dataRoot, string symbol, string source, int count = 1)
    {
        var csv = new StringBuilder("Date,Open,High,Low,Close,Volume\n");
        var date = First;
        for (var index = 0; index < count; date = date.AddDays(1))
        {
            if (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                continue;
            var close = 100 + index++;
            csv.Append(CultureInfo.InvariantCulture, $"{date:yyyy-MM-dd},{close},{close + 1},{close - 1},{close},1000000\n");
        }

        var path = Path.Combine(dataRoot, $"{symbol}.import.csv");
        await File.WriteAllTextAsync(path, csv.ToString());
        await CsvHistoricalBarImporter.ImportAsync(path, dataRoot, symbol, source);
        File.Delete(path);
    }

    /// <summary>Stores one bar as a deployment-scheduled backfill does.</summary>
    internal static Task WriteScheduledBackfillAsync(
        string dataRoot, string symbol, DataGranularity granularity = DataGranularity.Daily) =>
        new JsonlBackfillBarWriter(dataRoot).WriteAsync(
            granularity, [new HistoricalBar(symbol, First, 100m, 101m, 99m, 100m, 1_000_000, "stooq", 1)], "stooq");
}
