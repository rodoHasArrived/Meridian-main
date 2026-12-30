using System.Globalization;
using Meridian.Backtesting.Engine;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Backtesting.WalkForward;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>
/// Studies built from backtests of strategy definitions: a sweep over one definition's
/// parameters, a walk-forward test of how well chosen parameters hold up on later data, a rerun
/// at rising trading costs, a split of one run's result by calendar period, and several
/// definitions held side by side on their own capital.
/// </summary>
/// <remarks>
/// Every run goes through <see cref="StrategyBuilderBacktestService"/>, so each has the same
/// baseline, trade ledger and data checks as a single backtest. Like that service this is
/// research only: nothing is stored and no authority to trade is granted.
/// </remarks>
public sealed partial class StrategyBuilderResearchService(StrategyBuilderBacktestService backtests)
{
    /// <summary>Most parameter combinations one sweep or one training period may hold.</summary>
    public const int MaxCombinations = 200;

    /// <summary>Most earlier runs a sweep request may declare.</summary>
    public const int MaxPriorTrials = 1_000_000;

    /// <summary>Most backtests one walk-forward study may run.</summary>
    public const int MaxWalkForwardRuns = 1_000;

    /// <summary>Most slippage levels in one cost study.</summary>
    public const int MaxCostLevels = 12;

    private static readonly decimal[] DefaultSlippageLadder = [0m, 2m, 5m, 10m, 20m, 50m];
    private static readonly int Concurrency = Math.Clamp(Environment.ProcessorCount - 1, 1, 4);

    /// <summary>Runs the definition across every combination of the listed parameter values.</summary>
    public Task<StrategyBuilderSweepResponse> SweepAsync(StrategyBuilderSweepRequest request, CancellationToken ct = default) =>
        SweepAsync(request, countedPriorTrials: 0, ct);

    /// <summary>
    /// Runs the sweep with a count of earlier variants taken from a record instead of from the
    /// researcher. The selection evidence adds it to the runs the request declares.
    /// </summary>
    /// <param name="request">The sweep.</param>
    /// <param name="countedPriorTrials">Distinct earlier variants on record, not including this sweep's own combinations.</param>
    /// <param name="ct">Cancels the study.</param>
    public async Task<StrategyBuilderSweepResponse> SweepAsync(
        StrategyBuilderSweepRequest request, int countedPriorTrials, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfNegative(countedPriorTrials);
        var (validation, error) = await CheckAsync(request.Backtest, request.Objective, ct).ConfigureAwait(false);
        if (error is not null)
            return new StrategyBuilderSweepResponse(validation, request.Objective, Error: error);

        var (grid, gridError) = BuildGrid(request.Backtest!.Definition!, request.Parameters);
        if (gridError is not null)
            return new StrategyBuilderSweepResponse(validation, request.Objective, Error: gridError);
        if (request.PriorTrials is < 0 or > MaxPriorTrials)
            return new StrategyBuilderSweepResponse(validation, request.Objective, Error: $"Earlier runs must be between 0 and {MaxPriorTrials}.");

        // No sweep result reports a benchmark, so no combination's run measures one.
        var (frozen, storedDividends) = await backtests.FreezeStoredDividendsAsync(request.Backtest with { BenchmarkSymbol = null }, ct).ConfigureAwait(false);
        var runs = await RunGridAsync(
            frozen, grid, request.Objective, StrategyBuilderBacktestService.ShareStoredBars(frozen), ct).ConfigureAwait(false);
        var best = Best(runs);
        var warnings = new List<string>();
        if (best is null)
            warnings.Add("No combination produced a result to rank.");
        else if (grid.Count > 1)
            warnings.Add("The best combination was chosen on the same data it is scored on. Use a walk-forward study to see whether the choice holds up on later data.");

        var selection = AssessSelection(runs, best, request.PriorTrials, countedPriorTrials);
        var stability = AssessStability(runs, best);
        var overfitting = AssessOverfitting(runs);
        if (selection is { Status: StrategyBuilderSelectionStatus.Computed, DeflatedSharpe: < 0.95 } computed)
        {
            warnings.Add(FormattableString.Invariant(
                $"Choosing the best of {computed.Trials + computed.PriorTrials} runs would be expected to turn up an annualized Sharpe ratio of {computed.ExpectedMaximumAnnualizedSharpe:0.00} from strategies with no edge. The best run's is {computed.Selected!.AnnualizedSharpe:0.00}, and the probability that it is above that level is {Math.Floor(computed.DeflatedSharpe!.Value * 1000d) / 10d:0.0}%, short of the customary 95%."));
        }

        if (overfitting is { Status: StrategyBuilderSelectionStatus.Computed, ProbabilityOfOverfitting: >= 0.5 } overfit)
        {
            warnings.Add(FormattableString.Invariant(
                $"Choosing the best run on one half of the window and checking it on the other, the choice ranked at or below the median of the {overfit.Trials} runs in {Math.Floor(overfit.ProbabilityOfOverfitting!.Value * 1000d) / 10d:0.0}% of {overfit.Splits} splits, so the ranking does not carry over from one part of the window to another."));
        }

        if (stability is { WorstNeighbourObjective: <= 0d } && best is { } bestIndex && runs[bestIndex].Objective > 0d)
            warnings.Add("At least one combination a single step from the best has an objective at or below zero, so the result depends on the exact values chosen.");
        AddRunWarnings(warnings, runs, storedDividends);
        return new StrategyBuilderSweepResponse(validation, request.Objective, runs, best, warnings, Selection: selection, Stability: stability, Overfitting: overfitting);
    }

    /// <summary>
    /// Discounts the best run's Sharpe ratio for the number of runs it was chosen from. A run
    /// whose returns do not vary counts as a trial with a Sharpe ratio of zero; a run that failed
    /// is not a trial.
    /// </summary>
    internal static StrategyBuilderSelectionEvidence AssessSelection(
        IReadOnlyList<StrategyBuilderResearchRun> runs, int? best, int priorTrials, int countedPriorTrials = 0)
    {
        var overBaseline = runs.Any(run => run.ReturnStatistics?.Basis == StrategyBuilderReturnBasis.OverBaseline);
        string[] method =
        [
            overBaseline
                ? "Sharpe ratios here are measured on each run's weekday return less the return of the same definition with its trade rules off, so they describe what the rules add and differ from each run's headline Sharpe ratio."
                : "Sharpe ratios here are measured on returns between weekday closes with no risk-free deduction, so they differ from each run's headline Sharpe ratio. The definition has no rules-off baseline to take away, so a holding that earns a return on its own raises every run's figure and the level expected from luck does not allow for it.",
            "The level expected from luck treats the runs as independent. Neighbouring parameter values give related runs, which makes the level, and so the discount, larger than it need be.",
            "Each weekday is counted as a separate observation. Holidays and days on which a thinly traded instrument's price was carried forward add observations without adding information, which makes the probabilities higher than they should be.",
            "The spread of Sharpe ratios is measured across this study's runs only, however few, and earlier runs, declared or counted, are assumed to have had the same spread.",
            "The best run is the one with the highest objective. When the objective is not the Sharpe ratio it need not have the highest Sharpe ratio of the study.",
            countedPriorTrials > 0
                ? "Counted here: this study's runs, the earlier runs declared in the request, and the distinct variants already on record for the saved definition. Walk-forward training runs, runs made before the definition was saved and work outside Meridian are not on that record."
                : "Only this study's runs and the earlier runs declared in the request are counted. A study run against a saved definition also counts the distinct variants on record for it.",
            "The probability describes this sample. It is not a forecast and gives no authority to trade."
        ];
        var scored = runs.Where(run => run.Summary is not null).ToArray();
        var counted = Math.Max(countedPriorTrials, 0);

        // Saturating: the declared count is capped by the request check, the counted one by the record.
        var prior = (int)Math.Min((long)Math.Max(priorTrials, 0) + counted, int.MaxValue - scored.Length);
        var trials = scored.Length + prior;
        StrategyBuilderSelectionEvidence Unavailable(string reason, StrategyBuilderReturnStatistics? selected = null) => new(
            StrategyBuilderSelectionStatus.NotComputable, scored.Length, prior, best, selected, Reason: reason, Method: method,
            CountedPriorTrials: counted);

        if (best is not { } index)
            return Unavailable("No run produced a result to assess.");
        if (runs[index].ReturnStatistics is not { } statistics)
            return Unavailable("The best run's daily returns are too few, do not vary, or its equity reached zero, so it has no Sharpe ratio to assess.");
        if (statistics.Observations < SelectionBiasStatistics.MinimumObservations)
        {
            return Unavailable(
                $"The best run has {statistics.Observations} weekday returns; at least {SelectionBiasStatistics.MinimumObservations} are needed.", statistics);
        }

        if (trials < 2)
            return new StrategyBuilderSelectionEvidence(
                StrategyBuilderSelectionStatus.SingleTrial, scored.Length, prior, index, statistics, Method: method, CountedPriorTrials: counted);

        var variance = SelectionBiasStatistics.SampleVariance([.. scored.Select(run => run.ReturnStatistics?.SharpePerPeriod ?? 0d)]);
        if (variance is not > 0d)
        {
            return Unavailable(
                scored.Length < 2
                    ? "The spread of Sharpe ratios across runs cannot be measured from one run, so earlier runs alone cannot set the level expected from luck."
                    : "Every run has the same Sharpe ratio, so the spread across runs that the level expected from luck depends on is zero.",
                statistics);
        }

        var expected = SelectionBiasStatistics.ExpectedMaximumSharpe(trials, variance.Value);
        var deflated = expected is { } level
            ? SelectionBiasStatistics.ProbabilisticSharpe(statistics.SharpePerPeriod, level, statistics.Observations, statistics.Skewness, statistics.Kurtosis)
            : null;
        if (expected is null || deflated is null)
            return Unavailable("The best run's returns are too skewed for the Sharpe ratio's sampling error to be estimated.", statistics);

        return new StrategyBuilderSelectionEvidence(
            StrategyBuilderSelectionStatus.Computed, scored.Length, prior, index, statistics, variance, expected,
            expected * Math.Sqrt(SelectionBiasStatistics.PeriodsPerYear), deflated, Method: method, CountedPriorTrials: counted);
    }

    /// <summary>
    /// Estimates the probability of backtest overfitting from the runs' weekday returns. Runs
    /// that failed are not trials; runs whose returns are missing or cover other days or another
    /// basis than the first comparable run are left out and counted.
    /// </summary>
    internal static StrategyBuilderOverfittingEvidence AssessOverfitting(IReadOnlyList<StrategyBuilderResearchRun> runs)
    {
        ArgumentNullException.ThrowIfNull(runs);
        var scored = runs.Where(run => run.Summary is not null).ToArray();
        var reference = scored.Select(run => run.Returns).FirstOrDefault(returns => returns is { Values.Count: > 0 });
        var compared = reference is null
            ? []
            : scored.Select(run => run.Returns)
                .Where(returns => returns is not null && returns.Basis == reference.Basis && returns.Dates.SequenceEqual(reference.Dates))
                .Select(returns => returns!.Values)
                .ToArray();
        var leftOut = scored.Length - compared.Length;
        var basis = reference?.Basis;
        string[] method =
        [
            basis == StrategyBuilderReturnBasis.OverBaseline
                ? "Each run's weekday returns are measured less the return of the same definition with its trade rules off, the basis the Sharpe ratios above use."
                : "Each run's weekday returns are measured in total, with no risk-free deduction, the basis the Sharpe ratios above use.",
            "The weekday returns are cut into an even number of equal, consecutive blocks; when they do not divide evenly the earliest are left out. Every way of taking half the blocks as the period to choose on, with the rest as the period to check on, is evaluated once.",
            "In each split the run with the highest Sharpe ratio on the chosen half (the earliest on a tie) is ranked among all runs on the other half. Tied ranks are averaged, and a run whose returns do not vary within a half has a Sharpe ratio of zero there.",
            "Unlike the allowance for the number of runs tried, this makes no assumption that runs are independent, but the blocks are consecutive, so a strategy that suits one market regime and not another will rank differently between halves for that reason alone.",
            "Each split uses half the window, so the figures describe choices made on half as much data as the full sweep's.",
            "The probability describes this sample. It is not a forecast and gives no authority to trade."
        ];

        if (scored.Length == 0)
            return new(StrategyBuilderSelectionStatus.NotComputable, 0, Reason: "No run produced a result to assess.", Method: method);
        if (compared.Length < 2)
        {
            return compared.Length == 1 && leftOut == 0
                ? new(StrategyBuilderSelectionStatus.SingleTrial, 1, Basis: basis, Method: method)
                : new(StrategyBuilderSelectionStatus.NotComputable, compared.Length, leftOut, basis,
                    Reason: "Fewer than two runs have weekday returns over the same days on the same basis, so there are no runs to rank against each other.", Method: method);
        }

        var observations = compared[0].Count;
        if (SelectionBiasStatistics.OverfittingPartitions(observations) is not { } partitions)
        {
            return new(StrategyBuilderSelectionStatus.NotComputable, compared.Length, leftOut, basis,
                Reason: $"The runs have {observations} weekday returns; at least {4 * SelectionBiasStatistics.MinimumReturnsPerPartition} are needed to cut them into four blocks of {SelectionBiasStatistics.MinimumReturnsPerPartition}.",
                Method: method);
        }

        var estimate = SelectionBiasStatistics.ProbabilityOfBacktestOverfitting(compared, partitions);
        if (estimate is null)
        {
            return new(StrategyBuilderSelectionStatus.NotComputable, compared.Length, leftOut, basis,
                Reason: "The runs' returns could not be compared.", Method: method);
        }

        var annualize = Math.Sqrt(SelectionBiasStatistics.PeriodsPerYear);
        return new StrategyBuilderOverfittingEvidence(
            StrategyBuilderSelectionStatus.Computed,
            estimate.Trials,
            leftOut,
            basis,
            estimate.Partitions,
            estimate.Splits,
            estimate.ObservationsUsed,
            estimate.ObservationsLeftOut,
            estimate.Probability,
            estimate.ProbabilityOfOutOfSampleLoss,
            estimate.MedianLogit,
            estimate.MeanInSampleSharpe * annualize,
            estimate.MeanOutOfSampleSharpe * annualize,
            Method: method);
    }

    /// <summary>The runs one grid step from the best along each parameter, and the weakest of them.</summary>
    internal static StrategyBuilderParameterStability? AssessStability(IReadOnlyList<StrategyBuilderResearchRun> runs, int? best)
    {
        if (best is not { } index)
            return null;

        var chosen = runs[index].Parameters;
        var neighbours = new List<StrategyBuilderNeighbour>();
        foreach (var (name, value) in chosen.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            // Runs that differ from the best in this parameter alone, by position along its values.
            var along = runs
                .Select((run, position) => (run, position))
                .Where(item => item.run.Parameters.Count == chosen.Count && item.run.Parameters.ContainsKey(name) &&
                    item.run.Parameters.All(pair => pair.Key == name || (chosen.TryGetValue(pair.Key, out var other) && other == pair.Value)))
                .OrderBy(item => item.run.Parameters[name])
                .ToArray();
            var at = Array.FindIndex(along, item => item.position == index);
            foreach (var offset in (int[])[-1, 1])
            {
                if (at + offset < 0 || at + offset >= along.Length)
                    continue;
                var (run, position) = along[at + offset];
                neighbours.Add(new StrategyBuilderNeighbour(name, run.Parameters[name], position, run.Objective));
            }
        }

        if (neighbours.Count == 0)
            return null;

        var scored = neighbours.Where(neighbour => neighbour.Objective is not null).Select(neighbour => neighbour.Objective!.Value).ToArray();
        double? worst = scored.Length > 0 ? scored.Min() : null;
        var top = runs[index].Objective;
        return new StrategyBuilderParameterStability(
            neighbours,
            worst,
            worst is { } low && top is > 0d && double.IsFinite(low / top.Value) ? low / top.Value : null,
            neighbours.Count - scored.Length);
    }

    /// <summary>
    /// The checks a walk-forward study makes before its first backtest: the definition, the
    /// parameter grid and the windows. Holds the refusal, or everything the study needs to start.
    /// </summary>
    internal async Task<StrategyBuilderWalkForwardPlan> PlanWalkForwardAsync(
        StrategyBuilderWalkForwardRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (validation, error) = await CheckAsync(request.Backtest, request.Objective, ct).ConfigureAwait(false);
        StrategyBuilderWalkForwardPlan Refuse(string reason) =>
            new(validation, [], [], new StrategyBuilderWalkForwardResponse(validation, request.Objective, Error: reason));
        if (error is not null)
            return Refuse(error);

        var backtest = request.Backtest!;
        var (grid, gridError) = BuildGrid(backtest.Definition!, request.Parameters);
        if (gridError is not null)
            return Refuse(gridError);
        if (request.TrainingDays < 1 || request.TestDays < 1 || request.StepDays < 0 || request.EmbargoDays < 0)
            return Refuse("Training and test periods must be at least one day, and the step and embargo cannot be negative.");
        if (request.WarmupDays is < 0)
            return Refuse("The warm-up period cannot be negative.");
        if (request.StepDays > 0 && request.StepDays < request.TestDays)
            return Refuse("A step shorter than the test period would make test periods overlap and count days twice.");
        if (backtest.To < backtest.From)
            return Refuse("The end date is before the start date.");

        var windows = WalkForwardService.BuildWindows(
            backtest.From, backtest.To, request.TrainingDays, request.TestDays, request.StepDays, request.AnchoredTraining,
            request.EmbargoDays);
        if (windows.Count == 0)
            return Refuse("The window is too short for one training period followed by a test period.");
        if ((long)windows.Count * (grid.Count + 1) > MaxWalkForwardRuns)
        {
            return Refuse(
                $"{windows.Count} windows of {grid.Count} combinations would need {(long)windows.Count * (grid.Count + 1)} backtests; the limit is {MaxWalkForwardRuns}. Use fewer values, longer test periods or a shorter span.");
        }

        return new StrategyBuilderWalkForwardPlan(validation, grid, windows);
    }

    /// <summary>Chooses parameters on each training period and scores them on the period after it.</summary>
    public Task<StrategyBuilderWalkForwardResponse> WalkForwardAsync(
        StrategyBuilderWalkForwardRequest request, CancellationToken ct = default) =>
        WalkForwardAsync(request, progress: null, ct);

    /// <summary>
    /// Runs the study and reports how far it has got after each backtest and each window. Reports
    /// arrive on whichever thread finished the work, so two can arrive out of order.
    /// </summary>
    public async Task<StrategyBuilderWalkForwardResponse> WalkForwardAsync(
        StrategyBuilderWalkForwardRequest request, IProgress<StrategyBuilderStudyProgress>? progress, CancellationToken ct)
    {
        var plan = await PlanWalkForwardAsync(request, ct).ConfigureAwait(false);
        if (plan.Refusal is not null)
            return plan.Refusal;

        var (validation, grid, windows, _) = plan;
        // The plan validates the benchmark. No training or test run reports it or needs its dividends.
        var backtest = request.Backtest! with { BenchmarkSymbol = null };
        var backtestsFinished = 0;
        var windowsCompleted = 0;
        void Report() => progress?.Report(new StrategyBuilderStudyProgress(
            Volatile.Read(ref windowsCompleted), windows.Count, Volatile.Read(ref backtestsFinished), plan.BacktestsPlanned));
        void RunFinished()
        {
            Interlocked.Increment(ref backtestsFinished);
            Report();
        }

        void WindowFinished()
        {
            Interlocked.Increment(ref windowsCompleted);
            Report();
        }

        Report();
        (backtest, var storedDividends) = await backtests.FreezeStoredDividendsAsync(backtest, ct).ConfigureAwait(false);
        var warmupDays = request.EffectiveWarmupDays;
        var warnings = new List<string>
        {
            warmupDays > 0
                ? string.Create(CultureInfo.InvariantCulture, $"Each period replays {warmupDays} calendar days of earlier history to the rules before it opens, so rolling series with a lookback up to that long can signal from its first day. Positions are still established afresh in each period.")
                : "Each period starts cold: positions are established afresh and rolling series need their lookback before they can signal, so short periods understate how often the rules trade."
        };
        string? dataset = null;
        var coverageGaps = new HashSet<string>(StringComparer.Ordinal);
        bool SameDataset(StrategyBuilderResearchRun run)
        {
            if (run.Summary is null || string.IsNullOrWhiteSpace(backtest.WorkingSetId))
                return true;
            coverageGaps.UnionWith(run.WorkingSet?.CoverageGaps ?? []);
            dataset ??= run.WorkingSet?.DatasetIdentity;
            return !string.IsNullOrWhiteSpace(dataset) && string.Equals(dataset, run.WorkingSet?.DatasetIdentity, StringComparison.Ordinal);
        }

        const string mismatch = "Training and test runs could not verify the same sealed dataset. Repeat the study on one working set.";
        var results = new List<StrategyBuilderWalkForwardWindow>(windows.Count);
        var studyInputs = StrategyBuilderBacktestService.ShareStoredBars(backtest, warmupDays);
        foreach (var window in windows)
        {
            ct.ThrowIfCancellationRequested();
            var training = await RunGridAsync(
                backtest with { From = window.TrainFrom, To = window.TrainTo, WarmupFrom = WalkForwardService.WarmupStart(window.TrainFrom, warmupDays) }, grid, request.Objective, studyInputs, ct, RunFinished).ConfigureAwait(false);
            if (!training.All(SameDataset))
                return new(validation, request.Objective, Error: mismatch);

            var failed = training.Count(run => run.Summary is null);
            var unranked = training.Count(run => run.Summary is { } summary && (summary.TradingDays <= 0 || run.Objective is null));
            if (unranked > 0)
                warnings.Add($"Window {window.Index + 1}: {unranked} of {training.Count} training runs returned results but lacked trading days or a usable objective. They were excluded from selection.");
            var record = new StrategyBuilderWalkForwardWindow(
                window.Index, window.TrainFrom, window.TrainTo, window.TestFrom, window.TestTo, TrainRunsFailed: failed);
            if (Best(training, requireTradingDays: true) is not { } bestIndex)
            {
                results.Add(record with
                {
                    Error = training.FirstOrDefault(run => run.Error is not null)?.Error
                        ?? "No combination could be scored on observed trading days in the training period."
                });
                WindowFinished();
                continue;
            }

            var chosen = training[bestIndex];
            var test = await RunOneAsync(
                backtest with { From = window.TestFrom, To = window.TestTo, WarmupFrom = WalkForwardService.WarmupStart(window.TestFrom, warmupDays) }, chosen.Parameters, request.Objective, studyInputs, ct).ConfigureAwait(false);
            RunFinished();
            if (!SameDataset(test))
                return new(validation, request.Objective, Error: mismatch);

            results.Add(record with
            {
                SelectedParameters = chosen.Parameters,
                TrainObjective = chosen.Objective,
                Test = test,
                Error = test.Error
            });
            WindowFinished();
        }

        ct.ThrowIfCancellationRequested();
        var diagnostics = StrategyBuilderWalkForwardDiagnostics.Measure(results, backtest.Definition!.Rules.Count > 0, dataset);
        var (trainMean, testMean) = diagnostics.PairedMeans();
        var tested = results.Where(window => window.Test?.Summary?.TradingDays > 0).ToArray();
        var closed = tested.Sum(window => window.Test!.TradeStatistics?.ClosedTrades ?? 0);
        var wins = tested.Sum(window => window.Test!.TradeStatistics?.Wins ?? 0);
        var contributions = tested.Where(window => window.Test!.RuleContribution is not null).ToArray();
        if (tested.Length < results.Count)
            warnings.Add($"{results.Count - tested.Length} of {results.Count} windows produced no test result with trading days and are left out of the totals.");
        if (diagnostics.Basis == StrategyBuilderObjective.RuleContribution && contributions.Length < tested.Length)
            warnings.Add($"{tested.Length - contributions.Length} observed test periods lack a rules-off baseline. Rule contribution excludes those periods.");

        if (coverageGaps.Count > 0)
            warnings.Add($"Sealed history has weekday partition gaps in training or testing. Check the session calendar. Example: {coverageGaps.Order(StringComparer.Ordinal).First()}.");
        AddRunWarnings(warnings, results.Select(window => window.Test), storedDividends);
        return new StrategyBuilderWalkForwardResponse(
            validation,
            request.Objective,
            results,
            tested.Length > 0 ? tested.Sum(window => window.Test!.Summary!.NetPnl) : null,
            contributions.Length > 0 ? contributions.Sum(window => window.Test!.RuleContribution!.Value) : null,
            closed,
            closed > 0 ? (double)wins / closed : null,
            trainMean,
            testMean,
            warnings)
        { Diagnostics = diagnostics };
    }

    /// <summary>Reruns the backtest at each slippage level and finds where the edge runs out.</summary>
    public async Task<StrategyBuilderCostSensitivityResponse> CostSensitivityAsync(
        StrategyBuilderCostSensitivityRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (validation, error) = await CheckAsync(request.Backtest, StrategyBuilderObjective.RuleContribution, ct).ConfigureAwait(false);
        if (error is not null)
            return new StrategyBuilderCostSensitivityResponse(validation, Error: error);

        var levels = (request.SlippageBasisPoints is { Count: > 0 } supplied ? supplied : DefaultSlippageLadder)
            .Distinct().Order().ToArray();
        if (levels.Length > MaxCostLevels)
            return new StrategyBuilderCostSensitivityResponse(validation, Error: $"At most {MaxCostLevels} slippage levels can be tested at once.");
        if (levels.Any(level => level is < 0m or > 1_000m))
            return new StrategyBuilderCostSensitivityResponse(validation, Error: "Slippage must be between 0 and 1000 basis points.");

        // No cost level reports a benchmark, so none of their runs measures one.
        var (backtest, storedDividends) = await backtests.FreezeStoredDividendsAsync(request.Backtest! with { BenchmarkSymbol = null }, ct).ConfigureAwait(false);
        var runs = new StrategyBuilderCostRun[levels.Length];
        var studyInputs = StrategyBuilderBacktestService.ShareStoredBars(backtest);
        await Parallel.ForEachAsync(
            Enumerable.Range(0, levels.Length),
            new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = ct },
            async (index, token) =>
            {
                var run = await RunOneAsync(
                    backtest with { SlippageBasisPoints = levels[index] },
                    new Dictionary<string, double>(), StrategyBuilderObjective.RuleContribution, studyInputs, token).ConfigureAwait(false);
                runs[index] = new StrategyBuilderCostRun(levels[index], run);
            }).ConfigureAwait(false);

        var warnings = new List<string>();
        var scored = runs.Where(run => run.Run.Objective is not null).ToArray();
        decimal? breakeven = null;
        if (scored.Length == 0)
        {
            warnings.Add(runs.FirstOrDefault(run => run.Run.Error is not null)?.Run.Error ?? "No level produced a result.");
        }
        else if (scored[0].Run.Objective <= 0d)
        {
            warnings.Add($"The result is already at or below zero at the cheapest level tested ({scored[0].SlippageBasisPoints} bp), so cost is not what holds it back.");
        }
        else
        {
            for (var i = 1; i < scored.Length && breakeven is null; i++)
            {
                var (before, after) = (scored[i - 1], scored[i]);
                if (after.Run.Objective > 0d)
                    continue;

                var fraction = before.Run.Objective!.Value / (before.Run.Objective.Value - after.Run.Objective!.Value);
                breakeven = Math.Round(
                    before.SlippageBasisPoints + (decimal)fraction * (after.SlippageBasisPoints - before.SlippageBasisPoints), 1);
            }

            if (breakeven is null)
                warnings.Add($"The result stays positive up to the most expensive level tested ({scored[^1].SlippageBasisPoints} bp).");
        }

        warnings.Add("Slippage is charged on every fill as a fraction of price. Read it as half the quoted bid-ask spread plus any impact; daily bars carry no quotes to measure it from.");
        AddRunWarnings(warnings, runs.Select(run => run.Run), storedDividends);
        return new StrategyBuilderCostSensitivityResponse(validation, runs, breakeven, warnings);
    }

    private async Task<(StrategyBuilderValidation Validation, string? Error)> CheckAsync(
        StrategyBuilderBacktestRequest? backtest, StrategyBuilderObjective objective, CancellationToken ct)
    {
        if (backtest?.Definition is null)
            return (new StrategyBuilderValidation(false, []), "A backtest request with a strategy definition is required.");
        if (!Enum.IsDefined(objective))
            return (new StrategyBuilderValidation(false, []), "Unknown objective.");

        var validation = await backtests.ValidateAsync(backtest.Definition, backtest.To, ct).ConfigureAwait(false);
        if (!validation.IsRunnable)
            return (validation, "The definition has errors and cannot be run.");
        // Checked as a single run checks it; each study then removes the benchmark before it runs.
        return (validation, StrategyBuilderBacktestService.BenchmarkError(backtest.BenchmarkSymbol));
    }

    /// <summary>
    /// The backtest each combination of a sweep runs, in grid order: the request's definition with
    /// that combination's values in place. Null when the sweep would be refused before running.
    /// </summary>
    internal static IReadOnlyList<StrategyBuilderBacktestRequest>? VariantRequests(StrategyBuilderSweepRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Backtest?.Definition is not { } definition)
            return null;
        var (grid, error) = BuildGrid(definition, request.Parameters);
        return error is null ? [.. grid.Select(parameters => request.Backtest with { Definition = Merge(definition, parameters) })] : null;
    }

    private static StrategyDefinition Merge(StrategyDefinition definition, IReadOnlyDictionary<string, double> parameters)
    {
        if (parameters.Count == 0)
            return definition;
        var merged = new Dictionary<string, double>(definition.Parameters);
        foreach (var (name, value) in parameters)
            merged[name] = value;
        return definition with { Parameters = merged };
    }

    /// <summary>Every combination of the ranges, or the single empty combination when none are given.</summary>
    private static (IReadOnlyList<IReadOnlyDictionary<string, double>> Grid, string? Error) BuildGrid(
        StrategyDefinition definition, IReadOnlyList<StrategyBuilderParameterRange>? ranges)
    {
        var grid = new List<IReadOnlyDictionary<string, double>> { new Dictionary<string, double>() };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var range in ranges ?? [])
        {
            if (range is null || string.IsNullOrWhiteSpace(range.Name) || !definition.Parameters.ContainsKey(range.Name))
            {
                return ([], $"'{range?.Name}' is not a parameter of the definition. Its parameters are: " +
                    $"{(definition.Parameters.Count > 0 ? string.Join(", ", definition.Parameters.Keys.Order(StringComparer.Ordinal)) : "none")}.");
            }

            if (!seen.Add(range.Name))
                return ([], $"Parameter '{range.Name}' is listed more than once.");

            var values = (range.Values ?? []).Distinct().ToArray();
            if (values.Length == 0 || values.Any(value => !double.IsFinite(value)))
                return ([], $"Parameter '{range.Name}' needs at least one value, and every value must be a finite number.");
            if ((long)grid.Count * values.Length > MaxCombinations)
                return ([], $"The ranges make more than {MaxCombinations} combinations. Use fewer values.");

            grid =
            [
                .. grid.SelectMany(combination => values.Select(value =>
                    (IReadOnlyDictionary<string, double>)new Dictionary<string, double>(combination) { [range.Name] = value }))
            ];
        }

        return (grid, null);
    }

    private async Task<IReadOnlyList<StrategyBuilderResearchRun>> RunGridAsync(
        StrategyBuilderBacktestRequest backtest,
        IReadOnlyList<IReadOnlyDictionary<string, double>> grid,
        StrategyBuilderObjective objective,
        StudyReplayInputs studyInputs,
        CancellationToken ct,
        Action? onRunFinished = null)
    {
        var runs = new StrategyBuilderResearchRun[grid.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, grid.Count),
            // Sealed replays take an exclusive partition read lease, as in the provider study.
            new ParallelOptions { MaxDegreeOfParallelism = string.IsNullOrWhiteSpace(backtest.WorkingSetId) ? Concurrency : 1, CancellationToken = ct },
            async (index, token) =>
            {
                runs[index] = await RunOneAsync(backtest, grid[index], objective, studyInputs, token).ConfigureAwait(false);
                onRunFinished?.Invoke();
            })
            .ConfigureAwait(false);
        return runs;
    }

    private async Task<StrategyBuilderResearchRun> RunOneAsync(
        StrategyBuilderBacktestRequest backtest,
        IReadOnlyDictionary<string, double> parameters,
        StrategyBuilderObjective objective,
        StudyReplayInputs studyInputs,
        CancellationToken ct)
    {
        var definition = Merge(backtest.Definition!, parameters);
        var response = await backtests.RunAsync(backtest with { Definition = definition }, studyInputs, ct).ConfigureAwait(false);
        if (response.Summary is not { } summary)
            return new StrategyBuilderResearchRun(parameters, Error: Failure(response));

        if (StrategyBuilderEconomicEvidence.QualificationGap(definition, response.EconomicInputs) is { } gap)
            return new StrategyBuilderResearchRun(parameters, Error: gap);

        return Score(parameters, response, summary, objective) with { WorkingSet = response.WorkingSet, DataSources = response.DataSources };
    }

    /// <summary>Turns one finished backtest into a study row scored by <paramref name="objective"/>.</summary>
    internal static StrategyBuilderResearchRun Score(
        IReadOnlyDictionary<string, double> parameters,
        StrategyBuilderBacktestResponse response,
        StrategyBuilderBacktestSummary summary,
        StrategyBuilderObjective objective)
    {
        var contribution = response.Attribution?.RuleContribution;
        var statistics = response.TradeStatistics;
        var runWarnings = new List<string>(response.DataQuality?.Warnings ?? []);

        // Net P&L stands in for the rules' contribution only when there are no trade rules to
        // contribute. With rules and no attribution the baseline run failed, and total P&L must
        // not be ranked against other runs' incremental P&L.
        var baselineFailed = contribution is null && response.SignalBreakdown is { Count: > 0 };
        if (baselineFailed)
            runWarnings.Add(BaselineFailed);
        double? score = objective switch
        {
            StrategyBuilderObjective.RuleContribution => baselineFailed ? null : (double)(contribution ?? summary.NetPnl),
            StrategyBuilderObjective.NetPnl => (double)summary.NetPnl,
            StrategyBuilderObjective.TotalReturn => (double)summary.TotalReturn,
            StrategyBuilderObjective.SharpeRatio => summary.SharpeRatio,
            StrategyBuilderObjective.ClosedTradePnl => (double)(statistics?.TotalRelativePnl ?? 0m),
            StrategyBuilderObjective.WinRate => statistics?.WinRate,
            StrategyBuilderObjective.ReturnOverDrawdown =>
                summary.MaxDrawdownPercent > 0m ? (double)(summary.TotalReturn / summary.MaxDrawdownPercent) : null,
            _ => null
        };
        return new StrategyBuilderResearchRun(
            parameters, score is { } finite && double.IsFinite(finite) ? finite : null, summary, contribution, statistics,
            ReturnStatistics: DescribeReturns(response.Equity ?? []),
            Warnings: runWarnings.Count > 0 ? runWarnings : null)
        {
            Returns = DatedReturns(response.Equity ?? [])
        };
    }

    internal const string BaselineFailed =
        "The rules-off baseline run failed, so what this run's rules contributed is unknown and it is not ranked by it.";

    /// <summary>
    /// Adds to a study's warnings whatever qualified its runs, each distinct finding once, and
    /// which symbols took their dividends from an imported history.
    /// </summary>
    private static void AddRunWarnings(
        List<string> warnings, IEnumerable<StrategyBuilderResearchRun?> runs, IReadOnlyList<string> storedDividendSymbols)
    {
        if (storedDividendSymbols.Count > 0)
        {
            warnings.Add(
                $"Dividends for {string.Join(", ", storedDividendSymbols)} came from the imported dividend history as it stood when the study started; every run used the same payments.");
        }

        foreach (var warning in runs.SelectMany(run => run?.Warnings ?? []).Distinct(StringComparer.Ordinal))
            warnings.Add(warning);
    }

    /// <summary>
    /// Statistics of the run's weekday returns: over the rules-off baseline when every day has
    /// one, so that a base holding's own return is not credited to the rules, otherwise in total.
    /// </summary>
    internal static StrategyBuilderReturnStatistics? DescribeReturns(IReadOnlyList<StrategyBuilderEquityPoint> equity)
    {
        var own = SelectionBiasStatistics.WeekdayReturns(equity.Select(point => (point.Date, point.Equity)));
        if (equity.Count == 0 || equity.Any(point => point.BaselineEquity is null))
            return SelectionBiasStatistics.Describe(own);

        var baseline = SelectionBiasStatistics.WeekdayReturns(equity.Select(point => (point.Date, point.BaselineEquity!.Value)));
        if (own.Count == 0 || baseline.Count != own.Count)
            return null;
        return SelectionBiasStatistics.Describe([.. own.Zip(baseline, (run, off) => run - off)]) is { } statistics
            ? statistics with { Basis = StrategyBuilderReturnBasis.OverBaseline }
            : null;
    }

    /// <summary>
    /// The returns <see cref="DescribeReturns"/> measures, each dated by the weekday close it ends
    /// at: over the rules-off baseline when every day has one, otherwise in total.
    /// </summary>
    /// <returns>Null when there are no returns or a close is not positive.</returns>
    internal static StrategyBuilderDatedReturns? DatedReturns(IReadOnlyList<StrategyBuilderEquityPoint> equity)
    {
        var weekdays = equity
            .Where(point => point.Date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            .OrderBy(point => point.Date)
            .ToArray();
        if (weekdays.Length < 2 || weekdays.Any(point => point.Equity <= 0m))
            return null;

        // The same basis choice as DescribeReturns: over the baseline only when every point has one.
        var overBaseline = equity.All(point => point.BaselineEquity is not null);
        if (overBaseline && weekdays.Any(point => point.BaselineEquity <= 0m))
            return null;

        var dates = new DateOnly[weekdays.Length - 1];
        var values = new double[weekdays.Length - 1];
        for (var i = 1; i < weekdays.Length; i++)
        {
            dates[i - 1] = weekdays[i].Date;
            var own = (double)weekdays[i].Equity / (double)weekdays[i - 1].Equity - 1d;
            values[i - 1] = overBaseline
                ? own - ((double)weekdays[i].BaselineEquity!.Value / (double)weekdays[i - 1].BaselineEquity!.Value - 1d)
                : own;
        }

        return new StrategyBuilderDatedReturns(dates, values, overBaseline ? StrategyBuilderReturnBasis.OverBaseline : StrategyBuilderReturnBasis.Total);
    }

    /// <summary>The first error finding of a refused run, joined to its error text.</summary>
    internal static string Failure(StrategyBuilderBacktestResponse response)
    {
        var finding = response.Validation.Diagnostics.FirstOrDefault(d => d.Severity == StrategyDiagnosticSeverity.Error);
        return finding is null ? response.Error ?? "The run produced no result." : $"{response.Error} {finding.Message}";
    }

    /// <summary>Index of the highest objective; the earliest wins a tie so results are repeatable.</summary>
    private static int? Best(IReadOnlyList<StrategyBuilderResearchRun> runs, bool requireTradingDays = false)
    {
        int? best = null;
        for (var i = 0; i < runs.Count; i++)
        {
            if (requireTradingDays && runs[i].Summary is not { TradingDays: > 0 })
                continue;
            if (runs[i].Objective is { } score && (best is null || score > runs[best.Value].Objective))
                best = i;
        }

        return best;
    }
}
