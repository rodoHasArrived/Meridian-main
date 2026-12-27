using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Application.Commands;
using Meridian.Platform.Scheduling;
using Meridian.Storage.Archival;

namespace Meridian;

/// <summary>
/// <c>--calendar-check [--lean-market-hours &lt;file&gt;] [--from &lt;date&gt;] [--to &lt;date&gt;] [--output &lt;dir&gt;]</c>:
/// compares Meridian's US equity calendar with LEAN's exchange-hours reference. Read-only: it never
/// changes the calendar. Exit 0 when dates and regular hours agree, 6 when they differ, 2 when the
/// arguments or the file cannot be used or the reference covers none of the dates.
/// </summary>
internal static class ExchangeCalendarCli
{
    private static readonly JsonSerializerOptions EvidenceJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static async Task<int> RunAsync(string[] args, CancellationToken ct)
    {
        // A path option without a path must not fall back to its default: checking the built-in data
        // would report success for a file that was never read.
        foreach (var option in new[] { "--lean-market-hours", "--output" })
        {
            // The next option is not a path: "--output --from <date>" would otherwise write to "--from".
            if (CliArguments.HasFlag(args, option)
                && (CliArguments.GetValue(args, option) is not { } value
                    || string.IsNullOrWhiteSpace(value)
                    || value.StartsWith("--", StringComparison.Ordinal)))
            {
                Console.Error.WriteLine($"{option} requires a path.");
                return 2;
            }
        }

        LeanUsEquityHours reference;
        try
        {
            reference = CliArguments.GetValue(args, "--lean-market-hours") is { } path
                ? LeanUsEquityHours.Parse(await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false))
                : LeanUsEquityHours.Pinned;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            Console.Error.WriteLine($"The LEAN market-hours file cannot be used: {ex.Message}");
            return 2;
        }

        if (!TryDate(args, "--from", reference.From, out var from) || !TryDate(args, "--to", reference.Through, out var to) || to < from)
        {
            Console.Error.WriteLine("--from and --to take dates as yyyy-MM-dd, and --to must not precede --from.");
            return 2;
        }

        var report = ExchangeHoursCheck.Compare(new TradingCalendar(), reference, from, to);
        Console.WriteLine($"US equity calendar against QuantConnect LEAN {report.ReferenceVersion}");
        if (report.Status == ExchangeHoursCheckStatus.NotCovered)
        {
            Console.WriteLine($"  not checked: the reference covers {reference.From:yyyy-MM-dd} to {reference.Through:yyyy-MM-dd}");
        }
        else
        {
            Console.WriteLine($"  compared {report.ComparedFrom:yyyy-MM-dd} to {report.ComparedThrough:yyyy-MM-dd}, {report.TradingDays} trading days; "
                + (report.EarlyClosesComparedFrom is { } early ? $"early closes from {early:yyyy-MM-dd}" : "early closes not covered"));
            Console.WriteLine(report.Status == ExchangeHoursCheckStatus.Agrees
                ? "  trading days, early closes and regular hours agree"
                : "  trading days, early closes or regular hours DIFFER");
            foreach (var difference in report.Differences)
            {
                var range = difference.From == difference.Through
                    ? $"{difference.From:yyyy-MM-dd}"
                    : $"{difference.From:yyyy-MM-dd} to {difference.Through:yyyy-MM-dd} ({difference.Days} days)";
                Console.WriteLine($"  {difference.Kind} {range}: {difference.Detail}");
            }
        }

        if (CliArguments.GetValue(args, "--output") is { } output)
        {
            var evidence = Path.Combine(output, "exchange-calendar-check.json");
            await AtomicFileWriter.WriteAsync(evidence, JsonSerializer.Serialize(report, EvidenceJson) + "\n", ct).ConfigureAwait(false);
            Console.WriteLine($"Wrote {evidence}");
        }

        return report.Status switch
        {
            ExchangeHoursCheckStatus.Agrees => 0,
            ExchangeHoursCheckStatus.Differs => 6,
            _ => 2
        };
    }

    private static bool TryDate(string[] args, string name, DateOnly fallback, out DateOnly date)
    {
        date = fallback;
        return !CliArguments.HasFlag(args, name)
            || DateOnly.TryParseExact(CliArguments.GetValue(args, name), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }
}
