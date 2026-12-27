using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk.Strategies.Composed;

namespace Meridian.Backtesting.StrategyBuilder;

// The source comparison: one backtest repeated on each stored source's bars alone.
public sealed partial class StrategyBuilderResearchService
{
    /// <summary>Most sources one comparison may run.</summary>
    public const int MaxComparedSources = 6;

    /// <summary>Most one-sided trades listed per pair of sources; the counts still cover them all.</summary>
    public const int MaxListedEntryDifferences = 200;

    /// <summary>Most closing values one source's run returns for the equity overlay.</summary>
    public const int MaxProviderEquityPoints = 2_000;

    /// <summary>
    /// Runs the backtest once on every stored bar to learn which sources the instruments' bars
    /// came from, then once per source on that source's bars alone, and sets each pair of runs
    /// against each other: where the closes differ, which trades only one run made, and whether
    /// the result changes sign.
    /// </summary>
    public async Task<StrategyBuilderProviderSensitivityResponse> ProviderSensitivityAsync(
        StrategyBuilderProviderSensitivityRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var tolerance = request.PriceToleranceBasisPoints;
        var (validation, error) = await CheckAsync(request.Backtest, StrategyBuilderObjective.RuleContribution, ct).ConfigureAwait(false);
        if (error is not null)
            return new StrategyBuilderProviderSensitivityResponse(validation, tolerance, Error: error);
        if (tolerance is < 0m or > 10_000m)
            return new StrategyBuilderProviderSensitivityResponse(validation, tolerance, Error: "The price tolerance must be between 0 and 10000 basis points.");
        if (request.Sources is not null && (request.Sources.Count == 0 || request.Sources.Any(string.IsNullOrWhiteSpace)))
            return new StrategyBuilderProviderSensitivityResponse(validation, tolerance, Error: "Name at least one source to compare, or leave the list out to compare every stored source.");

        var (frozen, storedDividends) = await backtests.FreezeStoredDividendsAsync(request.Backtest! with { BenchmarkSymbol = null }, ct).ConfigureAwait(false);
        // The comparison reports no benchmark figure, so none is measured on any source's run.
        var backtest = frozen with { BarSources = null, IncludeDailySeries = true, RegimeSeries = null };

        // The unrestricted run is what an ordinary backtest returns, and its source mix is the
        // only record of which sources the stored bars came from.
        var studyInputs = StrategyBuilderBacktestService.ShareStoredBars(backtest);
        var asStored = await backtests.RunAsync(backtest, studyInputs, ct).ConfigureAwait(false);
        if (asStored.Summary is null)
            return new StrategyBuilderProviderSensitivityResponse(validation, tolerance, Error: Failure(asStored));

        var stored = asStored.DataSources ?? [];
        var symbols = backtest.Definition!.Instruments
            .Where(instrument => !string.IsNullOrWhiteSpace(instrument.Symbol))
            .Select(instrument => instrument.Symbol.Trim().ToUpperInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var found = stored.Select(row => row.Source).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var wanted = request.Sources?.Select(BacktestInputEvidence.SourceLabel).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var warnings = new List<string>();
        if (wanted is not null)
        {
            var absent = wanted.Except(found, StringComparer.Ordinal).ToArray();
            if (absent.Length > 0)
            {
                return new StrategyBuilderProviderSensitivityResponse(validation, tolerance, asStored.Summary,
                    Error: $"No stored bars of this definition's instruments came from {string.Join(", ", absent)}. Stored sources: {(found.Length > 0 ? string.Join(", ", found) : "none recorded")}.",
                    StoredSources: found);
            }
        }

        var sources = wanted ?? found;
        if (sources.Length > MaxComparedSources)
        {
            return new StrategyBuilderProviderSensitivityResponse(validation, tolerance, asStored.Summary,
                Error: $"The stored bars came from {sources.Length} sources ({string.Join(", ", sources)}). Name at most {MaxComparedSources} of them to compare.",
                StoredSources: found);
        }

        var runs = new StrategyBuilderProviderRun[sources.Length];
        var responses = new StrategyBuilderBacktestResponse?[sources.Length];
        var runWarnings = new IReadOnlyList<string>?[sources.Length];
        // Each sealed replay verifies all partitions before JsonlReplayer takes an exclusive
        // read lease. A sibling replay could otherwise make an intact partition look unreadable.
        var concurrency = string.IsNullOrWhiteSpace(backtest.WorkingSetId) ? Concurrency : 1;
        await Parallel.ForEachAsync(
            Enumerable.Range(0, sources.Length),
            new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = ct },
            async (index, token) =>
            {
                var source = sources[index];
                var coverage = stored.Where(row => string.Equals(row.Source, source, StringComparison.Ordinal)).ToArray();
                var missing = symbols
                    .Where(symbol => !coverage.Any(row => string.Equals(row.Symbol, symbol, StringComparison.OrdinalIgnoreCase) && row.Bars > 0))
                    .ToArray();
                if (missing.Length > 0)
                {
                    runs[index] = new StrategyBuilderProviderRun(source, StrategyBuilderProviderRunStatus.IncompleteCoverage, coverage, missing);
                    return;
                }

                var response = await backtests.RunAsync(backtest with { BarSources = [source] }, studyInputs, token).ConfigureAwait(false);
                if (response.Summary is null)
                {
                    runs[index] = new StrategyBuilderProviderRun(
                        source, StrategyBuilderProviderRunStatus.Failed, coverage, missing, Error: Failure(response));
                    return;
                }

                responses[index] = response;
                runWarnings[index] = response.Warnings ?? [];
                var trades = response.Trades ?? [];
                var equity = DailyEquity(response.Equity);
                runs[index] = new StrategyBuilderProviderRun(
                    source, StrategyBuilderProviderRunStatus.Ran, coverage, missing, response.Summary,
                    response.Attribution?.RuleContribution, trades.Count,
                    trades.Count(trade => trade.Status == ComposedTradeStatus.Closed))
                {
                    Equity = SampleEvenly(equity, MaxProviderEquityPoints),
                    EquityDays = equity.Count
                };
            }).ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();
        var dataset = asStored.WorkingSet?.DatasetIdentity;
        if ((!string.IsNullOrWhiteSpace(backtest.WorkingSetId) && string.IsNullOrWhiteSpace(dataset))
            || responses.Any(run => run is not null && !string.Equals(run.WorkingSet?.DatasetIdentity, dataset, StringComparison.Ordinal)))
            return new(validation, tolerance, Error: "The source runs did not verify the same sealed dataset. Repeat the study on one working set.");

        var comparisons = new List<StrategyBuilderProviderComparison>();
        for (var first = 0; first < sources.Length; first++)
        {
            for (var second = first + 1; second < sources.Length; second++)
            {
                if (responses[first] is { } a && responses[second] is { } b)
                    comparisons.Add(Compare(sources[first], a, sources[second], b, backtest.Definition!, tolerance, ct));
            }
        }

        var ran = runs.Count(run => run.Status == StrategyBuilderProviderRunStatus.Ran);
        if (found.Length == 0)
            warnings.Add("The stored bars carry no record of their source, so there is nothing to compare.");
        else if (sources.Length == 1)
            warnings.Add(found.Length == 1
                ? $"Every stored bar of these instruments came from {sources[0]}. With one source there is nothing to compare; this says nothing about whether another source would agree."
                : $"Only {sources[0]} was named, of {found.Length} stored sources ({string.Join(", ", found)}), so there is nothing to compare.");
        else if (ran < 2)
            warnings.Add("Fewer than two source runs completed. Check the status of each run before comparing results.");

        foreach (var run in runs.Where(run => run.Status == StrategyBuilderProviderRunStatus.IncompleteCoverage))
            warnings.Add($"{run.Source} holds no bars for {string.Join(", ", run.MissingSymbols)} in this window, so it was not run. Bars from another source were not substituted.");
        foreach (var comparison in comparisons)
        {
            // Two sources that cover different days are being run over different histories; that
            // is a difference of window, and must not be read as a dispute over prices.
            foreach (var price in comparison.Prices.Where(price =>
                (price.OnlyInFirst + price.OnlyInSecond) * 10 > price.SharedDays + price.OnlyInFirst + price.OnlyInSecond))
            {
                warnings.Add(
                    $"{comparison.First} and {comparison.Second} cover different days for {price.Symbol}: {price.SharedDays} in both, {price.OnlyInFirst} only in {comparison.First}, {price.OnlyInSecond} only in {comparison.Second}. " +
                    "Their runs are over different histories, so a difference in result here is mostly a difference in what each source holds.");
            }
        }

        var signPairs = comparisons.Where(comparison => comparison.NetPnlSignDiffers).ToArray();
        if (signPairs.Any(comparison => comparison.Prices.Any(price => price.DisputedDays > 0)))
            warnings.Add("The run makes money on one source and loses it on another. Settle which source is right for the disputed days before drawing a conclusion from either.");
        else if (signPairs.Length > 0)
            warnings.Add("The run makes money on one source and loses it on another, although no close the two share is disputed. Check one-sided dates, differences within tolerance and each day's open, high, low and volume.");
        else if (comparisons.Any(comparison => comparison.RuleContributionSignDiffers == true))
            warnings.Add("The trade rules add value on one source and cost it on another, so whether the rules have an edge depends on the source.");
        if (comparisons.Count > 0)
        {
            warnings.Add("Only daily closes are compared between sources. Sources can also differ in a day's open, high, low and volume, which change fills and the volume cap without showing up as a disputed close.");
            warnings.Add("Agreement between two sources does not make either right: both can carry the same error.");
        }

        warnings.AddRange(BacktestWarningsAboutSources(asStored));
        // What one source's run warned of and the unrestricted run did not: its own data findings,
        // a repeated session inside that source, or a baseline that could not be run.
        var common = (asStored.Warnings ?? []).ToHashSet(StringComparer.Ordinal);
        for (var index = 0; index < sources.Length; index++)
        {
            warnings.AddRange((runWarnings[index] ?? [])
                .Where(warning => !common.Contains(warning) && !warning.StartsWith("Only bars stored from", StringComparison.Ordinal))
                .Select(warning => $"{sources[index]}: {warning}"));
        }

        AddRunWarnings(warnings, [], storedDividends);
        return new StrategyBuilderProviderSensitivityResponse(validation, tolerance, asStored.Summary, runs, comparisons, warnings, StoredSources: found)
        { DatasetIdentity = dataset };
    }

    private static IEnumerable<string> BacktestWarningsAboutSources(StrategyBuilderBacktestResponse asStored) =>
        (asStored.Warnings ?? []).Where(warning =>
            warning.Contains("sessions were replayed more than once", StringComparison.Ordinal)
            || warning.Contains("bars came from", StringComparison.Ordinal))
            .Select(warning => $"As stored: {warning}");

    // The retained example must satisfy exactly the same unrounded test as the study.
    internal static decimal CloseDifferenceBasisPoints(decimal leftClose, decimal rightClose)
    {
        var average = (leftClose + rightClose) / 2m;
        return average == 0m ? 0m : Math.Abs(leftClose - rightClose) / Math.Abs(average) * 10_000m;
    }

    /// <summary>Sets two finished runs of the same request against each other.</summary>
    internal static StrategyBuilderProviderComparison Compare(
        string first,
        StrategyBuilderBacktestResponse a,
        string second,
        StrategyBuilderBacktestResponse b,
        StrategyDefinition definition,
        decimal toleranceBasisPoints,
        CancellationToken ct = default)
    {
        var prices = new List<StrategyBuilderProviderPriceDifference>();
        var disputed = new HashSet<DateOnly>();
        var oneSided = new HashSet<DateOnly>();
        // Pick a single example across the entire pair. Definition order breaks same-day ties.
        StrategyBuilderProviderCloseObservation? firstDispute = null, firstMissing = null;
        var closesByInstrument = new List<(string Alias, string Symbol, Dictionary<DateOnly, decimal> Left, Dictionary<DateOnly, decimal> Right)>();
        foreach (var instrument in definition.Instruments.Where(instrument => !string.IsNullOrWhiteSpace(instrument.Alias)))
        {
            ct.ThrowIfCancellationRequested();
            var symbol = instrument.Symbol.Trim().ToUpperInvariant();
            var left = Closes(a.Daily, instrument.Alias);
            var right = Closes(b.Daily, instrument.Alias);
            closesByInstrument.Add((instrument.Alias, instrument.Symbol.Trim().ToUpperInvariant(), left, right));
            int shared = 0, differing = 0;
            decimal? widest = null;
            DateOnly? widestDate = null;
            foreach (var (date, leftClose) in left)
            {
                ct.ThrowIfCancellationRequested();
                if (!right.TryGetValue(date, out var rightClose))
                {
                    oneSided.Add(date);
                    if (firstMissing is null || date < firstMissing.Date)
                        firstMissing = new(date, instrument.Alias, symbol, leftClose, null);
                    continue;
                }

                shared++;
                var difference = CloseDifferenceBasisPoints(leftClose, rightClose);
                if (difference > toleranceBasisPoints)
                {
                    differing++;
                    disputed.Add(date);
                    if (firstDispute is null || date < firstDispute.Date)
                        firstDispute = new(date, instrument.Alias, symbol, leftClose, rightClose);
                }

                if (widest is null || difference > widest)
                    (widest, widestDate) = (difference, date);
            }

            var onlyRight = 0;
            foreach (var (date, rightClose) in right)
            {
                ct.ThrowIfCancellationRequested();
                if (left.ContainsKey(date))
                    continue;

                onlyRight++;
                oneSided.Add(date);
                if (firstMissing is null || date < firstMissing.Date)
                    firstMissing = new(date, instrument.Alias, symbol, null, rightClose);
            }

            prices.Add(new StrategyBuilderProviderPriceDifference(
                instrument.Alias,
                symbol,
                shared,
                differing,
                left.Count - shared,
                onlyRight,
                widest is { } value ? Math.Round(value, 2) : null,
                widestDate,
                widestDate is { } day ? left[day] : null,
                widestDate is { } sameDay ? right[sameDay] : null));
        }

        // A trade is identified by the rule that opened it and the day it decided to: a rule holds
        // one trade at a time, so the pair is unique within a run.
        var leftTrades = ByEntry(a.Trades);
        var rightTrades = ByEntry(b.Trades);
        var differences = new List<StrategyBuilderProviderEntryDifference>();
        void OneSided(Dictionary<(string Rule, DateOnly EntryDate), ComposedTrade> mine,
            Dictionary<(string Rule, DateOnly EntryDate), ComposedTrade> theirs, string source)
        {
            foreach (var (key, trade) in mine)
            {
                ct.ThrowIfCancellationRequested();
                if (theirs.ContainsKey(key))
                    continue;
                var cause = disputed.Contains(key.EntryDate) ? StrategyBuilderProviderDifferenceCause.PriceDisputedThatDay
                    : oneSided.Contains(key.EntryDate) ? StrategyBuilderProviderDifferenceCause.BarMissingThatDay
                    : StrategyBuilderProviderDifferenceCause.EarlierDifference;
                differences.Add(new StrategyBuilderProviderEntryDifference(key.Rule, key.EntryDate, source, cause, trade.RelativePnl));
            }
        }

        OneSided(leftTrades, rightTrades, first);
        OneSided(rightTrades, leftTrades, second);
        var onlyFirst = differences.Count(difference => difference.TakenBy == first);
        var onlySecond = differences.Count - onlyFirst;
        var sharedEntries = leftTrades.Count - onlyFirst;
        var listedEntries = differences
            .OrderBy(difference => difference.EntryDate)
            .ThenBy(difference => difference.Rule, StringComparer.Ordinal)
            .ThenBy(difference => difference.TakenBy, StringComparer.Ordinal)
            .Take(MaxListedEntryDifferences)
            .Select(difference => difference with { Closes = DayCloses(difference.EntryDate, closesByInstrument, toleranceBasisPoints) })
            .ToArray();
        var exitDifferences = 0;
        StrategyBuilderProviderExitObservation? firstExit = null;
        foreach (var (key, trade) in leftTrades)
        {
            ct.ThrowIfCancellationRequested();
            if (!rightTrades.TryGetValue(key, out var other)
                || (trade.ExitDate == other.ExitDate && string.Equals(trade.ExitReason, other.ExitReason, StringComparison.Ordinal)))
                continue;

            exitDifferences++;
            var observation = new StrategyBuilderProviderExitObservation(key.Rule, key.EntryDate,
                trade.ExitDate, trade.ExitReason, other.ExitDate, other.ExitReason);
            if (observation.Date is { } date && (firstExit is null || date < firstExit.Date))
                firstExit = observation;
        }

        var (summaryA, summaryB) = (a.Summary!, b.Summary!);
        var netDifference = summaryB.NetPnl - summaryA.NetPnl;
        var agreement = differences.Count > 0 || exitDifferences > 0 ? StrategyBuilderProviderAgreement.DifferentTrades
            : Math.Abs(netDifference) >= 0.01m ? StrategyBuilderProviderAgreement.SameTradesDifferentResult
            : StrategyBuilderProviderAgreement.Identical;
        bool? contributionSign = a.Attribution is { } left0 && b.Attribution is { } right0
            ? OppositeSigns(left0.RuleContribution, right0.RuleContribution)
            : null;

        return new StrategyBuilderProviderComparison(
            first,
            second,
            agreement,
            sharedEntries,
            onlyFirst,
            onlySecond,
            exitDifferences,
            netDifference,
            summaryB.TotalReturn - summaryA.TotalReturn,
            OppositeSigns(summaryA.NetPnl, summaryB.NetPnl),
            contributionSign,
            prices,
            listedEntries)
        {
            Impact = StrategyBuilderProviderImpact.Measure(a, b, ct) with
            {
                FirstDisputedClose = firstDispute,
                FirstOneSidedClose = firstMissing,
                FirstOneSidedEntry = listedEntries.FirstOrDefault() is { } entry
                    ? new(entry.EntryDate, entry.Rule, entry.TakenBy) : null,
                FirstDifferentExit = firstExit
            }
        };
    }

    /// <summary>Each instrument's close in both sources on one day, as the comparison read them.</summary>
    private static IReadOnlyList<StrategyBuilderProviderDayClose> DayCloses(
        DateOnly date,
        IReadOnlyList<(string Alias, string Symbol, Dictionary<DateOnly, decimal> Left, Dictionary<DateOnly, decimal> Right)> instruments,
        decimal toleranceBasisPoints) =>
    [
        .. instruments.Select(instrument =>
        {
            decimal? first = instrument.Left.TryGetValue(date, out var left) ? left : null;
            decimal? second = instrument.Right.TryGetValue(date, out var right) ? right : null;
            decimal? difference = first is { } x && second is { } y ? CloseDifferenceBasisPoints(x, y) : null;
            return new StrategyBuilderProviderDayClose(
                instrument.Alias,
                instrument.Symbol,
                first,
                second,
                difference is { } value ? Math.Round(value, 2) : null,
                difference > toleranceBasisPoints);
        })
    ];

    /// <summary>One closing value per day (the day's last), in date order.</summary>
    private static List<StrategyBuilderProviderEquityPoint> DailyEquity(IReadOnlyList<StrategyBuilderEquityPoint>? equity)
    {
        var byDay = new SortedDictionary<DateOnly, decimal>();
        foreach (var point in equity ?? [])
            byDay[point.Date] = point.Equity;
        return [.. byDay.Select(pair => new StrategyBuilderProviderEquityPoint(pair.Key, pair.Value))];
    }

    /// <summary>
    /// At most <paramref name="max"/> points spread evenly over <paramref name="points"/>, always
    /// keeping the first and last; the list itself when it is no longer than that.
    /// </summary>
    internal static IReadOnlyList<T> SampleEvenly<T>(IReadOnlyList<T> points, int max)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(max, 2);
        if (points.Count <= max)
            return points;

        var sampled = new T[max];
        var last = points.Count - 1;
        for (var i = 0; i < max; i++)
            sampled[i] = points[(int)((long)i * last / (max - 1))];
        return sampled;
    }

    private static Dictionary<(string Rule, DateOnly EntryDate), ComposedTrade> ByEntry(IReadOnlyList<ComposedTrade>? trades) =>
        (trades ?? [])
            .GroupBy(trade => (trade.Rule, trade.EntryDate))
            .ToDictionary(group => group.Key, group => group.First());

    // Zero is neither a gain nor a loss, so a flat run never differs in sign from another.
    private static bool OppositeSigns(decimal first, decimal second) =>
        (first > 0m && second < 0m) || (first < 0m && second > 0m);

    private static Dictionary<DateOnly, decimal> Closes(StrategyBuilderDailySeries? daily, string alias)
    {
        var closes = new Dictionary<DateOnly, decimal>();
        if (daily is null || !daily.Closes.TryGetValue(alias, out var column))
            return closes;
        for (var index = 0; index < daily.Dates.Count && index < column.Count; index++)
        {
            if (column[index] is { } close)
                closes[daily.Dates[index]] = close;
        }

        return closes;
    }
}
