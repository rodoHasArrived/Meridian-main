using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Domain.Models;
using Tokens = Meridian.Contracts.Workstation.HoldingsLossStudyTokens;

namespace Meridian.Backtesting.HoldingsRisk;

/// <summary>One source's positive daily closes for a symbol, on one price basis.</summary>
internal sealed record StoredReading(string Source, HistoricalPriceBasis Basis, IReadOnlyDictionary<DateOnly, double> Prices, DateOnly LastDate, decimal LastClose);

/// <summary>
/// The stored closes a study of current holdings may read for one symbol. No source and no price
/// basis is ever substituted for the one asked for.
/// </summary>
/// <param name="Sources">Every source storing bars for the symbol.</param>
/// <param name="Readings">Each source whose closes fit the requested basis.</param>
/// <param name="Selected">The one to use; null when there is a <paramref name="Problem"/>.</param>
internal sealed record StoredCloses(IReadOnlyList<string> Sources, IReadOnlyList<StoredReading> Readings, StoredReading? Selected, string? Problem)
{
    internal static async Task<StoredCloses> ReadAsync(
        StrategyBuilderDiscoveryService bars, string symbol, DateOnly asOf, string basis, string? barSource, CancellationToken ct)
    {
        // The reader's own basis verdict asks for one exact basis. A move only needs its two closes to
        // share a basis, so the declared bases are judged here; see BasisProblem.
        async Task<StrategyBuilderDiscoveryService.History> LoadAsync(string? source) =>
            await bars.LoadAsync(symbol, asOf, StrategyBuilderDiscoveryPriceBasis.Adjusted, source, int.MaxValue, ct).ConfigureAwait(false);

        var wanted = barSource?.Trim();
        var history = await LoadAsync(null).ConfigureAwait(false);
        var sources = history.Quality.Sources;
        var readings = new List<StoredReading>();
        if (sources.Count <= 1)
        {
            Admit(readings, history, basis);
        }
        else
        {
            foreach (var source in sources.Where((source, i) => i < HoldingsLossStudyService.MaximumSources || source.Equals(wanted, StringComparison.OrdinalIgnoreCase)))
            {
                var reading = await LoadAsync(source).ConfigureAwait(false);
                Admit(readings, reading, basis);
                if (source.Equals(wanted, StringComparison.OrdinalIgnoreCase))
                    history = reading;
            }
        }

        var selected = sources.Count <= 1
            ? readings.FirstOrDefault()
            : readings.FirstOrDefault(reading => reading.Source.Equals(wanted, StringComparison.OrdinalIgnoreCase));
        if (selected is not null)
            return new StoredCloses(sources, readings, selected, null);
        return new StoredCloses(sources, readings, null,
            sources.Count > 1 && string.IsNullOrEmpty(wanted)
                ? $"Its bars come from {string.Join(" and ", sources)}. Choose which source to read."
                : sources.Count > 1 && !sources.Contains(wanted, StringComparer.OrdinalIgnoreCase)
                    ? $"{wanted} stores no bars for it (stored sources: {string.Join(", ", sources)}); another source was not substituted."
                    : BasisProblem(history, basis) ?? ReadProblem(history));
    }

    /// <summary>
    /// The dates more than half of the members have a close for, so one member's missing days do not
    /// define them; an even split counts only when the others had not begun trading. Weekends count
    /// only when every member trades them, so coins cannot push shares out of a study.
    /// </summary>
    internal static IEnumerable<DateOnly> Calendar(IReadOnlyList<IReadOnlyDictionary<DateOnly, double>> members)
    {
        var firsts = members.Select(static closes => closes.Keys.Min()).ToArray();
        var everyDay = members.All(static closes => closes.Keys.Any(IsWeekend));
        return members.SelectMany(static closes => closes.Keys)
            .Where(date => everyDay || !IsWeekend(date))
            .GroupBy(static date => date)
            .Where(group =>
            {
                var holders = group.Count();
                return holders * 2 > members.Count
                    || holders * 2 == members.Count && firsts.Count(first => first > group.Key) == members.Count - holders;
            })
            .Select(static group => group.Key)
            .Order();
    }

    internal static bool IsWeekend(DateOnly date) => date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;

    // The reader's message for a failed read can name a path on the host.
    private static string ReadProblem(StrategyBuilderDiscoveryService.History history) => history.Quality.Findings.FirstOrDefault() switch
    {
        null => "No daily bars are stored for it.",
        var finding when finding.StartsWith("Could not read", StringComparison.Ordinal) => "Its stored bars could not be read.",
        var finding => finding
    };

    /// <summary>Why the stored bases cannot be read under the requested one, or null when they can.</summary>
    private static string? BasisProblem(StrategyBuilderDiscoveryService.History history, string wanted)
    {
        if (history.Bars.Count == 0)
            return null;
        var bases = history.Quality.PriceBases;
        var declared = string.Join(" and ", bases);
        if (bases.Count != 1)
            return $"Its stored closes mix price bases ({declared}), so a move between them is not a price move.";
        return (wanted, bases[0]) switch
        {
            (Tokens.BasisAsStored, _) => null,
            (Tokens.BasisAdjusted, HistoricalPriceBasis.SplitAdjusted or HistoricalPriceBasis.FullyAdjusted) => null,
            (Tokens.BasisAsTraded, HistoricalPriceBasis.Raw) => null,
            (_, HistoricalPriceBasis.Unknown) => "Its source does not declare whether the stored closes are adjusted. Study prices as stored to include it.",
            _ => $"Its stored closes are {declared}, not {wanted}; another basis was not substituted."
        };
    }

    private static void Admit(List<StoredReading> readings, StrategyBuilderDiscoveryService.History history, string wanted)
    {
        if (history.Bars.Count == 0 || BasisProblem(history, wanted) is not null)
            return;
        // A close of zero or less has no return from it or to it.
        var prices = history.Bars.Where(static bar => bar.Close > 0d && double.IsFinite(bar.Close)).ToDictionary(static bar => bar.Date, static bar => bar.Close);
        if (prices.Count == 0)
            return;
        var last = prices.Keys.Max();
        readings.Add(new StoredReading(history.Quality.Sources[0], history.Quality.PriceBases[0], prices, last, (decimal)prices[last]));
    }
}
