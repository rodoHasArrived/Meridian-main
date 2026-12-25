using System.Globalization;
using Meridian.Backtesting.Sdk;
using Meridian.Strategies.Models;

namespace Meridian.Strategies.Services;

/// <summary>How a <see cref="StrategyRunFillComparison"/> reads.</summary>
public static class StrategyRunFillComparisonStatus
{
    /// <summary>The two runs cannot be compared fill by fill; the detail says why.</summary>
    public const string Unassessed = "unassessed";

    /// <summary>Every order pairs, with the same quantity and price, within a minute.</summary>
    public const string Agrees = "agrees";
    public const string Differences = "differences";
}

/// <summary>One symbol's share of a <see cref="StrategyRunFillComparison"/>.</summary>
/// <param name="PriceEffect">Positive when the observed run traded at worse prices than the backtest.</param>
public sealed record StrategyRunFillSymbolComparison(
    string Symbol, int Matched, int BacktestOnly, int ObservedOnly, decimal PriceEffect);

/// <summary>
/// Which filled orders of an observed run its backtest also produced, and how the pairs differ in
/// time, quantity, price and commission. Evidence for review: it changes no limit, approval or order.
/// </summary>
/// <param name="From">First UTC date both runs cover.</param>
/// <param name="To">Last UTC date both runs cover.</param>
/// <param name="Matched">Orders paired by symbol and side, at most a day apart.</param>
/// <param name="BacktestOnly">Backtest orders the observed run has no counterpart for.</param>
/// <param name="ObservedOnly">Observed orders the backtest has no counterpart for.</param>
/// <param name="QuantityDifferences">Pairs that filled different quantities.</param>
/// <param name="MedianDelaySeconds">Median of observed less backtest fill time over the pairs; positive is later.</param>
/// <param name="LargestDelaySeconds">The pair furthest apart in either direction, signed the same way.</param>
/// <param name="PriceEffect">
/// Price difference on the quantity each pair shares, before contract multipliers. Positive is a
/// cost to the observed run.
/// </param>
/// <param name="PriceEffectBasisPoints">The same effect over the pairs' backtest traded value.</param>
/// <param name="CommissionDifference">Observed less backtest commission over the pairs.</param>
/// <param name="UnmatchedValue">Traded value, before contract multipliers, of orders only one run filled.</param>
public sealed record StrategyRunFillComparison(
    string Status, string Detail, string? BacktestRunId, DateOnly? From = null, DateOnly? To = null,
    int Matched = 0, int BacktestOnly = 0, int ObservedOnly = 0, int QuantityDifferences = 0,
    double? MedianDelaySeconds = null, double? LargestDelaySeconds = null,
    decimal? PriceEffect = null, decimal? PriceEffectBasisPoints = null,
    decimal? CommissionDifference = null, decimal? UnmatchedValue = null,
    IReadOnlyList<StrategyRunFillSymbolComparison>? Symbols = null);

/// <summary>Pairs the filled orders of a paper or live run with those of a backtest of the same strategy.</summary>
public static class StrategyRunFillAttribution
{
    /// <summary>
    /// Orders further apart than this are different decisions, not one decision filled late. A day
    /// lets a daily-bar fill stamped at the bar pair with the order the running strategy sent.
    /// </summary>
    internal static readonly TimeSpan PairingWindow = TimeSpan.FromDays(1);
    private const int MaxSymbols = 10;

    /// <summary>Dates both runs cover, or null when either period is unknown or they do not meet.</summary>
    internal static (DateOnly From, DateOnly To)? SharedPeriod(StrategyRunEntry backtest, StrategyRunEntry observed)
    {
        if (backtest.Metrics?.Request is not { } request || observed.EndedAt is not { } ended)
            return null;
        var started = DateOnly.FromDateTime(observed.StartedAt.UtcDateTime);
        var stopped = DateOnly.FromDateTime(ended.UtcDateTime);
        var from = request.From > started ? request.From : started;
        var to = request.To < stopped ? request.To : stopped;
        return from <= to ? (from, to) : null;
    }

    internal static bool RetainsFills(StrategyRunEntry run) =>
        run.Metrics is not null && run.ObservedFillCount is { } count && count == (run.Metrics.Fills?.Count ?? 0);

    /// <summary>
    /// Compares <paramref name="observed"/> with <paramref name="backtest"/> over the dates both
    /// cover. The caller decides whether the two runs are the same strategy and parameters.
    /// </summary>
    public static StrategyRunFillComparison Compare(StrategyRunEntry? backtest, StrategyRunEntry observed)
    {
        ArgumentNullException.ThrowIfNull(observed);
        if (backtest is null)
            return Unassessed(null, "No backtest is available to set beside this run's fills.");
        if (!RetainsFills(observed))
            return Unassessed(backtest.RunId, "This run did not retain its individual fills, so their timing and prices cannot be compared.");
        if (!RetainsFills(backtest))
            return Unassessed(backtest.RunId, "The backtest kept only a summary of its fills, so their timing and prices cannot be compared.");
        if (SharedPeriod(backtest, observed) is not { } period)
            return Unassessed(backtest.RunId, "The backtest does not cover the dates this run traded. Rerun it over those dates to compare fills.");

        var expected = ReadOrders(backtest.Metrics!.Fills, period);
        var actual = ReadOrders(observed.Metrics!.Fills, period);
        if (expected.Count == 0 && actual.Count == 0)
            return Unassessed(backtest.RunId, "Neither run filled an order on the dates both cover.") with { From = period.From, To = period.To };

        var pairs = new List<(FilledOrder Backtest, FilledOrder Observed)>();
        var backtestOnly = new List<FilledOrder>();
        var observedOnly = new List<FilledOrder>();
        foreach (var key in expected.Select(Key).Union(actual.Select(Key)))
            Pair([.. expected.Where(order => Key(order) == key)], [.. actual.Where(order => Key(order) == key)],
                static order => order.At, pairs, backtestOnly, observedOnly);

        var delays = pairs.Select(pair => (pair.Observed.At - pair.Backtest.At).TotalSeconds).Order().ToArray();
        var priceEffect = pairs.Sum(PriceEffect);
        var tradedValue = pairs.Sum(pair => SharedQuantity(pair) * pair.Backtest.Price);
        var quantityDifferences = pairs.Count(pair => pair.Backtest.Quantity != pair.Observed.Quantity);
        var agrees = backtestOnly.Count == 0 && observedOnly.Count == 0 && quantityDifferences == 0
            && pairs.All(pair => pair.Backtest.Price == pair.Observed.Price)
            && delays.All(delay => Math.Abs(delay) <= 60d);
        var comparison = new StrategyRunFillComparison(
            agrees ? StrategyRunFillComparisonStatus.Agrees : StrategyRunFillComparisonStatus.Differences,
            string.Empty, backtest.RunId, period.From, period.To,
            pairs.Count, backtestOnly.Count, observedOnly.Count, quantityDifferences,
            Median(delays), delays.Length == 0 ? null : delays.MaxBy(Math.Abs),
            pairs.Count == 0 ? null : decimal.Round(priceEffect, 2),
            tradedValue > 0m ? decimal.Round(priceEffect / tradedValue * 10_000m, 2) : null,
            pairs.Count == 0 ? null : decimal.Round(pairs.Sum(pair => pair.Observed.Commission - pair.Backtest.Commission), 2),
            decimal.Round(backtestOnly.Concat(observedOnly).Sum(order => Math.Abs(order.Quantity) * order.Price), 2),
            pairs.Select(pair => pair.Backtest.Symbol)
                .Concat(backtestOnly.Select(order => order.Symbol)).Concat(observedOnly.Select(order => order.Symbol))
                .Distinct(StringComparer.Ordinal)
                .Select(symbol => new StrategyRunFillSymbolComparison(symbol,
                    pairs.Count(pair => pair.Backtest.Symbol == symbol),
                    backtestOnly.Count(order => order.Symbol == symbol),
                    observedOnly.Count(order => order.Symbol == symbol),
                    decimal.Round(pairs.Where(pair => pair.Backtest.Symbol == symbol).Sum(PriceEffect), 2)))
                .OrderByDescending(row => row.BacktestOnly + row.ObservedOnly)
                .ThenByDescending(row => Math.Abs(row.PriceEffect))
                .ThenBy(row => row.Symbol, StringComparer.Ordinal)
                .Take(MaxSymbols)
                .ToArray());
        return comparison with { Detail = Describe(comparison) };
    }

    private static StrategyRunFillComparison Unassessed(string? backtestRunId, string detail) =>
        new(StrategyRunFillComparisonStatus.Unassessed, detail, backtestRunId);

    // Walks both sides in time order, so one missed fill leaves later fills correctly paired.
    internal static void Pair<T>(T[] expected, T[] actual, Func<T, DateTimeOffset> at,
        List<(T, T)> pairs, List<T> backtestOnly, List<T> observedOnly)
    {
        int left = 0, right = 0;
        while (left < expected.Length && right < actual.Length)
        {
            var gap = at(actual[right]) - at(expected[left]);
            if (gap.Duration() <= PairingWindow)
                pairs.Add((expected[left++], actual[right++]));
            else if (gap > TimeSpan.Zero)
                backtestOnly.Add(expected[left++]);
            else
                observedOnly.Add(actual[right++]);
        }
        backtestOnly.AddRange(expected[left..]);
        observedOnly.AddRange(actual[right..]);
    }

    // Partial fills of one order are one decision, so they are read at their average price.
    private static List<FilledOrder> ReadOrders(IEnumerable<FillEvent> fills, (DateOnly From, DateOnly To) period) =>
        fills.Where(fill => fill.FilledQuantity != 0
                && DateOnly.FromDateTime(fill.FilledAt.UtcDateTime) is var date && date >= period.From && date <= period.To)
            .GroupBy(fill => (Order: fill.OrderId == Guid.Empty ? fill.FillId : fill.OrderId,
                Symbol: fill.Symbol.Trim().ToUpperInvariant(), Buy: fill.FilledQuantity > 0))
            .Select(group =>
            {
                var quantity = group.Sum(fill => fill.FilledQuantity);
                return new FilledOrder(group.Key.Symbol, group.Key.Buy, quantity,
                    group.Sum(fill => fill.FilledQuantity * fill.FillPrice) / quantity,
                    group.Sum(fill => fill.Commission), group.Min(fill => fill.FilledAt));
            })
            .OrderBy(order => order.At).ThenBy(order => order.Quantity).ThenBy(order => order.Price)
            .ToList();

    private static (string, bool) Key(FilledOrder order) => (order.Symbol, order.Buy);

    private static decimal SharedQuantity((FilledOrder Backtest, FilledOrder Observed) pair) =>
        Math.Min(Math.Abs(pair.Backtest.Quantity), Math.Abs(pair.Observed.Quantity));

    private static decimal PriceEffect((FilledOrder Backtest, FilledOrder Observed) pair) =>
        (pair.Observed.Price - pair.Backtest.Price) * SharedQuantity(pair) * (pair.Backtest.Buy ? 1m : -1m);

    private static double? Median(double[] sorted) => sorted.Length == 0 ? null
        : sorted.Length % 2 == 1 ? sorted[sorted.Length / 2]
        : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2d;

    private static string Describe(StrategyRunFillComparison comparison)
    {
        var text = string.Create(CultureInfo.InvariantCulture,
            $"From {comparison.From:yyyy-MM-dd} to {comparison.To:yyyy-MM-dd}, {comparison.Matched} filled orders pair with the backtest, {comparison.BacktestOnly} appear only in the backtest and {comparison.ObservedOnly} only in this run.");
        if (comparison.Matched == 0)
            return text;
        if (comparison.QuantityDifferences > 0)
            text += string.Create(CultureInfo.InvariantCulture, $" {comparison.QuantityDifferences} of the pairs filled different quantities.");
        text += $" The median pair filled {DescribeDelay(comparison.MedianDelaySeconds!.Value)}.";
        if (comparison.PriceEffectBasisPoints is { } points)
            text += points == 0m ? " Pair prices agree overall."
                : string.Create(CultureInfo.InvariantCulture, $" Pair prices were {Math.Abs(points):0.##} bp {(points > 0m ? "worse" : "better")} than the backtest.");
        return text;
    }

    private static string DescribeDelay(double seconds)
    {
        var size = Math.Abs(seconds);
        if (size < 1d)
            return "at the same time as the backtest";
        var amount = size < 120d ? $"{size:0} seconds" : size < 7200d ? $"{size / 60d:0} minutes" : $"{size / 3600d:0.#} hours";
        return string.Create(CultureInfo.InvariantCulture, $"{amount} {(seconds > 0d ? "later" : "earlier")} than the backtest");
    }

    private sealed record FilledOrder(string Symbol, bool Buy, long Quantity, decimal Price, decimal Commission, DateTimeOffset At);
}
