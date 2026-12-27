using System.Globalization;
using Meridian.FSharp.Risk;
using Meridian.Backtesting.Sdk;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Live;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;
using Tokens = Meridian.Contracts.Workstation.StrategyRunPortfolioStudyTokens;

namespace Meridian.Backtesting.RunStudies;

/// <summary>
/// Reads several retained runs as one portfolio over the dates they share: combined value and
/// drawdown, how the runs' daily returns moved together, how much cash they drew on the same
/// dates, and which symbols more than one of them held.
/// </summary>
/// <remarks>
/// Arithmetic over daily values the runs already retained, reached through the caller's scope. It
/// simulates nothing, retains nothing, reserves no cash and creates no order, and it is not an
/// input to promotion or to any risk control. The Strategy Builder combination study re-runs
/// builder definitions; this reads registered-strategy, paper and live runs as they were retained.
/// </remarks>
public sealed class StrategyRunPortfolioStudyService(StrategyRunReadService readService)
{
    /// <summary>Compatibility overload. The scoped reader owns the repository used for authorization.</summary>
    public StrategyRunPortfolioStudyService(IStrategyRepository repository, StrategyRunReadService readService)
        : this(readService) => ArgumentNullException.ThrowIfNull(repository);

    public const int MinimumRuns = 2;
    public const int MaximumRuns = 8;

    /// <summary>Shared returns below which a correlation is shown as a small sample.</summary>
    public const int MinimumSharedReturns = 20;

    /// <summary>Most symbol overlaps listed; the count is always complete.</summary>
    public const int MaximumSymbolOverlaps = 25;

    public const string Method =
        "The shared window runs from the latest first date to the earliest last date of the runs' retained daily " +
        "values. On a date in the window where a run has no value of its own, its previous value is carried and " +
        "counted. Returns and drawdowns are measured from each value on the first shared date, so that date's own " +
        "change is not included. A run given an allocation has every value multiplied by allocation / retained " +
        "starting capital: this assumes the run would have behaved in proportion, which ignores minimum lots, " +
        "fixed fees and market capacity. Correlation is Pearson correlation of returns between successive dates " +
        "on which both runs have their own value, and is shown as a small sample below 20 such returns. Risk " +
        "share is each run's share of the variance of the combined daily return. Cash drawn is a run's starting " +
        "capital less its retained cash balance; it rises with purchases, realised losses and borrowing. Symbol " +
        "overlap compares retained day-end holdings by symbol text. The result without a run adds the other runs " +
        "over the same dates, exactly as retained: they are not given its capital or its share of cash. Nothing here is simulated again, and no " +
        "figure is a forecast or a statistical test. The empirical fifth percentile uses unadjusted combined " +
        "value changes between adjacent grid dates only when every run has its own value and the common reporting " +
        "currency at both endpoints and the previous combined value is positive. Intervals can have different lengths; they are not daily or " +
        "annualized returns, cash-flow adjusted, VaR, or a trading or risk control.";

    /// <summary>
    /// Studies the named runs. Returns null when any of them is not visible to <paramref name="scope"/>.
    /// </summary>
    /// <exception cref="ArgumentException">The request names fewer than two or more than eight distinct runs, or carries an invalid allocation or shared cash.</exception>
    public async Task<StrategyRunPortfolioStudyDto?> StudyAsync(
        StrategyRunPortfolioStudyRequest request,
        StrategyRunReadScope scope,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(scope);

        var runIds = (request.RunIds ?? [])
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Select(static id => id.Trim())
            .ToArray();
        if (runIds.Distinct(StringComparer.Ordinal).Count() != runIds.Length)
            throw new ArgumentException("Each run can be named once.", nameof(request));
        if (runIds.Length is < MinimumRuns or > MaximumRuns)
            throw new ArgumentException($"Name between {MinimumRuns} and {MaximumRuns} runs.", nameof(request));
        if (request.SharedCash is < 0m)
            throw new ArgumentException("Shared cash cannot be negative.", nameof(request));

        var allocations = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var allocation in request.Allocations ?? [])
        {
            var id = allocation?.RunId?.Trim();
            if (allocation is null || string.IsNullOrEmpty(id) || !runIds.Contains(id, StringComparer.Ordinal))
                throw new ArgumentException("An allocation names a run that is not in the study.", nameof(request));
            if (allocation.Capital <= 0m)
                throw new ArgumentException($"The allocation for run '{id}' must be greater than zero.", nameof(request));
            if (!allocations.TryAdd(id, allocation.Capital))
                throw new ArgumentException($"Run '{id}' has more than one allocation.", nameof(request));
        }

        var runs = new List<StrategyRunEntry>(runIds.Length);
        foreach (var runId in runIds)
        {
            var run = await readService.GetAuthorizedRunAsync(runId, scope, ct).ConfigureAwait(false);
            if (run is null)
                return null;
            runs.Add(run);
        }

        var sides = runs.Select(run => ReadSide(run, allocations.GetValueOrDefault(run.RunId))).ToArray();
        if (sides.Any(static side => !side.Usable))
        {
            var missing = sides.Where(static side => !side.Usable).Select(static side => side.Run.RunId).ToArray();
            return Unstudied(Tokens.StatusResultUnavailable,
                $"{missing.Length} of {sides.Length} run(s) retained no usable daily values, so nothing was combined: " +
                $"{string.Join(", ", missing)}. Remove them, or choose runs that retained their daily values.",
                sides, currency: null);
        }

        var currencies = sides
            .Select(static side => side.Currency)
            .Where(static currency => currency is not null)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (currencies.Length > 1)
        {
            return Unstudied(Tokens.StatusMixedCurrency,
                $"The runs report in different currencies ({string.Join(", ", currencies)}). Amounts in different " +
                "currencies are not added, and no conversion is applied.",
                sides, currency: null);
        }

        var currency = sides.All(static side => side.Currency is not null) ? currencies[0] : null;
        var from = sides.Max(static side => side.Observations[0].Date);
        var to = sides.Min(static side => side.Observations[^1].Date);
        var grid = from > to
            ? []
            : sides
                .SelectMany(static side => side.Observations.Select(static observation => observation.Date))
                .Where(date => date >= from && date <= to)
                .Distinct()
                .Order()
                .ToArray();
        if (grid.Length < 2)
        {
            return Unstudied(Tokens.StatusNoCommonWindow,
                "The runs' retained dates share fewer than two dates, so there is no period over which to add them.",
                sides, currency);
        }

        return Study(sides, grid, currency, request.SharedCash);
    }

    private static StrategyRunPortfolioStudyDto Study(Side[] sides, DateOnly[] grid, string? currency, decimal? sharedCash)
    {
        var count = sides.Length;
        var values = new decimal[count][];
        var drawn = new decimal[count][];
        var own = new bool[count][];
        var currencies = new string?[count][];
        var holdings = new IReadOnlyDictionary<string, decimal>[count][];
        for (var s = 0; s < count; s++)
            (values[s], drawn[s], own[s], currencies[s], holdings[s]) = Project(sides[s], grid);

        var combined = new decimal[grid.Length];
        for (var t = 0; t < grid.Length; t++)
            combined[t] = values.Sum(series => series[t]);

        var riskShares = PortfolioStudyStatistics.RiskShares(values);
        var cashReadable = sides.All(static side => side.CashReadable);
        var members = new StrategyRunPortfolioMemberDto[count];
        for (var s = 0; s < count; s++)
        {
            var side = sides[s];
            var series = values[s];
            var (drawdownAmount, drawdownFraction) = PortfolioStudyStatistics.MaxDrawdown(series[0], series);
            var peakIndex = cashReadable ? IndexOfMax(drawn[s]) : -1;
            members[s] = new StrategyRunPortfolioMemberDto(
                side.Run.RunId,
                side.Run.StrategyId,
                side.Run.StrategyName,
                side.Run.RunType.ToString(),
                side.Run.StrategyArtifactId,
                Usable: true,
                side.Detail,
                side.Observations[0].Date,
                side.Observations[^1].Date,
                side.RetainedCapital,
                side.StudyCapital,
                side.Scale,
                own[s].Count(static held => held),
                own[s].Count(static held => !held),
                series[0],
                series[^1],
                series[0] > 0m ? series[^1] / series[0] - 1m : null,
                drawdownAmount,
                (decimal)drawdownFraction,
                Volatility(series),
                combined[0] > 0m ? series[0] / combined[0] : null,
                riskShares is null || !double.IsFinite(riskShares[s]) ? null : riskShares[s],
                peakIndex < 0 ? null : drawn[s][peakIndex],
                peakIndex < 0 ? null : grid[peakIndex])
            {
                Without = Without(s, values, combined, drawn, cashReadable, sharedCash)
            };
        }

        var (combinedDrawdown, combinedDrawdownFraction) = PortfolioStudyStatistics.MaxDrawdown(combined[0], combined);
        var worst = 1;
        for (var t = 2; t < grid.Length; t++)
        {
            if (combined[t] - combined[t - 1] < combined[worst] - combined[worst - 1])
                worst = t;
        }

        var combinedDto = new StrategyRunPortfolioCombinedDto(
            combined[0],
            combined[^1],
            combined[^1] - combined[0],
            combined[0] > 0m ? combined[^1] / combined[0] - 1m : null,
            combinedDrawdown,
            (decimal)combinedDrawdownFraction,
            members.Sum(static member => member.MaxDrawdownAmount ?? 0m),
            Volatility(combined),
            grid[worst],
            combined[worst] - combined[worst - 1]);

        var pairs = new List<StrategyRunPortfolioPairDto>();
        for (var a = 0; a < count; a++)
        {
            for (var b = a + 1; b < count; b++)
                pairs.Add(Pair(sides[a].Run.RunId, sides[b].Run.RunId, values[a], values[b], own[a], own[b]));
        }

        var overlaps = SymbolOverlaps(sides, grid, holdings);
        var cash = Cash(sides, grid, drawn, cashReadable, sharedCash);
        var equity = grid
            .Select((date, t) => new StrategyRunPortfolioEquityPointDto(date, combined[t], values.Select(series => series[t]).ToArray()))
            .ToArray();

        return new StrategyRunPortfolioStudyDto(
            Tokens.StatusStudied,
            Summarize(combinedDto, pairs, cash, overlaps.Count, grid),
            currency,
            grid[0],
            grid[^1],
            grid.Length,
            members,
            combinedDto,
            pairs,
            cash,
            overlaps.Count,
            overlaps.Take(MaximumSymbolOverlaps).ToArray(),
            equity,
            Notes(sides, members, currency, riskShares is null),
            Method)
        {
            EmpiricalTail = EmpiricalTail(grid, combined, own, currencies, currency)
        };
    }

    private static StrategyRunPortfolioWithoutDto Without(
        int left, decimal[][] values, decimal[] combined, decimal[][] drawn, bool cashReadable, decimal? sharedCash)
    {
        var rest = combined.Select((total, t) => total - values[left][t]).ToArray();
        var cash = cashReadable
            ? combined.Select((_, t) => drawn.Where((_, s) => s != left).Sum(series => series[t])).ToArray()
            : null;
        return new StrategyRunPortfolioWithoutDto(
            rest[^1] - rest[0],
            PortfolioStudyStatistics.MaxDrawdown(rest[0], rest).Amount,
            cash?.Max(),
            sharedCash is { } shared ? cash?.Count(value => value > shared) : null);
    }

    private static StrategyRunPortfolioTailDto EmpiricalTail(
        DateOnly[] grid, decimal[] combined, bool[][] own, string?[][] currencies, string? currency)
    {
        var observations = new List<double>(grid.Length - 1);
        var currencyExcluded = 0;
        int? minDays = null;
        int? maxDays = null;
        for (var t = 1; t < grid.Length; t++)
        {
            if (combined[t - 1] <= 0m || own.Any(series => !series[t - 1] || !series[t]))
                continue;
            if (currency is null || currencies.Any(series => series[t - 1] != currency || series[t] != currency))
            {
                currencyExcluded++;
                continue;
            }

            // Subtract in decimal first to preserve small changes; decimal subtraction can overflow
            // for opposite-signed extremes, in which case double has ample range for decimal values.
            double change;
            try
            {
                change = (double)(combined[t] - combined[t - 1]);
            }
            catch (OverflowException)
            {
                change = (double)combined[t] - (double)combined[t - 1];
            }
            var value = change / (double)combined[t - 1];
            if (!double.IsFinite(value))
                continue;

            observations.Add(value);
            var days = grid[t].DayNumber - grid[t - 1].DayNumber;
            minDays = Math.Min(minDays ?? days, days);
            maxDays = Math.Max(maxDays ?? days, days);
        }

        var count = observations.Count;
        var reading = count < 20 ? Tokens.ReadingUnavailable
            : count < 100 ? Tokens.ReadingSmallSample : Tokens.ReadingMeasured;
        var quantile = count < 20 ? (double?)null
            : PortfolioRisk.Historical(observations, 0.95m).LowerReturnQuantile;
        return new StrategyRunPortfolioTailDto(reading, quantile, count, grid.Length - 1 - count, minDays, maxDays)
        {
            CurrencyExcludedCount = currencyExcluded
        };
    }

    /// <summary>Puts one run on the study's dates, carrying its previous retained value where it has none.</summary>
    private static (decimal[] Values, decimal[] Drawn, bool[] Own, string?[] Currencies, IReadOnlyDictionary<string, decimal>[] Holdings) Project(
        Side side,
        DateOnly[] grid)
    {
        var values = new decimal[grid.Length];
        var drawn = new decimal[grid.Length];
        var own = new bool[grid.Length];
        var currencies = new string?[grid.Length];
        var holdings = new IReadOnlyDictionary<string, decimal>[grid.Length];
        var index = 0;
        for (var t = 0; t < grid.Length; t++)
        {
            // The window opens on or after every run's first date, so a value at or before the
            // date always exists.
            while (index + 1 < side.Observations.Count && side.Observations[index + 1].Date <= grid[t])
                index++;
            var observation = side.Observations[index];
            own[t] = observation.Date == grid[t];
            currencies[t] = observation.Currency;
            values[t] = observation.Equity * side.Scale;
            drawn[t] = (side.RetainedCapital - observation.Cash) * side.Scale;
            holdings[t] = observation.Holdings;
        }

        return (values, drawn, own, currencies, holdings);
    }

    private static StrategyRunPortfolioPairDto Pair(
        string firstId,
        string secondId,
        decimal[] first,
        decimal[] second,
        bool[] firstOwn,
        bool[] secondOwn)
    {
        var firstReturns = new List<double>();
        var secondReturns = new List<double>();
        var bothFell = 0;
        var previous = -1;
        for (var t = 0; t < first.Length; t++)
        {
            if (!firstOwn[t] || !secondOwn[t])
                continue;
            if (previous >= 0 && first[previous] > 0m && second[previous] > 0m)
            {
                var a = first[t] / first[previous] - 1m;
                var b = second[t] / second[previous] - 1m;
                firstReturns.Add((double)a);
                secondReturns.Add((double)b);
                if (a < 0m && b < 0m)
                    bothFell++;
            }

            previous = t;
        }

        var correlation = PortfolioStudyStatistics.Correlation(firstReturns, secondReturns);
        var reading = correlation is null
            ? Tokens.ReadingUnavailable
            : firstReturns.Count < MinimumSharedReturns ? Tokens.ReadingSmallSample : Tokens.ReadingMeasured;
        return new StrategyRunPortfolioPairDto(firstId, secondId, firstReturns.Count, correlation, bothFell, reading);
    }

    private static StrategyRunPortfolioCashDto Cash(
        Side[] sides,
        DateOnly[] grid,
        decimal[][] drawn,
        bool cashReadable,
        decimal? sharedCash)
    {
        var totalCapital = sides.Sum(static side => side.StudyCapital);
        if (!cashReadable)
        {
            var unread = sides.Where(static side => !side.CashReadable).Select(static side => side.Run.RunId);
            return new StrategyRunPortfolioCashDto(
                Tokens.ReadingUnavailable,
                "Cash is not read for a run whose value includes a separately modelled option layer, because its " +
                $"retained cash covers the underlying account only: {string.Join(", ", unread)}.",
                totalCapital, null, null, null, sharedCash, null, null, null);
        }

        var combined = new decimal[grid.Length];
        for (var t = 0; t < grid.Length; t++)
            combined[t] = drawn.Sum(series => series[t]);
        var peak = IndexOfMax(combined);
        var sumOfPeaks = drawn.Sum(static series => series.Max());

        int? datesOver = null;
        DateOnly? firstOver = null;
        decimal? shortfall = null;
        var detail =
            $"Together the runs drew at most {Money(combined[peak])} on {Date(grid[peak])}, against {Money(sumOfPeaks)} " +
            "if every run's own peak had fallen on one date.";
        if (sharedCash is { } shared)
        {
            datesOver = combined.Count(value => value > shared);
            shortfall = Math.Max(0m, combined[peak] - shared);
            for (var t = 0; t < grid.Length && firstOver is null; t++)
            {
                if (combined[t] > shared)
                    firstOver = grid[t];
            }

            detail += datesOver == 0
                ? $" Shared cash of {Money(shared)} covered every one of the {grid.Length} date(s)."
                : $" Shared cash of {Money(shared)} was exceeded on {datesOver} of {grid.Length} date(s), first on " +
                  $"{Date(firstOver!.Value)}, by at most {Money(shortfall.Value)}. On those dates the runs could not all " +
                  "have traded as retained.";
        }

        return new StrategyRunPortfolioCashDto(
            Tokens.ReadingMeasured, detail, totalCapital, combined[peak], grid[peak], sumOfPeaks,
            sharedCash, datesOver, firstOver, shortfall);
    }

    private static List<StrategyRunPortfolioSymbolOverlapDto> SymbolOverlaps(
        Side[] sides,
        DateOnly[] grid,
        IReadOnlyDictionary<string, decimal>[][] holdings)
    {
        var overlaps = new Dictionary<string, (HashSet<int> Runs, int Together, int Opposed, DateOnly First, DateOnly Last)>(StringComparer.Ordinal);
        var holders = new Dictionary<string, List<(int Run, decimal Quantity)>>(StringComparer.Ordinal);
        for (var t = 0; t < grid.Length; t++)
        {
            holders.Clear();
            for (var s = 0; s < sides.Length; s++)
            {
                foreach (var (symbol, quantity) in holdings[s][t])
                {
                    if (!holders.TryGetValue(symbol, out var list))
                        holders[symbol] = list = [];
                    list.Add((s, quantity));
                }
            }

            foreach (var (symbol, list) in holders)
            {
                if (list.Count < 2)
                    continue;
                var entry = overlaps.TryGetValue(symbol, out var existing)
                    ? existing
                    : (Runs: new HashSet<int>(), Together: 0, Opposed: 0, First: grid[t], Last: grid[t]);
                foreach (var (run, _) in list)
                    entry.Runs.Add(run);
                var opposed = list.Any(static holder => holder.Quantity > 0m) && list.Any(static holder => holder.Quantity < 0m);
                overlaps[symbol] = (entry.Runs, entry.Together + 1, entry.Opposed + (opposed ? 1 : 0), entry.First, grid[t]);
            }
        }

        return
        [
            .. overlaps
                .OrderByDescending(static pair => pair.Value.Together)
                .ThenBy(static pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new StrategyRunPortfolioSymbolOverlapDto(
                    pair.Key,
                    pair.Value.Runs.Order().Select(run => sides[run].Run.RunId).ToArray(),
                    pair.Value.Together,
                    pair.Value.Opposed,
                    pair.Value.First,
                    pair.Value.Last))
        ];
    }

    private static string Summarize(
        StrategyRunPortfolioCombinedDto combined,
        List<StrategyRunPortfolioPairDto> pairs,
        StrategyRunPortfolioCashDto cash,
        int overlapCount,
        DateOnly[] grid)
    {
        var parts = new List<string>
        {
            $"Over {grid.Length} shared date(s) from {Date(grid[0])} to {Date(grid[^1])} the runs together fell at most " +
            $"{Money(combined.MaxDrawdownAmount)} from a high, against {Money(combined.SumOfRunMaxDrawdowns)} if each " +
            "run's largest fall had coincided."
        };

        var measured = pairs.Where(static pair => pair.Reading == Tokens.ReadingMeasured).ToArray();
        if (measured.Length > 0)
        {
            var highest = measured.MaxBy(static pair => pair.Correlation!.Value)!;
            parts.Add(
                $"The most closely related pair is {highest.FirstRunId} and {highest.SecondRunId}, with a correlation of " +
                $"{highest.Correlation!.Value.ToString("0.00", CultureInfo.InvariantCulture)} over {highest.SharedReturns} shared return(s).");
        }
        else
        {
            parts.Add($"No pair has {MinimumSharedReturns} shared returns, so no correlation is relied on.");
        }

        if (cash.DatesOverSharedCash is > 0)
            parts.Add($"The runs together drew more than the shared cash on {cash.DatesOverSharedCash} date(s).");
        if (overlapCount > 0)
            parts.Add($"{overlapCount} symbol(s) were held by more than one run on the same date.");
        return string.Join(" ", parts);
    }

    private static string[] Notes(
        Side[] sides,
        StrategyRunPortfolioMemberDto[] members,
        string? currency,
        bool riskSharesUnavailable)
    {
        var notes = new List<string>();
        if (currency is null)
        {
            notes.Add(
                "At least one run retained no reporting currency. The amounts are added as retained; check that the " +
                "runs report in one currency before relying on them.");
        }

        var modes = sides.Select(static side => side.Run.RunType).Distinct().ToArray();
        if (modes.Length > 1)
        {
            notes.Add(
                "The study mixes simulated and deployed runs (" + string.Join(", ", modes.Order()) + "). A backtest's " +
                "values are simulated fills; a paper or live run's are what its engine recorded.");
        }

        var scaled = sides.Where(static side => side.Scale != 1m).Select(static side => side.Run.RunId).ToArray();
        if (scaled.Length > 0)
        {
            notes.Add(
                $"Scaled to an allocation, in proportion, without a new simulation: {string.Join(", ", scaled)}. " +
                "A real run at that capital can differ.");
        }

        var carried = members.Where(static member => member.CarriedDates > 0).ToArray();
        if (carried.Length > 0)
        {
            notes.Add(
                "A previous value was carried on dates a run has no value for: " +
                string.Join(", ", carried.Select(static member => $"{member.RunId} ({member.CarriedDates})")) + ". " +
                "Carried dates show no change for that run and are left out of its correlations.");
        }

        foreach (var group in sides.GroupBy(static side => side.Run.StrategyId, StringComparer.Ordinal).Where(static group => group.Count() > 1))
        {
            notes.Add(
                $"{group.Count()} runs are of one strategy ({group.Key}). Variants of one strategy usually move together; " +
                "adding them is not diversification across strategies.");
        }

        if (riskSharesUnavailable)
            notes.Add("Risk shares are unavailable: the combined value did not vary, was not positive, or has fewer than three dates.");

        notes.Add(
            "The runs are added as they were retained. Had they shared one account, orders in the same symbol would " +
            "have interacted, and risk limits and available cash would have applied to the total.");
        return [.. notes];
    }

    private static Side ReadSide(StrategyRunEntry run, decimal allocation)
    {
        if (run.Metrics is not { Metrics: { } metrics } result)
        {
            return Side.Unusable(run, run.EndedAt is null
                ? "This run has not retained a result yet."
                : "This run retained no result.");
        }

        var coveredCall = result.CoveredCallPerformance;
        if (coveredCall is null && run.RunType == RunType.Backtest && IsCoveredCallStrategy(run.StrategyId))
        {
            // A Covered Call backtest retained before the option layer was kept values the
            // underlying account only. Adding it would present part of the strategy as all of it.
            return Side.Unusable(run,
                "This Covered Call run retained the underlying account only, without its option layer, so its " +
                "values are not the strategy's.");
        }

        if (result.EngineMetadata?.CoverageWarnings?.Contains(LiveRunCoverage.AccountObservationWarning, StringComparer.Ordinal) == true)
        {
            // The engine captured the run's financial account, not the run. Two such runs on one
            // account would add the same cash and value twice.
            return Side.Unusable(run,
                "This run's cash and value were captured from its whole financial account, with no amount " +
                "attributed to the run, so they cannot be added to another run's.");
        }

        var snapshots = (result.Snapshots ?? [])
            .GroupBy(static snapshot => snapshot.Date)
            .Select(static group => group.Last())
            .OrderBy(static snapshot => snapshot.Date)
            .ToArray();
        Observation[] observations;
        if (coveredCall is not null)
        {
            // As the equity curve reads it: the option layer supplies the value, the underlying
            // account supplies the holdings.
            var byDate = snapshots.ToDictionary(static snapshot => snapshot.Date);
            observations =
            [
                .. coveredCall.EquityCurve
                    .Where(point => byDate.ContainsKey(point.Date))
                    .GroupBy(static point => point.Date)
                    .Select(static group => group.Last())
                    .OrderBy(static point => point.Date)
                    .Select(point => new Observation(point.Date, point.Equity, byDate[point.Date].Cash,
                        NormalizeCurrency(byDate[point.Date].FunctionalCurrency), Holdings(byDate[point.Date])))
            ];
        }
        else
        {
            observations = [.. snapshots.Select(static snapshot => new Observation(snapshot.Date, snapshot.TotalEquity, snapshot.Cash,
                NormalizeCurrency(snapshot.FunctionalCurrency), Holdings(snapshot)))];
        }

        if (observations.Length == 0)
        {
            return Side.Unusable(run, run.HasSummaryOnlyResult || run.RunType == RunType.Backtest
                ? "This run retained totals only, with no daily values to add."
                : "This run retained no daily values.");
        }

        if (metrics.InitialCapital <= 0m)
            return Side.Unusable(run, "This run retained no positive starting capital, so it cannot be weighted.");

        var studyCapital = allocation > 0m ? allocation : metrics.InitialCapital;
        var currency = snapshots
            .Select(static snapshot => snapshot.FunctionalCurrency)
            .LastOrDefault(static value => !string.IsNullOrWhiteSpace(value))
            ?.Trim()
            .ToUpperInvariant();
        return new Side(
            run,
            Usable: true,
            allocation > 0m && allocation != metrics.InitialCapital
                ? $"Read at an allocation of {Money(allocation)} in place of the {Money(metrics.InitialCapital)} it ran with."
                : "Read with the capital it ran with.",
            observations,
            metrics.InitialCapital,
            studyCapital,
            studyCapital / metrics.InitialCapital,
            currency,
            CashReadable: coveredCall is null);
    }

    // Same identifiers StrategyRunReadService uses for its legacy Covered Call warning.
    private static bool IsCoveredCallStrategy(string strategyId) =>
        string.Equals(strategyId, "covered-call-overwrite", StringComparison.Ordinal) ||
        (strategyId?.StartsWith("covered-call-overwrite:", StringComparison.Ordinal) ?? false);

    private static IReadOnlyDictionary<string, decimal> Holdings(PortfolioSnapshot snapshot)
    {
        var holdings = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var position in (snapshot.Positions ?? new Dictionary<string, Position>()).Values)
        {
            if (position is null || string.IsNullOrWhiteSpace(position.Symbol) || position.ExactQuantity == 0m)
                continue;
            var symbol = position.Symbol.Trim().ToUpperInvariant();
            holdings[symbol] = holdings.GetValueOrDefault(symbol) + position.ExactQuantity;
        }

        return holdings;
    }

    private static StrategyRunPortfolioStudyDto Unstudied(string status, string summary, Side[] sides, string? currency) =>
        new(status, summary, currency, null, null, 0,
            [.. sides.Select(static side => new StrategyRunPortfolioMemberDto(
                side.Run.RunId,
                side.Run.StrategyId,
                side.Run.StrategyName,
                side.Run.RunType.ToString(),
                side.Run.StrategyArtifactId,
                side.Usable,
                side.Detail,
                side.Usable ? side.Observations[0].Date : null,
                side.Usable ? side.Observations[^1].Date : null,
                side.Usable ? side.RetainedCapital : null,
                side.Usable ? side.StudyCapital : null,
                side.Usable ? side.Scale : null,
                0, 0, null, null, null, null, null, null, null, null, null, null))],
            null, [], null, 0, [], [], [], Method);

    private static double? Volatility(decimal[] series)
    {
        var returns = new List<double>(series.Length);
        for (var t = 1; t < series.Length; t++)
        {
            if (series[t - 1] <= 0m)
                return null;
            returns.Add((double)(series[t] / series[t - 1] - 1m));
        }

        return PortfolioStudyStatistics.StandardDeviation(returns);
    }

    /// <summary>Index of the largest value; the earliest wins a tie so the answer is repeatable.</summary>
    private static int IndexOfMax(decimal[] values)
    {
        var best = 0;
        for (var i = 1; i < values.Length; i++)
        {
            if (values[i] > values[best])
                best = i;
        }

        return best;
    }

    private static string Money(decimal value) => value.ToString("#,##0.00", CultureInfo.InvariantCulture);

    private static string Date(DateOnly value) => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string? NormalizeCurrency(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToUpperInvariant();

    private sealed record Observation(DateOnly Date, decimal Equity, decimal Cash, string? Currency, IReadOnlyDictionary<string, decimal> Holdings);

    private sealed record Side(
        StrategyRunEntry Run,
        bool Usable,
        string Detail,
        IReadOnlyList<Observation> Observations,
        decimal RetainedCapital,
        decimal StudyCapital,
        decimal Scale,
        string? Currency,
        bool CashReadable)
    {
        public static Side Unusable(StrategyRunEntry run, string detail) =>
            new(run, false, detail, [], 0m, 0m, 1m, null, true);
    }
}
