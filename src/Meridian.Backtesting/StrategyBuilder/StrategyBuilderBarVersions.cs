using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Backtesting.Engine;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;
using Meridian.Storage.Backfill;
using Meridian.Storage.Replay;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>One stored version of a daily bar.</summary>
/// <param name="ReceivedAtUtc">When it was received; null when it was stored without a receipt time.</param>
/// <param name="Used">Whether a run over the requested days and cutoff reads it.</param>
/// <param name="AfterCutoff">Whether it arrived after the requested data cutoff.</param>
public sealed record StrategyBuilderBarVersion(
    decimal Open, decimal High, decimal Low, decimal Close, long Volume, DateTimeOffset? ReceivedAtUtc, bool Used, bool AfterCutoff)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public VolumeAvailability VolumeStatus { get; init; }

    /// <summary>Retains the feed, VWAP and count when those are what changed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HistoricalAggregateWindow? AggregateWindow { get; init; }

    /// <summary>A revision can change only the fractional part of the volume.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)]
    public decimal? ExactVolume { get; init; }

    /// <summary>Keep the reported precision in clients whose JSON numbers are doubles.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? VwapText => AggregateWindow?.Vwap?.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>This version won within its series, but the session cannot be used across the conflicting inputs.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SelectedWithinSeries { get; init; }
}

/// <summary>A session one source reported more than once with different values.</summary>
/// <param name="Versions">Oldest first. None is used when the source left the session out of a later download of the whole series.</param>
public sealed record StrategyBuilderChangedBar(
    string Symbol, DateOnly Session, string Source, HistoricalPriceBasis PriceBasis, IReadOnlyList<StrategyBuilderBarVersion> Versions)
{
    /// <summary>Distinguishes legacy adjustment populations with the same declared price basis.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? IsAdjusted { get; init; }

    /// <summary>Why the selected versions for this source and session cannot be used together.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProjectionProblem { get; init; }
}

/// <summary>Stored daily bars with more than one version.</summary>
/// <param name="ChangedSessions">All that were found; <see cref="Bars"/> lists the latest <see cref="StrategyBuilderBarVersionService.MaxBars"/>.</param>
/// <param name="Error">Why the stored bars could not be read; null when they were.</param>
public sealed record StrategyBuilderBarVersionsResponse(
    int ChangedSessions, IReadOnlyList<StrategyBuilderChangedBar> Bars, string? Error = null);

/// <summary>
/// Shows which stored daily bars changed after they were first downloaded, and which version a
/// backtest over the same days and data cutoff reads. It applies the rule the backtest applies.
/// </summary>
public sealed class StrategyBuilderBarVersionService(string dataRoot)
{
    /// <summary>Most changed sessions listed in one response.</summary>
    public const int MaxBars = 500;

    /// <summary>Most symbols one request may name.</summary>
    public const int MaxSymbols = 20;

    /// <summary>What is wrong with the request, or null.</summary>
    public static string? Problem(IReadOnlyList<string> symbols, DateOnly from, DateOnly to) =>
        symbols.Count is 0 or > MaxSymbols ? $"Name between 1 and {MaxSymbols} symbols."
        : symbols.FirstOrDefault(static symbol => !StrategyBuilderDividendStore.IsValidSymbol(symbol)) is { } invalid ? $"'{invalid}' is not a valid symbol."
        : from > to ? "The first day must be on or before the last day."
        : null;

    public async Task<StrategyBuilderBarVersionsResponse> ListAsync(
        IReadOnlyList<string> symbols, DateOnly from, DateOnly to, DateTimeOffset? receivedThrough, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(symbols);
        if (Problem(symbols, from, to) is { } problem)
            throw new ArgumentException(problem, nameof(symbols));

        var changed = new List<StrategyBuilderChangedBar>();
        try
        {
            foreach (var symbol in symbols.Distinct(StringComparer.OrdinalIgnoreCase))
                changed.AddRange(await ListAsync(symbol, from, to, receivedThrough, ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            return new(0, [], $"The stored bars could not be read: {ex.Message}");
        }

        return new(changed.Count, [.. changed.OrderByDescending(static row => row.Session)
            .ThenBy(static row => row.Symbol, StringComparer.Ordinal).ThenBy(static row => row.Source, StringComparer.Ordinal).Take(MaxBars)]);
    }

    private async Task<IEnumerable<StrategyBuilderChangedBar>> ListAsync(
        string symbol, DateOnly from, DateOnly to, DateTimeOffset? receivedThrough, CancellationToken ct)
    {
        // The layout the backtest engine replays: a folder per symbol, or the root.
        var root = Path.GetFullPath(dataRoot);
        var directory = Path.Combine(root, symbol.ToUpperInvariant());
        var downloads = new SeriesDownloads(dataRoot, receivedThrough ?? DateTimeOffset.UtcNow);
        var replayer = new JsonlReplayer(Directory.Exists(directory) ? directory : root,
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { [symbol] = 0 }, from, to);
        var stored = new List<MarketEvent>();
        await foreach (var item in replayer.ReadEventsAsync(ct).ConfigureAwait(false))
        {
            if (item.Payload is HistoricalBar)
                stored.Add(item);
        }

        bool Known(MarketEvent item) => receivedThrough is null || item.ReceivedAtUtc <= receivedThrough;
        var selected = await HistoricalBarVersions.SelectAsync([.. stored.Where(Known)], downloads, from, null, ct).ConfigureAwait(false);
        var used = selected.ToHashSet(ReferenceEqualityComparer.Instance);
        // The backtest checks the selected source and session across all
        // feeds, including series that have no revisions to list here.
        var problems = selected.GroupBy(static item => (BacktestInputEvidence.SourceLabel(item.Source), Bar(item).SessionDate))
            .Where(static group => group.Skip(1).Any())
            .Select(static group => (group.Key, Reason: HistoricalBarVersions.ProjectionProblem(group.Select(Bar))))
            .Where(static row => row.Reason is not null)
            .ToDictionary(static row => row.Key, static row => row.Reason);

        return stored
            .GroupBy(static item => (Source: BacktestInputEvidence.SourceLabel(item.Source), Bar(item).SessionDate,
                Bar(item).PriceBasis, Bar(item).IsAdjusted, Bar(item).AggregateWindow?.Feed))
            .Where(group => group.Select(BackfillBatchRevision.HashRow).Distinct().Skip(1).Any() || group.Any(item => Known(item) && !used.Contains(item)))
            .Select(group =>
            {
                var problem = problems.GetValueOrDefault((group.Key.Source, group.Key.SessionDate));
                return new StrategyBuilderChangedBar(symbol.ToUpperInvariant(), group.Key.SessionDate, group.Key.Source, group.Key.PriceBasis,
                    [.. group.OrderBy(static item => item.ReceivedAtUtc)
                        .Select(item => new StrategyBuilderBarVersion(Bar(item).Open, Bar(item).High, Bar(item).Low, Bar(item).Close, Bar(item).Volume,
                            item.ReceivedAtUtc == default ? null : item.ReceivedAtUtc, problem is null && used.Contains(item), !Known(item))
                        {
                            AggregateWindow = Bar(item).AggregateWindow,
                            VolumeStatus = Bar(item).VolumeStatus,
                            ExactVolume = Bar(item).ExactVolume,
                            SelectedWithinSeries = problem is not null && used.Contains(item)
                        })
                        .Distinct()])
                { IsAdjusted = group.Key.IsAdjusted, ProjectionProblem = problem };
            });
    }

    private static HistoricalBar Bar(MarketEvent item) => (HistoricalBar)item.Payload;

}
