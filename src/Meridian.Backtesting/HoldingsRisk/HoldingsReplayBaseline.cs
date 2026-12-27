using System.Collections.Concurrent;
using System.Globalization;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Workstation;

namespace Meridian.Backtesting.HoldingsRisk;

/// <summary>One symbol's closes in a kept replay, or why it had none that could be used.</summary>
/// <param name="Values">In step with the baseline's dates.</param>
/// <param name="Excluded">Null when <paramref name="Values"/> is not.</param>
public sealed record KeptCloses(string Symbol, string? Source, string? PriceBasis, IReadOnlyList<double>? Values, string? Excluded);

/// <summary>
/// Everything a replay of one period used: the holdings, prices and reference facts, and the closes on
/// the dates replayed. A search looks through far more history than this; only the period it found is kept.
/// </summary>
public sealed record HoldingsReplayBaseline(HoldingsScenarioBaseline Holdings, IReadOnlyList<DateOnly> Dates, IReadOnlyList<KeptCloses> Closes);

/// <summary>Where one replay reads holdings, identities and past closes from.</summary>
internal sealed class ReplayInputs
{
    // Two moves further apart than this are a revision and not rounding.
    private const double RevisedMove = 0.0005;

    private readonly Func<string, DateOnly, CancellationToken, Task<Identity?>> _identify;
    private readonly Func<string, DateOnly, HoldingsPeriodReplayRequest, CancellationToken, Task<StoredCloses>> _read;
    private readonly HashSet<string> _kept;

    private ReplayInputs(
        ScenarioInputs scenario,
        Func<string, DateOnly, CancellationToken, Task<Identity?>> identify,
        Func<string, DateOnly, HoldingsPeriodReplayRequest, CancellationToken, Task<StoredCloses>> read,
        HoldingsReplayBaseline? pinned = null)
    {
        Scenario = scenario;
        _identify = identify;
        _read = read;
        Dates = pinned is null ? null : [.. pinned.Dates];
        _kept = pinned is null ? [] : pinned.Closes.Where(static item => item.Values is not null).Select(static item => item.Symbol).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>What a symbol named on a date.</summary>
    internal sealed record Identity(Guid? SecurityId, string? Currency);

    public ScenarioInputs Scenario { get; }

    /// <summary>The exact dates to replay, for a kept study; null when the closes found decide them.</summary>
    public DateOnly[]? Dates { get; }

    /// <summary>Whether the closes of <paramref name="symbol"/> are the kept ones.</summary>
    public bool HasKept(string symbol) => _kept.Contains(symbol);

    public Task<Identity?> IdentifyAsync(string symbol, DateOnly on, CancellationToken ct) => _identify(symbol, on, ct);

    public Task<StoredCloses> ReadClosesAsync(string symbol, DateOnly asOf, HoldingsPeriodReplayRequest request, CancellationToken ct) => _read(symbol, asOf, request, ct);

    public static ReplayInputs Live(StrategyBuilderDiscoveryService bars, HoldingsScenarioBook book, DateTimeOffset now) =>
        new(ScenarioInputs.Live(book, bars, now), Identify(bars), Read(bars));

    /// <summary>Only what was kept. Nothing is read from this host's bars or its Security Master.</summary>
    public static ReplayInputs Kept(HoldingsReplayBaseline baseline)
    {
        // Identity was settled when it was kept; a symbol it ruled out carries that reason.
        var closes = baseline.Closes.ToDictionary(static item => item.Symbol, StringComparer.Ordinal);
        return new ReplayInputs(ScenarioInputs.Kept(baseline.Holdings), static (_, _, _) => Task.FromResult<Identity?>(null),
            (symbol, _, _, _) => Task.FromResult(closes.TryGetValue(symbol, out var kept) ? ToStored(kept, baseline.Dates) : new StoredCloses([], [], null, "Its closes were not kept.")), baseline);
    }

    /// <summary>
    /// Today's holdings over the kept dates and closes, so the two sides differ by the holdings and their
    /// prices today and not by later corrections to history. A symbol with none kept is read from this host.
    /// </summary>
    public static ReplayInputs Today(StrategyBuilderDiscoveryService bars, HoldingsScenarioBook book, DateTimeOffset now, HoldingsReplayBaseline baseline)
    {
        var closes = baseline.Closes.Where(static item => item.Values is not null).ToDictionary(static item => item.Symbol, StringComparer.Ordinal);
        var live = Read(bars);
        return new ReplayInputs(ScenarioInputs.Live(book, bars, now), Identify(bars),
            (symbol, asOf, request, ct) => closes.TryGetValue(symbol, out var kept) ? Task.FromResult(ToStored(kept, baseline.Dates)) : live(symbol, asOf, request, ct), baseline);
    }

    /// <summary>
    /// How this host's stored closes differ from the kept ones, one sentence per symbol. Every kept symbol is
    /// read, held today or not, because the kept side of a comparison uses them all.
    /// </summary>
    public static async Task<IReadOnlyList<string>> RevisionsAsync(
        StrategyBuilderDiscoveryService bars, HoldingsReplayBaseline baseline, HoldingsPeriodReplayRequest request, DateOnly asOf, int concurrency, CancellationToken ct)
    {
        var (live, found) = (Read(bars), new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
        await Parallel.ForEachAsync(baseline.Closes.Where(static item => item.Values is not null), new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = ct }, async (kept, token) =>
        {
            if (Revision(kept, baseline.Dates, await live(kept.Symbol, asOf, request, token).ConfigureAwait(false)) is { } revision)
                found[kept.Symbol] = revision;
        }).ConfigureAwait(false);
        return [.. found.OrderBy(static item => item.Key, StringComparer.Ordinal).Select(static item => item.Value)];
    }

    private static Func<string, DateOnly, CancellationToken, Task<Identity?>> Identify(StrategyBuilderDiscoveryService bars) =>
        async (symbol, on, ct) => await bars.ResolveAsync(symbol, on, ct).ConfigureAwait(false) is { } card ? new Identity(card.SecurityId, card.Currency) : null;

    private static Func<string, DateOnly, HoldingsPeriodReplayRequest, CancellationToken, Task<StoredCloses>> Read(StrategyBuilderDiscoveryService bars) =>
        (symbol, asOf, request, ct) => StoredCloses.ReadAsync(bars, symbol, asOf, request.PriceBasis, request.BarSource, ct);

    private static StoredCloses ToStored(KeptCloses kept, IReadOnlyList<DateOnly> dates)
    {
        if (kept.Values is not { } values || values.Count != dates.Count || values.Count == 0)
            return new StoredCloses([], [], null, kept.Excluded ?? "Its closes were not kept.");
        var prices = dates.Zip(values).ToDictionary(static pair => pair.First, static pair => pair.Second);
        var basis = Enum.TryParse<HistoricalPriceBasis>(kept.PriceBasis, out var known) ? known : HistoricalPriceBasis.Unknown;
        var reading = new StoredReading(kept.Source ?? "kept", basis, prices, dates[^1], (decimal)values[^1]);
        return new StoredCloses([reading.Source], [reading], reading, null);
    }

    private static string? Revision(KeptCloses kept, IReadOnlyList<DateOnly> dates, StoredCloses stored)
    {
        var prices = stored.Selected?.Prices;
        if (prices is null || dates.Any(date => !prices.ContainsKey(date)))
            return $"The closes kept for {kept.Symbol} can no longer all be read from this host's stored bars. The comparison uses the kept ones.";
        // Moves from the first close, because a later dividend or split rescales every adjusted close and changes none of them.
        double Was(int t) => kept.Values![t] / kept.Values[0] - 1d;
        double IsNow(int t) => prices[dates[t]] / prices[dates[0]] - 1d;
        double Gap(int t) => Math.Abs(Was(t) - IsNow(t));
        var last = dates.Count - 1;
        // The end is what the comparison explains; an earlier close decides the lowest point.
        var worst = Gap(last) >= RevisedMove ? last : Enumerable.Range(0, dates.Count).MaxBy(Gap);
        return Gap(worst) < RevisedMove ? null : string.Create(CultureInfo.InvariantCulture,
            $"Stored closes for {kept.Symbol} have changed since: {Was(worst) * 100d:+0.00;-0.00;0.00}% from {dates[0]:yyyy-MM-dd} to {dates[worst]:yyyy-MM-dd} in {kept.Source} when kept, {IsNow(worst) * 100d:+0.00;-0.00;0.00}% in {stored.Selected!.Source} now. The comparison uses the kept ones.");
    }
}
