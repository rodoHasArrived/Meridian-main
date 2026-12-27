using System.Globalization;
using Meridian.Backtesting.Engine;

namespace Meridian.Backtesting.StrategyBuilder;

// Which disputed days changed the result: the base source's run repeated with one disputed day at
// a time read from the other source, and once with all of them.
public sealed partial class StrategyBuilderResearchService
{
    /// <summary>Most disputed days one study re-runs. More are refused: testing some would hide the rest.</summary>
    public const int MaxDecisiveDays = 30;

    /// <summary>
    /// Runs the backtest on each of two sources, then re-runs the first once per day on which their
    /// closes are disputed, reading only that day from the second. The part of the difference the
    /// disputed days do not explain is reported beside them.
    /// </summary>
    public async Task<StrategyBuilderDecisiveDaysResponse> DecisiveDaysAsync(
        StrategyBuilderDecisiveDaysRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var tolerance = request.PriceToleranceBasisPoints;
        var (validation, error) = await CheckAsync(request.Backtest, StrategyBuilderObjective.RuleContribution, ct).ConfigureAwait(false);
        StrategyBuilderDecisiveDaysResponse Refuse(string reason) => new(validation, tolerance, reason);
        if (error is not null)
            return Refuse(error);
        if (tolerance is < 0m or > 10_000m)
            return Refuse("The price tolerance must be between 0 and 10000 basis points.");
        if (string.IsNullOrWhiteSpace(request.BaseSource) || string.IsNullOrWhiteSpace(request.OtherSource))
            return Refuse("Name the source to start from and the source to take the disputed days from.");
        var baseSource = BacktestInputEvidence.SourceLabel(request.BaseSource);
        var otherSource = BacktestInputEvidence.SourceLabel(request.OtherSource);
        if (string.Equals(baseSource, otherSource, StringComparison.Ordinal))
            return Refuse("Name two different sources.");

        var (frozen, storedDividends) = await backtests.FreezeStoredDividendsAsync(request.Backtest! with { BenchmarkSymbol = null }, ct).ConfigureAwait(false);
        var backtest = frozen with { BarSources = [baseSource], IncludeDailySeries = true, RegimeSeries = null };
        var studyInputs = StrategyBuilderBacktestService.ShareStoredBars(backtest);

        var baseRun = await backtests.RunAsync(backtest, studyInputs, ct).ConfigureAwait(false);
        if (baseRun.Summary is not { } baseSummary)
            return Refuse(Failure(baseRun));
        var otherRun = await backtests.RunAsync(backtest with { BarSources = [otherSource] }, studyInputs, ct).ConfigureAwait(false);
        if (otherRun.Summary is not { } otherSummary)
            return Refuse(Failure(otherRun));

        if (baseRun.RepeatedSessions || otherRun.RepeatedSessions)
        {
            var names = string.Join(" and ", new[] { (baseRun, baseSource), (otherRun, otherSource) }
                .Where(pair => pair.Item1.RepeatedSessions).Select(pair => pair.Item2));
            return Refuse($"{names} holds more than one bar for the same instrument and day, so those days have no single price to replace. Remove the repeated bars, then run this again.");
        }

        var isSealed = !string.IsNullOrWhiteSpace(backtest.WorkingSetId);
        var dataset = baseRun.WorkingSet?.DatasetIdentity;
        bool SameDataset(StrategyBuilderBacktestResponse run) =>
            !isSealed || (!string.IsNullOrWhiteSpace(dataset) && string.Equals(run.WorkingSet?.DatasetIdentity, dataset, StringComparison.Ordinal));
        const string DatasetChanged = "The runs did not verify the same sealed dataset. Repeat the study on one working set.";
        if (!SameDataset(baseRun) || !SameDataset(otherRun))
            return Refuse(DatasetChanged);

        // A failed run verified nothing, so it says nothing about the dataset. The stored data is
        // checked again to tell a changed dataset from any other failure.
        async Task<string?> DatasetErrorAsync(params StrategyBuilderBacktestResponse[] runs)
        {
            if (runs.Any(run => run.Summary is not null && !SameDataset(run)))
                return DatasetChanged;
            return isSealed && runs.Any(run => run.Summary is null)
                && await backtests.SealedDataChangeAsync(backtest, ct).ConfigureAwait(false) is { } change
                ? $"{DatasetChanged} {change}"
                : null;
        }

        var adjusted = backtest.CorporateActions == StrategyBuilderCorporateActionSource.AdjustedPrices;

        var definition = backtest.Definition!;
        var closes = definition.Instruments
            .Where(instrument => !string.IsNullOrWhiteSpace(instrument.Alias))
            .Select(instrument => (
                instrument.Alias,
                Symbol: instrument.Symbol.Trim().ToUpperInvariant(),
                Base: Closes(baseRun.Daily, instrument.Alias),
                Other: Closes(otherRun.Daily, instrument.Alias)))
            .ToArray();
        var sharedDays = closes.SelectMany(row => row.Base.Keys.Where(row.Other.ContainsKey)).Distinct().ToArray();
        var oneSidedDays = closes.SelectMany(row => row.Base.Keys.Except(row.Other.Keys).Concat(row.Other.Keys.Except(row.Base.Keys))).Distinct().Count();
        var disputed = sharedDays
            .Order()
            .Select(date =>
            {
                var gaps = closes
                    .Where(row => row.Base.ContainsKey(date) && row.Other.ContainsKey(date))
                    .Select(row => (row.Alias, row.Symbol, Base: row.Base[date], Other: row.Other[date], Gap: CloseDifferenceBasisPoints(row.Base[date], row.Other[date])))
                    .Where(row => row.Gap > tolerance)
                    .ToArray();
                return (
                    Date: date,
                    Widest: gaps.Length > 0 ? gaps.Max(row => row.Gap) : 0m,
                    Prices: (IReadOnlyList<StrategyBuilderDisputedClose>)[.. gaps.Select(row => new StrategyBuilderDisputedClose(
                        row.Alias, row.Symbol, row.Base, row.Other, Math.Round(row.Gap, 2)))]);
            })
            .Where(day => day.Prices.Count > 0)
            .ToArray();

        var difference = otherSummary.NetPnl - baseSummary.NetPnl;
        var found = new StrategyBuilderDecisiveDaysResponse(validation, tolerance)
        {
            BaseSource = baseSource,
            OtherSource = otherSource,
            DisputedDays = disputed.Length,
            SharedDays = sharedDays.Length,
            OneSidedDays = oneSidedDays,
            BaseNetPnl = baseSummary.NetPnl,
            OtherNetPnl = otherSummary.NetPnl,
            TotalDifference = difference,
            DatasetIdentity = dataset
        };

        if (disputed.Length > MaxDecisiveDays)
        {
            // A day is disputed when its gap is above the tolerance, so a tolerance at or above the
            // first gap over the limit leaves the limit or fewer, ties included.
            var enough = Math.Ceiling(disputed.Select(day => day.Widest).OrderDescending().ElementAt(MaxDecisiveDays) * 100m) / 100m;
            decimal? suggestion = enough <= 10_000m ? enough : null;
            return found with
            {
                ToleranceForLimit = suggestion,
                Error = string.Create(CultureInfo.InvariantCulture,
                    $"{disputed.Length} days are disputed at {tolerance:0.########} bp. At most {MaxDecisiveDays} can be tested. ")
                    + (suggestion is { } value
                        ? string.Create(CultureInfo.InvariantCulture, $"At {value:0.##} bp, {MaxDecisiveDays} or fewer remain. ")
                        : "No allowed tolerance leaves few enough. ")
                    + "Many disputed days can mean the sources adjust prices differently."
            };
        }

        // Every instrument both sources priced that day is replaced, because the question is about
        // the source for that day. An instrument only the base source priced keeps its bar.
        async Task<(StrategyBuilderBacktestResponse Run, string? Error)> ReplaceAsync(IReadOnlyCollection<DateOnly> days, CancellationToken token)
        {
            var covered = days
                .SelectMany(date => closes.Where(row => row.Base.ContainsKey(date) && row.Other.ContainsKey(date)).Select(row => (row.Alias, row.Symbol, Date: date, Close: row.Other[date])))
                .ToArray();
            var substitution = new BarSourceSubstitution(otherSource, covered.Select(row => (row.Symbol, row.Date)).ToHashSet());
            var run = await backtests.RunAsync(backtest, studyInputs.Substituting(substitution), token).ConfigureAwait(false);
            if (run.Summary is null)
                return (run, Failure(run));
            // An unreplaced day would read as a day that did not matter. The run reads the other
            // source on the covered days only, one bar each, so its bar count shows they were read.
            var replaced = covered
                .GroupBy(row => row.Symbol, StringComparer.Ordinal)
                .All(group => (run.DataSources ?? [])
                    .Where(row => row.Source == otherSource && string.Equals(row.Symbol, group.Key, StringComparison.OrdinalIgnoreCase))
                    .Sum(row => row.Bars) == group.Select(row => row.Date).Distinct().Count());
            // Adjusted closes are not comparable: each run's dividend factors come from its own bars.
            if (replaced && !adjusted)
            {
                var read = covered.Select(row => row.Alias).Distinct().ToDictionary(alias => alias, alias => Closes(run.Daily, alias), StringComparer.Ordinal);
                replaced = covered.All(row => read[row.Alias].TryGetValue(row.Date, out var close) && close == row.Close);
            }

            return replaced
                ? (run, null)
                : (run, $"The run did not read {otherSource}'s close, so this day was not tested.");
        }

        StrategyBuilderBacktestResponse? together = null;
        string? togetherError = null;
        var results = new (StrategyBuilderBacktestResponse Run, string? Error)[disputed.Length];
        if (disputed.Length > 0)
        {
            (together, togetherError) = await ReplaceAsync([.. disputed.Select(day => day.Date)], ct).ConfigureAwait(false);
            if (await DatasetErrorAsync(together).ConfigureAwait(false) is { } changed)
                return Refuse(changed);
        }

        if (disputed.Length == 1)
        {
            results[0] = (together!, togetherError);
        }
        else
        {
            await Parallel.ForEachAsync(
                Enumerable.Range(0, disputed.Length),
                // Sealed replays take an exclusive partition read lease, as in the source comparison.
                new ParallelOptions { MaxDegreeOfParallelism = isSealed ? 1 : Concurrency, CancellationToken = ct },
                async (index, token) => results[index] = await ReplaceAsync([disputed[index].Date], token).ConfigureAwait(false))
                .ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();
        if (await DatasetErrorAsync([.. results.Select(result => result.Run)]).ConfigureAwait(false) is { } datasetError)
            return Refuse(datasetError);

        StrategyBuilderProviderComparison AgainstBase(StrategyBuilderBacktestResponse run) =>
            Compare(baseSource, baseRun, otherSource, run, definition, tolerance, ct);
        var rows = new List<StrategyBuilderDecisiveDay>(disputed.Length);
        for (var index = 0; index < disputed.Length; index++)
        {
            var (run, runError) = results[index];
            if (runError is not null)
            {
                rows.Add(new StrategyBuilderDecisiveDay(disputed[index].Date, disputed[index].Prices, Error: runError));
                continue;
            }

            var comparison = AgainstBase(run);
            rows.Add(new StrategyBuilderDecisiveDay(
                disputed[index].Date, disputed[index].Prices, run.Summary!.NetPnl, run.Summary.NetPnl - baseSummary.NetPnl,
                comparison.Agreement, comparison.NetPnlSignDiffers));
        }

        var failed = rows.Count(row => row.Effect is null);
        decimal? sum = failed == rows.Count && failed > 0 ? null : rows.Sum(row => row.Effect ?? 0m);
        decimal? all = disputed.Length == 0 ? 0m : togetherError is null ? together!.Summary!.NetPnl - baseSummary.NetPnl : null;

        var warnings = new List<string>();
        if (disputed.Length * 2 > sharedDays.Length)
            warnings.Add($"More than half of the days both sources have are disputed ({disputed.Length} of {sharedDays.Length}). The sources may adjust prices differently. Replacing one day then adds a false price jump on that day.");
        if (adjusted && disputed.Length > 0)
            warnings.Add("Dividend adjustment uses the close before each ex-date. Replacing the day before an ex-date also changes every earlier price, and that counts in the day's effect.");
        if (oneSidedDays > 0)
            warnings.Add($"{oneSidedDays} days have a price from only one source. They are not tested.");
        if (backtest.WarmupFrom is { } warmup && warmup < backtest.From)
            warnings.Add("Warm-up days before the start date are not tested, even where their prices differ.");
        if (failed > 0)
            warnings.Add($"{failed} of {rows.Count} single-day runs failed. Their effect is unknown and is not separated from the days acting together.");
        if (togetherError is not null)
            warnings.Add($"The run with every disputed day replaced failed, so what the days do together is unknown: {togetherError}");
        AddRunWarnings(warnings, [], storedDividends);

        return found with
        {
            Days =
            [
                .. rows
                    .OrderBy(row => row.Effect is null)
                    .ThenByDescending(row => Math.Abs(row.Effect ?? 0m))
                    .ThenBy(row => row.Date)
            ],
            AllDaysEffect = all,
            AllDaysAgreement = together is not null && togetherError is null ? AgainstBase(together).Agreement : null,
            SumOfDayEffects = sum,
            ActingTogether = all - sum,
            OutsideDisputedDays = difference - all,
            Warnings = warnings
        };
    }
}
