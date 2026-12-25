using System.Globalization;
using Meridian.Backtesting.Sdk.Strategies.Composed;

namespace Meridian.Backtesting.StrategyBuilder;

// The period study (when was one run's result earned?) and the combination study (what would
// several definitions have looked like held together?).
public sealed partial class StrategyBuilderResearchService
{
    /// <summary>Fewest sleeves a combination study takes.</summary>
    public const int MinSleeves = 2;

    /// <summary>Most sleeves a combination study takes.</summary>
    public const int MaxSleeves = 8;

    /// <summary>Runs the backtest once and splits its result by calendar period.</summary>
    public async Task<StrategyBuilderPeriodResponse> PeriodsAsync(StrategyBuilderPeriodRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Backtest?.Definition is null)
            return new StrategyBuilderPeriodResponse(new StrategyBuilderValidation(false, []), request.Period, Error: "A backtest request with a strategy definition is required.");
        if (!Enum.IsDefined(request.Period))
            return new StrategyBuilderPeriodResponse(new StrategyBuilderValidation(false, []), request.Period, Error: "Unknown period length.");
        // The periods report no benchmark figure, so their run measures none.
        var (backtest, benchmarkError) = StrategyBuilderBacktestService.ForStudy(request.Backtest);
        if (benchmarkError is not null)
            return new StrategyBuilderPeriodResponse(new StrategyBuilderValidation(false, []), request.Period, Error: benchmarkError);

        var run = await backtests.RunAsync(backtest!, ct).ConfigureAwait(false);
        if (run.Summary is not { } summary)
            return new StrategyBuilderPeriodResponse(run.Validation, request.Period, Error: DescribeFailure(run));

        // The engine values the portfolio on every day of the window, bars or not, so a period is
        // whole only if some instrument had bars across it.
        var bars = (run.DataQuality?.Instruments ?? []).Where(instrument => instrument is { FirstBar: not null, LastBar: not null }).ToArray();
        var observedFrom = bars.Length > 0 && bars.Min(instrument => instrument.FirstBar!.Value) is var first && first > request.Backtest.From
            ? first
            : request.Backtest.From;
        var observedTo = bars.Length > 0 && bars.Max(instrument => instrument.LastBar!.Value) is var last && last < request.Backtest.To
            ? last
            : request.Backtest.To;
        var periods = PortfolioStudyStatistics.SplitByPeriod(
            run.Equity ?? [], run.Trades ?? [], summary.InitialCapital, observedFrom, observedTo, request.Period);
        if (PortfolioStudyStatistics.Concentrate(periods) is not { } concentration)
            return new StrategyBuilderPeriodResponse(run.Validation, request.Period, Error: "The run produced no daily values to split.");

        var unit = request.Period.ToString().ToLowerInvariant();
        var measured = concentration.Measure == StrategyBuilderPeriodMeasure.RuleContribution
            ? "what the trade rules added"
            : "the net result";
        var warnings = new List<string>();
        if (periods.Count < 2)
        {
            warnings.Add($"The window falls inside one {unit}, so there is nothing to compare. Use a shorter period or a longer window.");
        }
        else
        {
            if (concentration is { Total: > 0m, TotalWithoutBest: <= 0m })
            {
                warnings.Add(string.Create(CultureInfo.InvariantCulture,
                    $"Without {periods[concentration.BestPeriod].Label}, {measured} is {concentration.TotalWithoutBest:0.00}: one {unit} carries the whole result."));
            }

            warnings.Add($"The best {unit} is picked out after the fact. Taking it away shows how much the result leans on it; it does not say what to expect.");
        }

        var partial = periods.Where(period => period.IsPartial).Select(period => period.Label).ToArray();
        if (partial.Length > 0 && periods.Count > 1)
            warnings.Add($"{string.Join(" and ", partial)} {(partial.Length == 1 ? "covers" : "cover")} only part of the calendar {unit}, so {(partial.Length == 1 ? "its" : "their")} figures are not comparable with a whole one.");
        if (concentration.Measure == StrategyBuilderPeriodMeasure.NetPnl)
        {
            warnings.Add(request.Backtest.Definition.Rules.Count == 0
                ? "The definition has no trade rules to switch off, so periods are compared on net result, which includes whatever its holdings earned on their own."
                : "The run with the trade rules switched off did not produce a value for every day, so periods are compared on net result, which includes whatever the base holdings earned on their own.");
        }

        warnings.Add($"Each {unit}'s drawdown restarts from its opening value, so a fall that spans two periods is split between them. Rolling series do not restart: the run is one continuous backtest.");
        warnings.AddRange(run.Warnings ?? []);

        return new StrategyBuilderPeriodResponse(run.Validation, request.Period, periods, concentration, warnings);
    }

    /// <summary>
    /// Runs each sleeve's definition on its own capital and adds the results day by day.
    /// </summary>
    public async Task<StrategyBuilderCombinationResponse> CombineAsync(StrategyBuilderCombinationRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        static StrategyBuilderCombinationResponse Refuse(string error, bool runnable = false) =>
            new(new StrategyBuilderValidation(runnable, []), Error: error);

        var sleeves = request.Sleeves ?? [];
        if (sleeves.Count is < MinSleeves or > MaxSleeves)
            return Refuse($"A combination takes between {MinSleeves} and {MaxSleeves} sleeves.");
        if (sleeves.Any(sleeve => sleeve?.Backtest?.Definition is null))
            return Refuse("Every sleeve needs a backtest request with a strategy definition.");

        var labels = sleeves
            .Select(sleeve => string.IsNullOrWhiteSpace(sleeve.Label) ? sleeve.Backtest!.Definition!.Name?.Trim() ?? "" : sleeve.Label.Trim())
            .ToArray();
        if (labels.Any(string.IsNullOrEmpty))
            return Refuse("Every sleeve needs a label or a definition with a name.");
        if (labels.GroupBy(label => label, StringComparer.OrdinalIgnoreCase).FirstOrDefault(group => group.Count() > 1) is { } repeated)
            return Refuse($"More than one sleeve is called '{repeated.Key}'. Give each sleeve its own label.");

        var first = sleeves[0].Backtest!;
        if (sleeves.Any(sleeve => sleeve.Backtest!.From != first.From || sleeve.Backtest.To != first.To))
            return Refuse("Every sleeve must cover the same window, so their values can be added day by day.");
        // The combination reports no benchmark figure, so no sleeve's run measures one.
        var studied = sleeves.Select(sleeve => StrategyBuilderBacktestService.ForStudy(sleeve.Backtest)).ToArray();
        if (studied.FirstOrDefault(entry => entry.Error is not null).Error is { } benchmarkError)
            return Refuse(benchmarkError);

        var runs = new StrategyBuilderBacktestResponse[sleeves.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, sleeves.Count),
            new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = ct },
            async (index, token) => runs[index] = await backtests.RunAsync(studied[index].Request!, token).ConfigureAwait(false))
            .ConfigureAwait(false);

        var runnable = runs.All(run => run.Validation.IsRunnable);
        var validation = new StrategyBuilderValidation(runnable, [], runs.All(run => run.Validation.SecurityMasterAvailable));
        var symbols = sleeves
            .Select(sleeve => (IReadOnlyList<string>)[
                .. sleeve.Backtest!.Definition!.Instruments
                    .Where(instrument => !string.IsNullOrWhiteSpace(instrument.Symbol))
                    .Select(instrument => instrument.Symbol.Trim().ToUpperInvariant())
                    .Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal)])
            .ToArray();
        var requested = sleeves.Sum(sleeve => Math.Max(sleeve.Backtest!.InitialCash, 0m));
        if (runs.Any(run => run.Summary is null))
        {
            var failed = Enumerable.Range(0, runs.Length).Where(index => runs[index].Summary is null).Select(index => labels[index]).ToArray();
            return new StrategyBuilderCombinationResponse(
                validation,
                [
                    .. runs.Select((run, index) => new StrategyBuilderSleeveResult(
                        labels[index],
                        sleeves[index].Backtest!.InitialCash,
                        requested > 0m ? (double)(Math.Max(sleeves[index].Backtest!.InitialCash, 0m) / requested) : 0d,
                        symbols[index],
                        run.Summary,
                        Error: run.Summary is null ? DescribeFailure(run) : null))
                ],
                Error: $"{string.Join(", ", failed)} could not be run, so nothing was combined. A combination that leaves a sleeve out would describe a different portfolio.");
        }

        var capitals = runs.Select(run => run.Summary!.InitialCapital).ToArray();
        var totalCapital = capitals.Sum();
        var (dates, values, carried) = PortfolioStudyStatistics.Align(
        [
            .. runs.Select((run, index) => (
                capitals[index],
                (IReadOnlyList<(DateOnly, decimal)>)[.. (run.Equity ?? []).Select(point => (point.Date, point.Equity))]))
        ]);
        if (dates.Count == 0)
            return new StrategyBuilderCombinationResponse(validation, Error: "The sleeves produced no daily values to combine.");

        var combined = new decimal[dates.Count];
        for (var t = 0; t < dates.Count; t++)
            combined[t] = values.Sum(series => series[t]);

        // Statistics use weekday closes only, as the sweep's do: the simulator carries equity
        // across a weekend unchanged, and those days are not evidence.
        var weekdays = Enumerable.Range(0, dates.Count)
            .Where(t => dates[t].DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            .ToArray();
        var sleeveReturns = values
            .Select(series => SelectionBiasStatistics.WeekdayReturns(weekdays.Select(t => (dates[t], series[t]))))
            .ToArray();
        var combinedReturns = SelectionBiasStatistics.WeekdayReturns(weekdays.Select(t => (dates[t], combined[t])));
        var riskShares = PortfolioStudyStatistics.RiskShares([.. values.Select(series => (IReadOnlyList<decimal>)[.. weekdays.Select(t => series[t])])]);
        var annualize = Math.Sqrt(SelectionBiasStatistics.PeriodsPerYear);
        double? Volatility(IReadOnlyList<double> returns) =>
            PortfolioStudyStatistics.StandardDeviation(returns) is { } deviation ? deviation * annualize : null;

        var sleeveVolatility = sleeveReturns.Select(Volatility).ToArray();
        var sleeveDrawdowns = values.Select((series, index) => PortfolioStudyStatistics.MaxDrawdown(capitals[index], series).Amount).ToArray();
        var finalEquity = combined[^1];
        var netPnl = finalEquity - totalCapital;
        var (drawdownAmount, drawdownPercent) = PortfolioStudyStatistics.MaxDrawdown(totalCapital, combined);
        var combinedVolatility = Volatility(combinedReturns);
        // Each sleeve's volatility is weighted by the share of the combined value it made up on
        // the days the returns were measured from, not by its starting capital: a volatile sleeve
        // that shrinks would otherwise make the whole look diversified when it only got smaller.
        double? weightedVolatility = null;
        if (weekdays.Length > 1 && sleeveVolatility.All(volatility => volatility is not null)
            && weekdays.Take(weekdays.Length - 1).All(t => combined[t] > 0m))
        {
            weightedVolatility = Enumerable.Range(0, runs.Length).Sum(index =>
                sleeveVolatility[index]!.Value *
                weekdays.Take(weekdays.Length - 1).Average(t => (double)(values[index][t] / combined[t])));
        }

        var sumOfDrawdowns = sleeveDrawdowns.Sum();

        // A share of the result means something only when nothing cancels: +1,000 and -999 would
        // otherwise read as shares of +100,000% and -99,900%.
        var sharesOfResult = netPnl > 0m && Enumerable.Range(0, runs.Length).All(index => values[index][^1] >= capitals[index]);
        var sleeveResults = runs.Select((run, index) => new StrategyBuilderSleeveResult(
            labels[index],
            capitals[index],
            (double)(capitals[index] / totalCapital),
            symbols[index],
            run.Summary,
            sharesOfResult ? (double)((values[index][^1] - capitals[index]) / netPnl) : null,
            sleeveVolatility[index],
            SelectionBiasStatistics.Describe(sleeveReturns[index]),
            riskShares?[index],
            sleeveDrawdowns[index],
            carried[index])).ToArray();

        var correlations = new List<StrategyBuilderSleeveCorrelation>();
        for (var a = 0; a < runs.Length; a++)
        {
            for (var b = a + 1; b < runs.Length; b++)
            {
                correlations.Add(new StrategyBuilderSleeveCorrelation(
                    a, b, PortfolioStudyStatistics.Correlation(sleeveReturns[a], sleeveReturns[b]),
                    sleeveReturns[a].Count == sleeveReturns[b].Count ? sleeveReturns[a].Count : 0));
            }
        }

        var offsetting = PortfolioStudyStatistics.OffsettingTrades([.. runs.Select(run => run.Fills ?? [])]);
        var shared = symbols
            .SelectMany((list, index) => list.Select(symbol => (symbol, label: labels[index])))
            .GroupBy(item => item.symbol, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group =>
            {
                var traded = offsetting.GetValueOrDefault(group.Key);
                return new StrategyBuilderSharedInstrument(group.Key, [.. group.Select(item => item.label)], traded.Days, traded.Shares, traded.Notional);
            })
            .ToArray();

        var warnings = new List<string>();
        if (shared.Length > 0)
        {
            warnings.Add($"{string.Join(", ", shared.Select(item => item.Symbol))} {(shared.Length == 1 ? "is" : "are")} named by more than one sleeve. " +
                "Each sleeve's orders were held to the participation cap on its own, so on a day several of them traded the same instrument they may together have taken more of its volume than the cap allows.");
        }

        if (shared.Sum(item => item.OffsettingShares) is > 0 and var offsetShares)
        {
            warnings.Add(string.Create(CultureInfo.InvariantCulture,
                $"On {shared.Sum(item => item.OffsettingDays)} instrument-days one sleeve bought what another sold: {offsetShares} shares, about {shared.Sum(item => item.OffsettingNotional):0.00} at the fill prices. Run separately, each side paid slippage and commission on them; one book would not have traded those shares."));
        }

        var truncated = Enumerable.Range(0, runs.Length)
            .Where(index => runs[index].Summary!.FillCount > (runs[index].Fills?.Count ?? 0))
            .Select(index => labels[index])
            .ToArray();
        if (truncated.Length > 0 && shared.Length > 0)
            warnings.Add($"{string.Join(", ", truncated)} made more fills than a run returns, so the trades between sleeves may be undercounted.");
        if (carried.Any(count => count > 0))
            warnings.Add("Not every sleeve had a value on every day. A missing day uses the sleeve's previous value, which counts as a day without change and lowers its measured volatility and its correlations.");
        var wipedOut = Enumerable.Range(0, runs.Length).Where(index => values[index].Any(value => value <= 0m)).Select(index => labels[index]).ToArray();
        if (wipedOut.Length > 0)
            warnings.Add($"The value of {string.Join(", ", wipedOut)} reached zero or below, so no returns can be measured from it: its volatility and correlations, and the diversification ratio, are not reported.");
        if (netPnl > 0m && !sharesOfResult)
            warnings.Add("At least one sleeve lost money, so shares of the net result are not reported: gains and losses partly cancel and the shares would not describe who earned what.");
        if (combinedReturns.Count < SelectionBiasStatistics.MinimumObservations)
            warnings.Add($"The window gives {combinedReturns.Count} weekday returns. Correlations and risk shares measured on fewer than {SelectionBiasStatistics.MinimumObservations} change a great deal from one sample to the next.");
        if (riskShares is null)
            warnings.Add("The combined value does not vary or is not positive throughout, so no risk shares are reported.");

        // What each sleeve's own run said about its inputs still applies to the sum.
        for (var index = 0; index < runs.Length; index++)
            warnings.AddRange((runs[index].Warnings ?? []).Select(warning => $"{labels[index]}: {warning}"));

        string[] method =
        [
            "Each sleeve is its own backtest on its own starting cash. No cash moves between sleeves, capital is never rebalanced back to the starting split, and orders are not netted, so a sleeve that grows becomes a larger part of the whole.",
            "The combined value on a day is the sum of the sleeves' values. Cash one sleeve leaves idle is not lent to another.",
            "Volatility, Sharpe ratios, correlations and risk shares are measured on returns between weekday closes with no risk-free deduction, so they differ from each run's headline figures.",
            "A sleeve's returns include whatever its base holdings earned, not only its trade rules. Two sleeves that hold the same instrument will be correlated for that reason alone.",
            "The diversification ratio weighs each sleeve's volatility by the share of the combined value it made up day to day. Shares that drift a great deal make it a rougher guide.",
            "A sleeve's risk share is the covariance of its daily contribution with the combined return, over the combined variance. The shares add to one; a share above the capital share means the sleeve carries more of the risk than of the money.",
            "Correlations are measured over this window only. They change, and tend to rise when markets fall together.",
            "This describes how these sleeves would have behaved together in the past. It is not a forecast or a recommended allocation, and gives no authority to trade."
        ];

        return new StrategyBuilderCombinationResponse(
            validation,
            sleeveResults,
            new StrategyBuilderCombinedResult(
                totalCapital,
                finalEquity,
                netPnl,
                totalCapital > 0m ? netPnl / totalCapital : 0m,
                drawdownAmount,
                drawdownPercent,
                combinedVolatility,
                SelectionBiasStatistics.Describe(combinedReturns),
                weightedVolatility,
                weightedVolatility is { } weighted && combinedVolatility is > 1e-12 ? weighted / combinedVolatility : null,
                sumOfDrawdowns,
                sumOfDrawdowns > 0m ? (double)(drawdownAmount / sumOfDrawdowns) : null),
            correlations,
            [.. dates.Select((date, t) => new StrategyBuilderCombinedEquityPoint(date, combined[t], [.. values.Select(series => series[t])]))],
            shared,
            method,
            warnings);
    }

    /// <summary>Why a run produced no result, with the first definition error when there is one.</summary>
    private static string DescribeFailure(StrategyBuilderBacktestResponse run)
    {
        var finding = run.Validation.Diagnostics.FirstOrDefault(diagnostic => diagnostic.Severity == StrategyDiagnosticSeverity.Error);
        return finding is null ? run.Error ?? "The run produced no result." : $"{run.Error} {finding.Message}";
    }
}
