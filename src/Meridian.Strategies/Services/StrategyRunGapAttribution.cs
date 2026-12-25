using System.Globalization;
using Meridian.Backtesting.Sdk;
using Meridian.Contracts.SecurityMaster;
using Meridian.Execution.Services;
using Meridian.Strategies.Models;

namespace Meridian.Strategies.Services;

/// <summary>How a <see cref="StrategyRunGapAttribution"/> reads.</summary>
public static class StrategyRunGapAttributionStatus
{
    /// <summary>The runs cannot be compared fill by fill; the detail says why.</summary>
    public const string Unassessed = "unassessed";

    /// <summary>Every part of every fill's economics is retained on both sides.</summary>
    public const string Attributed = "attributed";

    /// <summary>
    /// Some charges are not retained (<see cref="StrategyRunGapAttribution.UnknownComponents"/>);
    /// those parts are left out of every figure rather than assumed.
    /// </summary>
    public const string Partial = "partial";
}

/// <summary>Which group of orders a share of the gap comes from.</summary>
public static class StrategyRunGapBuckets
{
    /// <summary>Paired orders with the same quantity, filled within the timing tolerance.</summary>
    public const string OnTime = "on-time";

    /// <summary>Paired orders with the same quantity, filled further apart than the timing tolerance.</summary>
    public const string Delayed = "delayed";

    /// <summary>Paired orders that filled different quantities.</summary>
    public const string QuantityDifference = "quantity-difference";

    /// <summary>Backtest orders this run has no counterpart for.</summary>
    public const string Missed = "missed";

    /// <summary>Orders of this run the backtest has no counterpart for.</summary>
    public const string Extra = "extra";

    public static IReadOnlyList<string> All { get; } = [OnTime, Delayed, QuantityDifference, Missed, Extra];
}

/// <summary>
/// The gap split by cause. Every figure is backtest less observed cash, so positive is a cost to the
/// observed run, and the figures add up to <see cref="StrategyRunGapAttribution.TotalGap"/>, give or
/// take rounding, because fills that moved no notional are left out of both.
/// </summary>
/// <param name="Price">Price difference on the quantity paired orders share, filled within the timing tolerance.</param>
/// <param name="Timing">The same for paired orders filled further apart than the timing tolerance.</param>
/// <param name="Slippage">
/// Difference in modelled slippage on that quantity, or null when either side keeps its slippage
/// inside its fill prices without the price before it: then <paramref name="Price"/> and
/// <paramref name="Timing"/> include it, and no booking difference is read as a gap.
/// </param>
/// <param name="CommissionAndFees">Difference in commission and fees on paired orders.</param>
/// <param name="Quantity">Cash moved by the quantity one side of a pair filled beyond the other.</param>
/// <param name="MissedFills">Cash the backtest's unpaired orders moved, which this run did not.</param>
/// <param name="ExtraFills">Cash this run's unpaired orders moved, which the backtest did not.</param>
public sealed record StrategyRunGapComponents(
    decimal Price, decimal Timing, decimal? Slippage, decimal CommissionAndFees,
    decimal Quantity, decimal MissedFills, decimal ExtraFills);

/// <summary>One group of orders' share of the gap.</summary>
/// <param name="Bucket">One of <see cref="StrategyRunGapBuckets"/>.</param>
/// <param name="Orders">Pairs, or unpaired orders, in the group.</param>
/// <param name="Components">The group's gap split by cause; they add up to <paramref name="Gap"/>.</param>
public sealed record StrategyRunGapBucket(string Bucket, int Orders, decimal Gap, StrategyRunGapComponents? Components = null);

/// <summary>One symbol's share of the gap.</summary>
public sealed record StrategyRunSymbolGap(
    string Symbol, decimal Gap, StrategyRunGapComponents Components,
    int Matched, int Missed, int Extra, int QuantityDifferences);

/// <summary>
/// The difference between what an observed run's fills and its backtest's fills moved in cash,
/// after every charge, split into price, timing, slippage, commission and fees, quantity, and missed
/// or extra fills, by symbol and by group of orders. It is read over <see cref="TradeEconomics"/>,
/// so a backtest that keeps slippage in its prices and a paper book that charges it as cash compare
/// on what each paid in total, not on how each booked it. Evidence for review: it changes no limit,
/// approval or order.
/// </summary>
/// <remarks>
/// Missed, extra and quantity figures are the cash those fills moved. Where they leave the runs
/// holding different positions (<see cref="PositionDifferences"/>), that cash is matched by
/// holdings this attribution does not mark. Symbols with a fill that moved no notional (futures
/// under variation margin) are left out of every figure and named in <see cref="ExcludedSymbols"/>,
/// so the components, the symbol rows and the buckets each add up to <see cref="TotalGap"/>, give or
/// take rounding.
/// </remarks>
/// <param name="ObservedSource">One of <see cref="TradeEconomicsSources"/>: the execution journal when it accounts for every retained fill, otherwise the run's own fills.</param>
/// <param name="BacktestNetCash">Signed cash the backtest's fills moved after charges, positive as an inflow.</param>
/// <param name="ObservedNetCash">The same for the observed run.</param>
/// <param name="TotalGap">Backtest less observed net cash; positive is a cost to the observed run.</param>
/// <param name="ObservedExplicitSlippage">Slippage this run paid as separate cash; null when any fill does not report it.</param>
/// <param name="BacktestTradedValue">Traded value of the backtest's fills over the dates both cover.</param>
/// <param name="Delayed">Paired orders filled further apart than the timing tolerance.</param>
/// <param name="UnknownComponents">Parts of the economics a source does not retain; they are left out of every figure.</param>
/// <param name="PositionDifferences">Symbols whose net quantity over the dates both cover differs between the runs.</param>
/// <param name="ExcludedSymbols">Symbols left out because a fill in them moved no notional.</param>
public sealed record StrategyRunGapAttribution(
    string Status, string Detail, string? BacktestRunId, string? ObservedSource = null,
    DateOnly? From = null, DateOnly? To = null,
    decimal? BacktestNetCash = null, decimal? ObservedNetCash = null, decimal? TotalGap = null,
    StrategyRunGapComponents? Components = null, decimal? ObservedExplicitSlippage = null,
    decimal BacktestTradedValue = 0m, int Matched = 0, int Missed = 0, int Extra = 0,
    int QuantityDifferences = 0, int Delayed = 0,
    IReadOnlyList<StrategyRunGapBucket>? Buckets = null, IReadOnlyList<StrategyRunSymbolGap>? Symbols = null,
    IReadOnlyList<string>? UnknownComponents = null,
    IReadOnlyList<string>? PositionDifferences = null, IReadOnlyList<string>? ExcludedSymbols = null)
{
    private const int MaxSymbols = 10;
    private const int MaxNamedSymbols = 5;

    /// <summary>
    /// Attributes the gap between <paramref name="observed"/> and <paramref name="backtest"/> over the
    /// dates both cover. The caller decides whether the two runs are the same strategy and parameters.
    /// </summary>
    /// <param name="journal">The observed run's journal fills; used when they account for every fill the run retained.</param>
    public static StrategyRunGapAttribution Compare(StrategyRunEntry? backtest, StrategyRunEntry observed,
        StrategyRunParityToleranceOptions? tolerance = null, JournalRunFills? journal = null)
    {
        ArgumentNullException.ThrowIfNull(observed);
        tolerance ??= new StrategyRunParityToleranceOptions();
        if (backtest is null)
            return Unassessed(null, "No backtest is available to set beside this run's fills.");
        if (!StrategyRunFillAttribution.RetainsFills(observed))
            return Unassessed(backtest.RunId, "This run did not retain its individual fills, so their economics cannot be compared.");
        if (!StrategyRunFillAttribution.RetainsFills(backtest))
            return Unassessed(backtest.RunId, "The backtest kept only a summary of its fills, so their economics cannot be compared.");
        if (StrategyRunFillAttribution.SharedPeriod(backtest, observed) is not { } period)
            return Unassessed(backtest.RunId, "The backtest does not cover the dates this run traded. Rerun it over those dates to compare fills.");

        var runFills = observed.Metrics!.Fills.Where(fill => fill.FilledQuantity != 0).Select(TradeEconomics.FromRunFill).ToArray();
        var journalFills = journal?.Fills.Where(fill => fill.Quantity != 0m).Select(TradeEconomics.FromJournalFill).ToArray();
        var useJournal = journal is { Complete: true } && journalFills!.Length > 0 && SameQuantities(journalFills, runFills);
        var observedFills = useJournal ? journalFills! : runFills;
        var source = useJournal ? TradeEconomicsSources.ExecutionJournal : TradeEconomicsSources.RunFill;
        var note = journal is null || useJournal ? ""
            : " The execution journal does not account for every fill this run retained, so the run's own fills are read and their fees and slippage are unknown.";
        // The journal vouches for the currency of USD US equity orders only; any other fill could be in another currency.
        string[] extra = useJournal && journalFills!.Any(fill => fill.Currency is null) ? ["observed currency"] : [];

        var conventions = BacktestMoneyFactors(backtest);
        var observedFactors = observedFills.GroupBy(fill => Normalize(fill.Symbol))
            .ToDictionary(group => group.Key, group => group.Select(fill => fill.Multiplier).Distinct().ToArray(), StringComparer.Ordinal);
        var backtestFills = backtest.Metrics!.Fills.Where(fill => fill.FilledQuantity != 0)
            .Select(fill => BacktestEconomics(fill, conventions, observedFactors))
            .ToArray();
        var attribution = Attribute(backtestFills, observedFills, period.From, period.To, tolerance, backtest.RunId, source, extra);
        return attribution with { Detail = attribution.Detail + note };
    }

    /// <summary>
    /// Attributes the gap between two sets of fill economics over <paramref name="from"/> to
    /// <paramref name="to"/> (UTC dates, inclusive). Slippage is split from price only when every
    /// paired order on both sides retains the price before it.
    /// </summary>
    public static StrategyRunGapAttribution CompareEconomics(IEnumerable<TradeEconomics> backtestFills,
        IEnumerable<TradeEconomics> observedFills, DateOnly from, DateOnly to,
        StrategyRunParityToleranceOptions? tolerance = null, string? backtestRunId = null, string? observedSource = null)
    {
        ArgumentNullException.ThrowIfNull(backtestFills);
        ArgumentNullException.ThrowIfNull(observedFills);
        return Attribute(backtestFills, observedFills, from, to, tolerance ?? new StrategyRunParityToleranceOptions(),
            backtestRunId, observedSource, []);
    }

    private static StrategyRunGapAttribution Attribute(IEnumerable<TradeEconomics> backtestFills,
        IEnumerable<TradeEconomics> observedFills, DateOnly from, DateOnly to,
        StrategyRunParityToleranceOptions tolerance, string? backtestRunId, string? source, IReadOnlyList<string> extraUnknown)
    {
        var period = (From: from, To: to);
        var expectedAll = Orders(backtestFills, period);
        var actualAll = Orders(observedFills, period);
        if (expectedAll.Count == 0 && actualAll.Count == 0)
            return Unassessed(backtestRunId, "Neither run filled an order on the dates both cover.") with
            {
                From = period.From,
                To = period.To,
                ObservedSource = source
            };

        // A fill that moved no notional (variation margin) has no cash to set beside a notional
        // fill, so its symbol is left out on both sides: of the components and the total alike.
        var excluded = expectedAll.Concat(actualAll).Where(order => !order.SettlesPrincipal)
            .Select(order => order.Symbol).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var expected = expectedAll.Where(order => !excluded.Contains(order.Symbol, StringComparer.Ordinal)).ToList();
        var actual = actualAll.Where(order => !excluded.Contains(order.Symbol, StringComparer.Ordinal)).ToList();

        var unknown = expectedAll.SelectMany(order => order.UnknownComponents.Select(part => $"backtest {part}"))
            .Concat(actualAll.SelectMany(order => order.UnknownComponents.Select(part => $"observed {part}")))
            .Concat(MixesCurrencies(expected) ? ["backtest currency"] : [])
            .Concat(MixesCurrencies(actual) ? ["observed currency"] : [])
            .Concat(extraUnknown)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (expected.Count == 0 && actual.Count == 0)
            return Unassessed(backtestRunId, $"Every fill on the dates both cover is in {Names(excluded)}, settled by variation margin, which moves no notional, so no cash is compared.") with
            {
                From = period.From,
                To = period.To,
                ObservedSource = source,
                UnknownComponents = unknown,
                ExcludedSymbols = excluded
            };

        var pairs = new List<(TradeEconomics Backtest, TradeEconomics Observed)>();
        var backtestOnly = new List<TradeEconomics>();
        var observedOnly = new List<TradeEconomics>();
        foreach (var key in expected.Select(Key).Union(actual.Select(Key)))
            StrategyRunFillAttribution.Pair([.. expected.Where(order => Key(order) == key)], [.. actual.Where(order => Key(order) == key)],
                static order => order.At, pairs, backtestOnly, observedOnly);

        // Slippage is split from price only when both sides retain the price before it.
        var separable = pairs.All(pair => Separable(pair.Backtest) && Separable(pair.Observed));
        var timing = TimeSpan.FromSeconds(tolerance.TimingToleranceSeconds);
        var total = new Accumulator();
        var bySymbol = new Dictionary<string, Accumulator>(StringComparer.Ordinal);
        var buckets = StrategyRunGapBuckets.All.ToDictionary(bucket => bucket, _ => new Accumulator(), StringComparer.Ordinal);
        Accumulator SymbolOf(string symbol) => bySymbol.TryGetValue(symbol, out var row) ? row : bySymbol[symbol] = new Accumulator();

        var delayed = 0;
        foreach (var (left, right) in pairs)
        {
            var sign = left.IsBuy ? 1m : -1m;
            var shared = Math.Min(left.Quantity, right.Quantity);
            var execution = sign * shared * (AllInValue(right) - AllInValue(left));
            var price = separable ? sign * shared * (right.ReferencePrice!.Value * right.Multiplier - left.ReferencePrice!.Value * left.Multiplier) : execution;
            var late = (right.At - left.At).Duration() > timing;
            var charges = Charges(right) - Charges(left);
            var quantity = sign * (right.Quantity - shared) * AllInValue(right) - sign * (left.Quantity - shared) * AllInValue(left);
            var bucket = buckets[left.Quantity != right.Quantity ? StrategyRunGapBuckets.QuantityDifference
                : late ? StrategyRunGapBuckets.Delayed : StrategyRunGapBuckets.OnTime];
            foreach (var row in new[] { total, SymbolOf(left.Symbol), bucket })
            {
                if (late)
                    row.Timing += price;
                else
                    row.Price += price;
                row.Slippage += execution - price;
                row.Charges += charges;
                row.Quantity += quantity;
                row.Matched++;
                if (left.Quantity != right.Quantity)
                    row.QuantityDifferences++;
            }
            delayed += late ? 1 : 0;
        }
        foreach (var order in backtestOnly)
        {
            var cash = KnownNetCash(order);
            foreach (var row in new[] { total, SymbolOf(order.Symbol), buckets[StrategyRunGapBuckets.Missed] })
            {
                row.Missed += cash;
                row.MissedOrders++;
            }
        }
        foreach (var order in observedOnly)
        {
            var cash = -KnownNetCash(order);
            foreach (var row in new[] { total, SymbolOf(order.Symbol), buckets[StrategyRunGapBuckets.Extra] })
            {
                row.Extra += cash;
                row.ExtraOrders++;
            }
        }

        var backtestCash = expected.Sum(KnownNetCash);
        var observedCash = actual.Sum(KnownNetCash);
        var gap = decimal.Round(backtestCash - observedCash, 2);
        var explicitSlippage = actual.Count > 0 && actual.All(order => order.ExplicitSlippage.HasValue)
            ? decimal.Round(actual.Sum(order => order.ExplicitSlippage!.Value), 2) : (decimal?)null;
        var result = new StrategyRunGapAttribution(
            unknown.Length == 0 ? StrategyRunGapAttributionStatus.Attributed : StrategyRunGapAttributionStatus.Partial,
            string.Empty, backtestRunId, source, period.From, period.To,
            decimal.Round(backtestCash, 2), decimal.Round(observedCash, 2), gap,
            total.ToComponents(separable), explicitSlippage,
            decimal.Round(expected.Sum(order => order.Principal), 2),
            pairs.Count, backtestOnly.Count, observedOnly.Count, total.QuantityDifferences, delayed,
            [.. StrategyRunGapBuckets.All.Select(name => new StrategyRunGapBucket(name, buckets[name].Orders,
                decimal.Round(buckets[name].Total, 2), buckets[name].ToComponents(separable)))],
            [.. bySymbol.Select(pair => new StrategyRunSymbolGap(pair.Key, decimal.Round(pair.Value.Total, 2), pair.Value.ToComponents(separable),
                    pair.Value.Matched, pair.Value.MissedOrders, pair.Value.ExtraOrders, pair.Value.QuantityDifferences))
                .OrderByDescending(row => Math.Abs(row.Gap)).ThenBy(row => row.Symbol, StringComparer.Ordinal).Take(MaxSymbols)],
            unknown, PositionDifferencesOf(expected, actual), excluded);
        return result with { Detail = Describe(result, separable, tolerance.TimingToleranceSeconds) };
    }

    // The backtest books quantity x price, divided by 100 for face value, and refuses any other lot
    // multiplier, so its money factor is 1 or 0.01. The run's retained lot conventions say which;
    // a run without them booked symbol-only fills at 1. Null marks a symbol the conventions disagree on.
    private static Dictionary<string, decimal?>? BacktestMoneyFactors(StrategyRunEntry backtest) =>
        backtest.Metrics?.EngineMetadata?.InputCoverage?.SecurityInputs?
            .GroupBy(row => Normalize(row.Symbol))
            .ToDictionary(group => group.Key, group => group.Select(row => row.LotUnit == SecurityLotUnitKind.FaceValue).Distinct().ToArray() switch
            {
                [true] => TradeEconomics.FaceValueFactor,
                [false] => 1m,
                _ => (decimal?)null
            }, StringComparer.Ordinal);

    // The backtest's own factor is used, never the observed run's. It is known when the backtest's
    // conventions state it and the observed run booked the symbol at the same factor, or, without
    // conventions, when the observed run's fills of the symbol corroborate the 1 it would have used.
    private static TradeEconomics BacktestEconomics(FillEvent fill, Dictionary<string, decimal?>? conventions,
        Dictionary<string, decimal[]> observedFactors)
    {
        var symbol = Normalize(fill.Symbol);
        decimal? stated = null;
        var ambiguous = false;
        if (conventions is not null && conventions.TryGetValue(symbol, out var convention))
        {
            stated = convention;
            ambiguous = convention is null;
        }
        var factor = stated ?? 1m;
        var known = !ambiguous && (observedFactors.TryGetValue(symbol, out var seen)
            ? seen.All(value => value == factor)
            : stated.HasValue);
        return TradeEconomics.FromBacktestFill(fill, factor) with { MultiplierKnown = known };
    }

    private static bool MixesCurrencies(IEnumerable<TradeEconomics> orders) =>
        orders.Select(order => order.Currency).Distinct().Skip(1).Any();

    private static string[] PositionDifferencesOf(IEnumerable<TradeEconomics> expected, IEnumerable<TradeEconomics> actual)
    {
        var positions = new Dictionary<string, (decimal Backtest, decimal Observed)>(StringComparer.Ordinal);
        foreach (var order in expected)
            positions[order.Symbol] = (positions.GetValueOrDefault(order.Symbol).Backtest + Signed(order), positions.GetValueOrDefault(order.Symbol).Observed);
        foreach (var order in actual)
            positions[order.Symbol] = (positions.GetValueOrDefault(order.Symbol).Backtest, positions.GetValueOrDefault(order.Symbol).Observed + Signed(order));
        return [.. positions.Where(pair => pair.Value.Backtest != pair.Value.Observed).Select(pair => pair.Key).Order(StringComparer.Ordinal)];
    }

    private static decimal Signed(TradeEconomics order) => order.IsBuy ? order.Quantity : -order.Quantity;

    private static string Names(IReadOnlyList<string> symbols) =>
        symbols.Count <= MaxNamedSymbols
            ? string.Join(", ", symbols)
            : string.Create(CultureInfo.InvariantCulture, $"{string.Join(", ", symbols.Take(MaxNamedSymbols))} and {symbols.Count - MaxNamedSymbols} more");

    private static StrategyRunGapAttribution Unassessed(string? backtestRunId, string detail) =>
        new(StrategyRunGapAttributionStatus.Unassessed, detail, backtestRunId);

    private static string Normalize(string symbol) => symbol.Trim().ToUpperInvariant();

    private static (string, bool) Key(TradeEconomics order) => (order.Symbol, order.IsBuy);

    // The journal is read only when it holds the same quantity per symbol and side as the run's own
    // fills; anything else would turn a scope or retention difference into missed or extra fills.
    private static bool SameQuantities(IEnumerable<TradeEconomics> journal, IEnumerable<TradeEconomics> run)
    {
        static Dictionary<(string, bool), decimal> Totals(IEnumerable<TradeEconomics> fills) => fills
            .GroupBy(fill => (Normalize(fill.Symbol), fill.IsBuy)).ToDictionary(group => group.Key, group => group.Sum(fill => fill.Quantity));
        var left = Totals(journal);
        var right = Totals(run);
        return left.Count == right.Count && left.All(pair => right.TryGetValue(pair.Key, out var quantity) && quantity == pair.Value);
    }

    private static List<TradeEconomics> Orders(IEnumerable<TradeEconomics> fills, (DateOnly From, DateOnly To) period) =>
        fills.Where(fill => DateOnly.FromDateTime(fill.At.UtcDateTime) is var date && date >= period.From && date <= period.To)
            .Select(fill => fill with { Symbol = Normalize(fill.Symbol) })
            .GroupBy(fill => (Order: fill.OrderKey ?? Guid.NewGuid().ToString("N"), fill.Symbol, fill.IsBuy))
            .Select(group => TradeEconomics.Combine([.. group]))
            .OrderBy(order => order.At).ThenBy(order => order.Quantity).ThenBy(order => order.FillPrice)
            .ToList();

    private static bool Separable(TradeEconomics order) => order.ReferencePrice.HasValue && order.SlippageCost.HasValue;

    // Money per unit after slippage charged as cash and any accrued interest that changed hands:
    // what one unit cost a buyer or paid a seller. Accrued interest is paid by the buyer and received
    // by the seller, so it adds on both sides.
    private static decimal AllInValue(TradeEconomics order) =>
        order.Multiplier * order.FillPrice
        + ((order.IsBuy ? 1m : -1m) * (order.ExplicitSlippage ?? 0m) + (order.AccruedInterest ?? 0m)) / order.Quantity;

    private static decimal Charges(TradeEconomics order) => (order.Commission ?? 0m) + (order.Fees ?? 0m);

    // Unknown parts are left out and listed in UnknownComponents, never assumed.
    private static decimal KnownNetCash(TradeEconomics order) =>
        !order.SettlesPrincipal ? 0m : -(order.IsBuy ? 1m : -1m) * order.Quantity * AllInValue(order) - Charges(order);

    private static string Describe(StrategyRunGapAttribution gap, bool separable, int timingSeconds)
    {
        var amount = gap.TotalGap!.Value;
        var text = string.Create(CultureInfo.InvariantCulture,
            $"From {gap.From:yyyy-MM-dd} to {gap.To:yyyy-MM-dd}, this run's fills net of every charge come to {Math.Abs(amount):0.00} {(amount > 0m ? "less" : amount < 0m ? "more" : "the same")} {(amount == 0m ? "as" : "than")} the backtest's: {gap.Matched} orders pair, {gap.Missed} appear only in the backtest and {gap.Extra} only in this run.");
        if (gap.Delayed > 0)
            text += string.Create(CultureInfo.InvariantCulture,
                $" {gap.Delayed} pairs filled more than {timingSeconds} seconds apart; their price difference is read as timing.");
        if (!separable && gap.Matched > 0)
            text += " The backtest keeps its modelled slippage in its fill prices, so slippage is compared inside price.";
        if (gap.ExcludedSymbols is { Count: > 0 } excluded)
            text += $" Left out: {Names(excluded)}, settled by variation margin, which moves no notional.";
        if (gap.PositionDifferences is { Count: > 0 } held)
            text += $" The runs end these dates holding different quantities of {Names(held)}; the cash those fills moved is matched by holdings this attribution does not mark.";
        if (gap.UnknownComponents is { Count: > 0 } unknown)
            text += $" Not retained, so left out: {string.Join(", ", unknown)}.";
        return text;
    }

    private sealed class Accumulator
    {
        public decimal Price, Timing, Slippage, Charges, Quantity, Missed, Extra;
        public int Matched, MissedOrders, ExtraOrders, QuantityDifferences;

        public int Orders => Matched + MissedOrders + ExtraOrders;

        public decimal Total => Price + Timing + Slippage + Charges + Quantity + Missed + Extra;

        public StrategyRunGapComponents ToComponents(bool separable) => new(
            decimal.Round(Price, 2), decimal.Round(Timing, 2), separable ? decimal.Round(Slippage, 2) : null,
            decimal.Round(Charges, 2), decimal.Round(Quantity, 2), decimal.Round(Missed, 2), decimal.Round(Extra, 2));
    }
}
