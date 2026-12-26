using Meridian.Backtesting.Sdk.Strategies.Composed;

namespace Meridian.Backtesting.StrategyBuilder;

// The placebo study: did one run's entry dates beat entering the same instruments on random dates?
public sealed partial class StrategyBuilderResearchService
{
    private static readonly string[] PlaceboMethod =
    [
        "Each closed trade keeps its instruments, sides, leg weights and holding length. Only its entry date is moved, to a session chosen at random from those that leave room for the holding length.",
        "A rule decides on one session's close and the run fills on the next session. A trade's return is therefore measured from the close of the session after the entry decision to the close of the session after the exit decision: the first closes at which the position could have been held and given up. The move between the decision and that first close could not have been captured and is left out. The actual trades and the random ones are both priced this way, before costs, so the two are comparable. The fills the run actually got, after slippage and commission, are shown for reference only.",
        "Each leg is weighted by its entry notional over the larger of the trade's bought and sold notional, the same base the run uses for a trade's return, so a trade that buys one instrument and sells another for the same amount counts both legs in full. Bought legs gain when the price rises and sold legs when it falls.",
        "The sessions are the days on which every traded instrument has a close. A random entry may fall on any of them.",
        "Capital limits, overlapping positions and costs are ignored, and the trades are treated as independent although they may overlap in time. Trades that overlap or cluster make the spread of random draws look narrower than it is.",
        "Whatever the instruments earned by drifting shows up in the random-timing mean as well. The timing contribution is the actual mean less that mean: what is left after drift.",
        "The p-value is one-sided: the share of draws that did at least as well as the actual dates, with one added to both counts so it is never zero. Percentiles and the median are taken by nearest rank from the sorted draws; nothing is interpolated.",
        "A low p-value is evidence about the timing of these past trades in this sample. It is not a forecast, and it is not corrected for the number of rule variants tried before this one: read the sweep's selection evidence for that.",
        "This is a research diagnostic. It records nothing and gives no authority to trade."
    ];

    /// <summary>
    /// Runs the backtest once and compares its closed trades' entry dates with random ones.
    /// </summary>
    public async Task<StrategyBuilderPlaceboResponse> PlaceboAsync(StrategyBuilderPlaceboRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Backtest?.Definition is null)
            return new StrategyBuilderPlaceboResponse(new StrategyBuilderValidation(false, []), Error: "A backtest request with a strategy definition is required.");
        if (PlaceboStatistics.CheckDraws(request.Draws) is { } drawsError)
            return new StrategyBuilderPlaceboResponse(new StrategyBuilderValidation(false, []), Error: drawsError);
        // The placebo reports no benchmark figure, so its run measures none.
        var (backtest, benchmarkError) = StrategyBuilderBacktestService.ForStudy(request.Backtest);
        if (benchmarkError is not null)
            return new StrategyBuilderPlaceboResponse(new StrategyBuilderValidation(false, []), Error: benchmarkError);

        var run = await backtests.RunAsync(backtest! with { IncludeDailySeries = true }, ct).ConfigureAwait(false);
        if (run.Summary is null)
            return new StrategyBuilderPlaceboResponse(run.Validation, Error: DescribeFailure(run));
        if (StrategyBuilderEconomicEvidence.QualificationGap(request.Backtest.Definition, run.EconomicInputs) is { } gap)
            return new StrategyBuilderPlaceboResponse(run.Validation, Error: gap);

        var closed = (run.Trades ?? []).Where(trade => trade.Status == ComposedTradeStatus.Closed).ToArray();
        if (closed.Length < PlaceboStatistics.MinTrades)
        {
            return new StrategyBuilderPlaceboResponse(run.Validation, Error:
                $"A placebo comparison needs at least {PlaceboStatistics.MinTrades} closed trades; this run closed {closed.Length}.");
        }

        if (run.Daily is not { Dates.Count: > 0 } daily)
            return new StrategyBuilderPlaceboResponse(run.Validation, Error: "The run produced no daily closes to price the trades from.");

        // A session counts only when every traded instrument closed on it, so a holding length
        // means the same number of sessions wherever the trade is moved to.
        var instruments = closed
            .SelectMany(trade => trade.Legs.Select(leg => leg.Instrument))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(daily.Closes.ContainsKey)
            .ToArray();
        var axis = Enumerable.Range(0, daily.Dates.Count)
            .Where(day => instruments.All(instrument => daily.Closes[instrument][day] is > 0m))
            .ToArray();
        var sessionOf = new Dictionary<DateOnly, int>(axis.Length);
        for (var session = 0; session < axis.Length; session++)
            sessionOf[daily.Dates[axis[session]]] = session;
        var closes = instruments.ToDictionary(
            instrument => instrument,
            instrument => axis.Select(day => (double)daily.Closes[instrument][day]!.Value).ToArray(),
            StringComparer.OrdinalIgnoreCase);

        var included = new List<(ComposedTrade Source, PlaceboTrade Trade)>(closed.Length);
        var (offAxis, pastEnd, tooShort, noNotional) = (0, 0, 0, 0);
        foreach (var trade in closed)
        {
            ct.ThrowIfCancellationRequested();
            // The base the run itself divides a trade's result by (ComposedTrade.Notional).
            var notional = Math.Max(
                trade.Legs.Where(leg => leg.Side == TradeLegSide.Buy).Sum(leg => Math.Abs(leg.EntryNotional)),
                trade.Legs.Where(leg => leg.Side != TradeLegSide.Buy).Sum(leg => Math.Abs(leg.EntryNotional)));
            if (trade.ExitDate is not { } exitDate
                || !sessionOf.TryGetValue(trade.EntryDate, out var entryDecision)
                || !sessionOf.TryGetValue(exitDate, out var exitDecision)
                || trade.Legs.Any(leg => !closes.ContainsKey(leg.Instrument)))
            {
                offAxis++;
                continue;
            }

            // Decided on one close, held from the next: price from the session after each decision.
            var (entry, exit) = (entryDecision + 1, exitDecision + 1);
            if (exit > axis.Length - 1)
            {
                pastEnd++;
            }
            else if (exit - entry < 1)
            {
                tooShort++;
            }
            else if (notional <= 0m)
            {
                noNotional++;
            }
            else
            {
                included.Add((trade, new PlaceboTrade(
                    entry,
                    exit - entry,
                    [
                        .. trade.Legs
                            .Where(leg => leg.EntryNotional != 0m)
                            .Select(leg => new PlaceboLeg(
                                leg.Instrument,
                                (double)(Math.Abs(leg.EntryNotional) / notional),
                                leg.Side == TradeLegSide.Buy ? 1 : -1))
                    ])));
            }
        }

        var excluded = offAxis + pastEnd + tooShort + noNotional;
        string[] exclusions =
        [
            .. new[]
            {
                (offAxis, "entered or exited on a day without a close for every traded instrument"),
                (pastEnd, "decided to exit on the last session, which leaves no later close to price the exit from"),
                (tooShort, "decided to exit on the day of the entry decision, which leaves no close-to-close return"),
                (noNotional, "filled nothing on entry, so the legs have no weights")
            }.Where(item => item.Item1 > 0).Select(item => $"{item.Item1} {item.Item2}")
        ];
        if (included.Count < PlaceboStatistics.MinTrades)
        {
            return new StrategyBuilderPlaceboResponse(run.Validation, Error:
                $"A placebo comparison needs at least {PlaceboStatistics.MinTrades} closed trades that can be priced close to close; " +
                $"this run closed {closed.Length} and {excluded} had to be left out ({string.Join("; ", exclusions)}).");
        }

        if (axis.Length < PlaceboStatistics.MinSessions)
        {
            return new StrategyBuilderPlaceboResponse(run.Validation, Error:
                $"A placebo comparison needs at least {PlaceboStatistics.MinSessions} sessions on which every traded instrument has a close; this run has {axis.Length}.");
        }

        ct.ThrowIfCancellationRequested();
        var computed = PlaceboStatistics.Run(closes, [.. included.Select(item => item.Trade)], request.Draws, request.Seed);
        if (computed.Result is not { } figures)
            return new StrategyBuilderPlaceboResponse(run.Validation, Error: computed.Error ?? "The comparison could not be made.");

        var realized = included.Where(item => item.Source.Return is not null).Select(item => item.Source.Return!.Value).ToArray();
        var warnings = new List<string>();
        if (excluded > 0)
        {
            warnings.Add($"{excluded} of the run's {closed.Length} closed trades {(excluded == 1 ? "was" : "were")} left out of the comparison and {(excluded == 1 ? "is" : "are")} not counted as a zero return: {string.Join("; ", exclusions)}.");
        }

        if (axis.Length < daily.Dates.Count)
            warnings.Add($"{daily.Dates.Count - axis.Length} of the run's {daily.Dates.Count} days lack a close for at least one traded instrument and are not sessions a trade can be placed on.");
        if (realized.Length > 0 && realized.Length < included.Count)
            warnings.Add($"The realized net mean covers {realized.Length} of the {included.Count} compared trades; the others have no return on notional.");
        if (run.Trades!.Count > closed.Length)
            warnings.Add($"{run.Trades.Count - closed.Length} trades were still open or exiting when the run ended and are not compared.");
        warnings.Add("The comparison is priced at closes, from the session after each decision, before costs. The run's own return per trade is measured at its fills after slippage and commission, so the two differ.");
        warnings.Add("Trades are treated as independent and capital limits are ignored. The comparison does not correct for how many rule variants were tried; a low p-value describes these past trades and is not a forecast.");
        warnings.AddRange(run.Warnings ?? []);

        return new StrategyBuilderPlaceboResponse(
            run.Validation,
            figures with
            {
                ExcludedTrades = excluded,
                RealizedNetMeanReturn = realized.Length > 0 ? realized.Average() : null
            },
            PlaceboMethod,
            warnings);
    }
}
