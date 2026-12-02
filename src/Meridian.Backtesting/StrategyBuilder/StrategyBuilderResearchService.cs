using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Backtesting.WalkForward;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>
/// Studies built from repeated backtests of one strategy definition: a sweep over its
/// parameters, a walk-forward test of how well chosen parameters hold up on later data, and a
/// rerun at rising trading costs.
/// </summary>
/// <remarks>
/// Every run goes through <see cref="StrategyBuilderBacktestService"/>, so each has the same
/// baseline, trade ledger and data checks as a single backtest. Like that service this is
/// research only: nothing is stored and no authority to trade is granted.
/// </remarks>
public sealed class StrategyBuilderResearchService(StrategyBuilderBacktestService backtests)
{
    /// <summary>Most parameter combinations one sweep or one training period may hold.</summary>
    public const int MaxCombinations = 200;

    /// <summary>Most backtests one walk-forward study may run.</summary>
    public const int MaxWalkForwardRuns = 1_000;

    /// <summary>Most slippage levels in one cost study.</summary>
    public const int MaxCostLevels = 12;

    private static readonly decimal[] DefaultSlippageLadder = [0m, 2m, 5m, 10m, 20m, 50m];
    private static readonly int Concurrency = Math.Clamp(Environment.ProcessorCount - 1, 1, 4);

    /// <summary>Runs the definition across every combination of the listed parameter values.</summary>
    public async Task<StrategyBuilderSweepResponse> SweepAsync(StrategyBuilderSweepRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (validation, error) = await CheckAsync(request.Backtest, request.Objective, ct).ConfigureAwait(false);
        if (error is not null)
            return new StrategyBuilderSweepResponse(validation, request.Objective, Error: error);

        var (grid, gridError) = BuildGrid(request.Backtest!.Definition!, request.Parameters);
        if (gridError is not null)
            return new StrategyBuilderSweepResponse(validation, request.Objective, Error: gridError);

        var runs = await RunGridAsync(request.Backtest, grid, request.Objective, ct).ConfigureAwait(false);
        var best = Best(runs);
        var warnings = new List<string>();
        if (best is null)
            warnings.Add("No combination produced a result to rank.");
        else if (grid.Count > 1)
            warnings.Add("The best combination was chosen on the same data it is scored on. Use a walk-forward study to see whether the choice holds up on later data.");
        return new StrategyBuilderSweepResponse(validation, request.Objective, runs, best, warnings);
    }

    /// <summary>Chooses parameters on each training period and scores them on the period after it.</summary>
    public async Task<StrategyBuilderWalkForwardResponse> WalkForwardAsync(
        StrategyBuilderWalkForwardRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (validation, error) = await CheckAsync(request.Backtest, request.Objective, ct).ConfigureAwait(false);
        if (error is not null)
            return new StrategyBuilderWalkForwardResponse(validation, request.Objective, Error: error);

        var backtest = request.Backtest!;
        var (grid, gridError) = BuildGrid(backtest.Definition!, request.Parameters);
        if (gridError is not null)
            return new StrategyBuilderWalkForwardResponse(validation, request.Objective, Error: gridError);
        if (request.TrainingDays < 1 || request.TestDays < 1 || request.StepDays < 0)
            return new StrategyBuilderWalkForwardResponse(validation, request.Objective, Error: "Training and test periods must be at least one day, and the step cannot be negative.");
        if (request.StepDays > 0 && request.StepDays < request.TestDays)
            return new StrategyBuilderWalkForwardResponse(validation, request.Objective, Error: "A step shorter than the test period would make test periods overlap and count days twice.");
        if (backtest.To < backtest.From)
            return new StrategyBuilderWalkForwardResponse(validation, request.Objective, Error: "The end date is before the start date.");

        var windows = WalkForwardService.BuildWindows(
            backtest.From, backtest.To, request.TrainingDays, request.TestDays, request.StepDays, request.AnchoredTraining);
        if (windows.Count == 0)
            return new StrategyBuilderWalkForwardResponse(validation, request.Objective, Error: "The window is too short for one training period followed by a test period.");
        if ((long)windows.Count * (grid.Count + 1) > MaxWalkForwardRuns)
        {
            return new StrategyBuilderWalkForwardResponse(validation, request.Objective, Error:
                $"{windows.Count} windows of {grid.Count} combinations would need {(long)windows.Count * (grid.Count + 1)} backtests; the limit is {MaxWalkForwardRuns}. Use fewer values, longer test periods or a shorter span.");
        }

        var results = new List<StrategyBuilderWalkForwardWindow>(windows.Count);
        foreach (var window in windows)
        {
            ct.ThrowIfCancellationRequested();
            var training = await RunGridAsync(
                backtest with { From = window.TrainFrom, To = window.TrainTo }, grid, request.Objective, ct).ConfigureAwait(false);
            var failed = training.Count(run => run.Summary is null);
            var record = new StrategyBuilderWalkForwardWindow(
                window.Index, window.TrainFrom, window.TrainTo, window.TestFrom, window.TestTo, TrainRunsFailed: failed);
            if (Best(training) is not { } bestIndex)
            {
                results.Add(record with
                {
                    Error = training.FirstOrDefault(run => run.Error is not null)?.Error
                        ?? "No combination could be scored on the training period."
                });
                continue;
            }

            var chosen = training[bestIndex];
            var test = await RunOneAsync(
                backtest with { From = window.TestFrom, To = window.TestTo }, chosen.Parameters, request.Objective, ct).ConfigureAwait(false);
            results.Add(record with
            {
                SelectedParameters = chosen.Parameters,
                TrainObjective = chosen.Objective,
                Test = test,
                Error = test.Error
            });
        }

        var tested = results.Where(window => window.Test?.Summary is not null).ToArray();
        var closed = tested.Sum(window => window.Test!.TradeStatistics?.ClosedTrades ?? 0);
        var wins = tested.Sum(window => window.Test!.TradeStatistics?.Wins ?? 0);
        var contributions = tested.Where(window => window.Test!.RuleContribution is not null).ToArray();
        var warnings = new List<string>
        {
            "Each period starts cold: positions are established afresh and rolling series need their lookback before they can signal, so short periods understate how often the rules trade."
        };
        if (tested.Length < results.Count)
            warnings.Add($"{results.Count - tested.Length} of {results.Count} windows produced no test result and are left out of the totals.");

        return new StrategyBuilderWalkForwardResponse(
            validation,
            request.Objective,
            results,
            tested.Length > 0 ? tested.Sum(window => window.Test!.Summary!.NetPnl) : null,
            contributions.Length > 0 ? contributions.Sum(window => window.Test!.RuleContribution!.Value) : null,
            closed,
            closed > 0 ? (double)wins / closed : null,
            Mean(tested.Select(window => window.TrainObjective)),
            Mean(tested.Select(window => window.Test!.Objective)),
            warnings);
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

        var backtest = request.Backtest!;
        var runs = new StrategyBuilderCostRun[levels.Length];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, levels.Length),
            new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = ct },
            async (index, token) =>
            {
                var run = await RunOneAsync(
                    backtest with { SlippageBasisPoints = levels[index] },
                    new Dictionary<string, double>(), StrategyBuilderObjective.RuleContribution, token).ConfigureAwait(false);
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
        return (validation, validation.IsRunnable ? null : "The definition has errors and cannot be run.");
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
        CancellationToken ct)
    {
        var runs = new StrategyBuilderResearchRun[grid.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, grid.Count),
            new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = ct },
            async (index, token) => runs[index] = await RunOneAsync(backtest, grid[index], objective, token).ConfigureAwait(false))
            .ConfigureAwait(false);
        return runs;
    }

    private async Task<StrategyBuilderResearchRun> RunOneAsync(
        StrategyBuilderBacktestRequest backtest,
        IReadOnlyDictionary<string, double> parameters,
        StrategyBuilderObjective objective,
        CancellationToken ct)
    {
        var definition = backtest.Definition!;
        if (parameters.Count > 0)
        {
            var merged = new Dictionary<string, double>(definition.Parameters);
            foreach (var (name, value) in parameters)
                merged[name] = value;
            definition = definition with { Parameters = merged };
        }

        var response = await backtests.RunAsync(backtest with { Definition = definition }, ct).ConfigureAwait(false);
        if (response.Summary is not { } summary)
        {
            var finding = response.Validation.Diagnostics.FirstOrDefault(d => d.Severity == StrategyDiagnosticSeverity.Error);
            return new StrategyBuilderResearchRun(
                parameters, Error: finding is null ? response.Error ?? "The run produced no result." : $"{response.Error} {finding.Message}");
        }

        var contribution = response.Attribution?.RuleContribution;
        var statistics = response.TradeStatistics;
        double? score = objective switch
        {
            StrategyBuilderObjective.RuleContribution => (double)(contribution ?? summary.NetPnl),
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
            parameters, score is { } finite && double.IsFinite(finite) ? finite : null, summary, contribution, statistics);
    }

    /// <summary>Index of the highest objective; the earliest wins a tie so results are repeatable.</summary>
    private static int? Best(IReadOnlyList<StrategyBuilderResearchRun> runs)
    {
        int? best = null;
        for (var i = 0; i < runs.Count; i++)
        {
            if (runs[i].Objective is { } score && (best is null || score > runs[best.Value].Objective))
                best = i;
        }

        return best;
    }

    private static double? Mean(IEnumerable<double?> values)
    {
        var present = values.Where(value => value is not null).Select(value => value!.Value).ToArray();
        return present.Length > 0 ? present.Average() : null;
    }
}
