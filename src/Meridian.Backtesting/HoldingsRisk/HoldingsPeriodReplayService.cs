using System.Globalization;
using System.Text;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.FSharp.Risk;
using LossTokens = Meridian.Contracts.Workstation.HoldingsLossStudyTokens;
using ScenarioTokens = Meridian.Contracts.Workstation.HoldingsScenarioTokens;
using Tokens = Meridian.Contracts.Workstation.HoldingsPeriodReplayTokens;

namespace Meridian.Backtesting.HoldingsRisk;

/// <summary>
/// Carries today's holdings, options included, through the price moves of a past period: where they
/// would end, how low they would go on the way, and which holdings were behind it. It can also look
/// through stored history for the stretch that would have cost today's holdings the most.
/// </summary>
/// <remarks>
/// <para>
/// Each holding starts at the value the portfolio page shows and moves by its own stored closes,
/// always measured from the period's first close, so a missing day never changes a later figure. A
/// holding whose history does not reach the period is left out by name unless the caller names a
/// stand-in; none is ever chosen for them.
/// </para>
/// <para>Options are repriced in full at every close, lose time as the period passes, and stop at their exercise value when they expire within it.</para>
/// <para>It grants no authority to trade. Keeping a result is <see cref="HoldingsReplayRecordService"/>'s work.</para>
/// </remarks>
public sealed partial class HoldingsPeriodReplayService(StrategyBuilderDiscoveryService bars, TimeProvider? clock = null)
{
    public const string ModelVersion = "holdings-period-replay/1";
    public const int MaximumHoldings = 500;
    public const int MaximumTrades = 20;
    public const int MaximumStandIns = 20;
    public const int MaximumPeriodDays = 1_500;
    public const int MinimumStretch = 2;
    public const int MaximumStretch = 252;
    public const int MinimumSearch = 20;
    public const int MaximumSearch = 2_520;

    /// <summary>Option values one replay may calculate. More would hold the host for several seconds.</summary>
    public const int MaximumOptionValues = 150_000;

    /// <summary>Calendar days a stored close may lie before the date asked for.</summary>
    public const int CloseGapDays = 7;

    private const decimal MaximumTradeQuantity = 1_000_000_000m;
    private const double CheckMove = 0.4;
    private const double SourceGap = 0.01;
    private const double LargestRatio = 10_000d;
    private const int WorstStretchCount = 5;
    private static readonly int Concurrency = Math.Clamp(Environment.ProcessorCount - 1, 1, 4);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>Why a request cannot be replayed, or null when it can.</summary>
    public static string? Validate(HoldingsPeriodReplayRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.StretchSessions is { } stretch)
        {
            if (request.From is not null || request.To is not null)
                return "Give either two dates or a length to look for, not both.";
            if (stretch is < MinimumStretch or > MaximumStretch)
                return $"The length to look for must be between {MinimumStretch} and {MaximumStretch} sessions.";
            if (request.SearchSessions is < MinimumSearch or > MaximumSearch)
                return $"Look through between {MinimumSearch} and {MaximumSearch} sessions.";
            if (request.SearchSessions < stretch)
                return "The history to look through must be at least as long as the stretch.";
        }
        else if (request.From is not { } from || request.To is not { } to)
        {
            return "Give the period's first and last date, or a length to look for.";
        }
        else if (from >= to)
        {
            return "The period must end after it starts.";
        }
        else if (to.DayNumber - from.DayNumber > MaximumPeriodDays)
        {
            return $"The period can be at most {MaximumPeriodDays:N0} days long.";
        }

        if (request.PriceBasis is not (LossTokens.BasisAdjusted or LossTokens.BasisAsTraded or LossTokens.BasisAsStored))
            return $"The price basis must be {LossTokens.BasisAdjusted}, {LossTokens.BasisAsTraded} or {LossTokens.BasisAsStored}.";
        if (request.VolatilityChangePoints is < -100m or > 200m)
            return "The volatility change must be between -100 and +200 points.";
        if (request.OptionRatePercent is < -5m or > 25m)
            return "The interest rate for options must be between -5% and 25%.";
        if (request.OptionDividendYieldPercent is < 0m or > 25m)
            return "The dividend yield for options must be between 0% and 25%.";

        var standIns = request.StandIns ?? [];
        if (standIns.Count > MaximumStandIns)
            return $"Name at most {MaximumStandIns} stand-ins.";
        if (standIns.Any(static item => item is null || string.IsNullOrWhiteSpace(item.Symbol) || string.IsNullOrWhiteSpace(item.MovesLike)))
            return "Each stand-in needs the symbol it replaces and the symbol to read.";
        var pairs = standIns.Select(static item => (Symbol: HoldingPricing.Normalise(item.Symbol), MovesLike: HoldingPricing.Normalise(item.MovesLike))).ToArray();
        if (pairs.Any(static pair => HoldingPricing.OptionSymbol().IsMatch(pair.Symbol) || HoldingPricing.OptionSymbol().IsMatch(pair.MovesLike)))
            return "A stand-in replaces a share, fund, coin or what an option follows, not an option.";
        if (pairs.Any(static pair => pair.Symbol == pair.MovesLike))
            return "A symbol cannot stand in for itself.";
        if (pairs.Select(static pair => pair.Symbol).Distinct(StringComparer.Ordinal).Count() != pairs.Length)
            return "Give each symbol one stand-in.";

        var trades = request.Trades ?? [];
        if (trades.Count > MaximumTrades)
            return $"Try at most {MaximumTrades} trades at once.";
        if (trades.Any(static trade => trade is null || string.IsNullOrWhiteSpace(trade.Symbol) || trade.Quantity == 0m))
            return "Each trade needs a symbol and a quantity other than zero.";
        if (trades.Any(static trade => Math.Abs(trade.Quantity) > MaximumTradeQuantity))
            return "A trade's quantity is too large to value.";
        if (trades.Select(static trade => HoldingPricing.Normalise(trade.Symbol)).Distinct(StringComparer.Ordinal).Count() != trades.Count)
            return "Name each symbol once in the trades.";
        return null;
    }

    /// <summary>Replays <paramref name="request"/> on <paramref name="book"/>.</summary>
    /// <exception cref="ArgumentException">The request is not valid; see <see cref="Validate"/>.</exception>
    /// <exception cref="OperationCanceledException">The replay was cancelled; no partial result is returned.</exception>
    public async Task<HoldingsPeriodReplayDto> ReplayAsync(HoldingsScenarioBook book, HoldingsPeriodReplayRequest request, CancellationToken ct = default) =>
        (await ReplayAndCaptureAsync(book, request, ct).ConfigureAwait(false)).Result;

    /// <summary>The same, with the holdings, prices and closes it used. There is no baseline when no period was replayed.</summary>
    public async Task<(HoldingsPeriodReplayDto Result, HoldingsReplayBaseline? Baseline)> ReplayAndCaptureAsync(
        HoldingsScenarioBook book, HoldingsPeriodReplayRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(book);
        if (Validate(request) is { } invalid)
            throw new ArgumentException(invalid, nameof(request));

        request = request with
        {
            BarSource = string.IsNullOrWhiteSpace(request.BarSource) ? null : request.BarSource.Trim(),
            StandIns = [.. (request.StandIns ?? []).Select(static item => new HoldingsReplayStandInDto(HoldingPricing.Normalise(item.Symbol), HoldingPricing.Normalise(item.MovesLike)))],
            Trades = [.. (request.Trades ?? []).Select(static trade => trade with { Symbol = HoldingPricing.Normalise(trade.Symbol) })]
        };
        var inputs = ReplayInputs.Live(bars, book, _clock.GetUtcNow());
        var replayed = await RunAsync(inputs, request, ct).ConfigureAwait(false);
        return (replayed.Result, replayed.Closes is { } closes ? new HoldingsReplayBaseline(inputs.Scenario.Capture(), closes.Dates, closes.Symbols) : null);
    }

    /// <summary>A result with the priced lines behind it, and the closes it used when a period was replayed.</summary>
    private sealed record Replayed(HoldingsPeriodReplayDto Result, IReadOnlyList<PricedHolding> Lines, (DateOnly[] Dates, KeptCloses[] Symbols)? Closes);

    private static async Task<Replayed> RunAsync(ReplayInputs inputs, HoldingsPeriodReplayRequest request, CancellationToken ct)
    {
        var (book, now) = (inputs.Scenario.Book, inputs.Scenario.Now);
        var asOf = DateOnly.FromDateTime(now.UtcDateTime);
        var trades = request.Trades!.ToDictionary(static trade => trade.Symbol, static trade => trade.Quantity, StringComparer.Ordinal);
        var lines = HoldingPricing.Open(book, trades.Keys).ConvertAll(static line => new Line(line));

        HoldingsPeriodReplayDto Without(string summary) => new(
            Tokens.StatusUnavailable, summary, ModelVersion, now, book.Currency, book.PortfolioValue, request, null, null, 0, 0, null, null, null, null, [],
            [.. lines.Select(static line => ToDto(line))], null, [], [], [], null);

        Replayed Unreplayed(HoldingsPeriodReplayDto result) => new(result, [.. lines.Select(static line => line.Priced)], null);
        Replayed Nothing(string summary) => Unreplayed(Without(summary));

        if (lines.Count == 0)
            return Nothing("There are no holdings to replay in this scope.");
        if (lines.Count > MaximumHoldings)
            return Nothing($"{lines.Count} holdings exceed the limit of {MaximumHoldings} for one replay.");

        await HoldingPricing.PriceAsync([.. lines.Select(static line => line.Priced)], book, inputs.Scenario.References, now, request.OptionRatePercent, request.OptionDividendYieldPercent, ct).ConfigureAwait(false);
        foreach (var line in lines.Where(static line => line.Excluded is not null))
            line.LeftOut = Tokens.LeftOutPricing;

        var held = lines.Where(static line => line.Held).ToArray();
        bool NothingLeft() => held.Length > 0 ? held.All(static line => line.Excluded is not null) : lines.All(static line => line.Excluded is not null);
        if (NothingLeft())
            return Nothing("None of the holdings could be repriced. Each one's reason is listed.");
        var currencies = lines.Where(static line => line.Excluded is null).Select(static line => line.Priced.Currency).OfType<string>()
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (book.Currency is null && currencies.Length > 1)
            return Nothing($"The book does not state its currency and its holdings trade in {string.Join(" and ", currencies)}, so their changes cannot be added together.");

        // One series per symbol followed, however many holdings follow it.
        var standIns = request.StandIns!.ToDictionary(static item => item.Symbol, static item => item.MovesLike, StringComparer.Ordinal);
        var movers = new Dictionary<string, Mover>(StringComparer.Ordinal);
        foreach (var line in lines.Where(static line => line.Excluded is null))
        {
            line.StandIn = standIns.GetValueOrDefault(line.Priced.Underlying!);
            var symbol = line.StandIn ?? line.Priced.Underlying!;
            if (!movers.TryGetValue(symbol, out var mover))
                movers[symbol] = mover = new Mover(symbol);
            line.Mover = mover;
            mover.Shapes |= line.Held || held.Length == 0;
            mover.Followed |= line.StandIn is null;
        }

        await Parallel.ForEachAsync(movers.Values, new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = ct },
            async (mover, token) => await LoadAsync(inputs, mover, book.Currency ?? currencies.FirstOrDefault(), request, asOf, token).ConfigureAwait(false)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var window = inputs.Dates is { } pinned
            ? await FitAsync(inputs, [.. movers.Values], pinned, ct).ConfigureAwait(false)
            : await AlignAsync(inputs, [.. movers.Values], request, asOf, ct).ConfigureAwait(false);
        foreach (var line in lines.Where(static line => line.Excluded is null && line.Mover!.Excluded is not null))
        {
            line.LeftOut = Tokens.LeftOutHistory;
            line.Excluded = (line.StandIn is not null ? $"Its stand-in {line.StandIn}: " : line.Priced.IsOption ? $"What it follows, {line.Mover!.Symbol}: " : "") + line.Mover!.Excluded;
        }

        if (NothingLeft())
            return Nothing("None of the holdings has the stored history this period needs. Each one's reason is listed.");
        if (window.Dates.Length < 2)
            return Nothing("The holdings share fewer than two closes in this period.");

        var included = lines.Where(static line => line.Excluded is null).ToArray();
        foreach (var line in included)
            line.ProposedQuantity = line.Quantity;
        foreach (var (symbol, quantity) in trades)
        {
            if (included.FirstOrDefault(line => line.Symbol == symbol) is { } traded)
                traded.ProposedQuantity += quantity;
        }

        var refused = lines.Where(line => trades.ContainsKey(line.Symbol) && line.Excluded is not null).ToArray();
        var proposing = trades.Count > 0 && refused.Length == 0;
        if (held.Length == 0 && !proposing)
            return Unreplayed(Without("There are no holdings in this scope, and not every trade could be replayed.") with { ProposalUnavailable = Refused(refused) });
        var options = included.Count(static line => line.Priced.IsOption);
        var volatility = (double)request.VolatilityChangePoints / 100d;

        HoldingsReplaySearchDto? search = null;
        var (first, last) = (0, window.Dates.Length - 1);
        if (request.StretchSessions is { } length)
        {
            var stretches = Stretches(window, length);
            if (stretches.Length == 0)
                return Nothing($"The holdings share no {length}-session stretch in the {window.Calendar.Length} closes looked through.");
            if ((long)stretches.Length * options > MaximumOptionValues)
                return Nothing($"Looking through {stretches.Length:N0} stretches with {options} options is more than one search may calculate. Look through fewer sessions, or replay two dates.");
            var found = Search(window, stretches, included, volatility, held.Length > 0, proposing, book.PortfolioValue, length, ct);
            search = found.Search;
            if (found.Worst is not { } worst)
            {
                return Unreplayed(Without($"No {length}-session stretch between {search.From:yyyy-MM-dd} and {search.To:yyyy-MM-dd} would have lost money on {Scope(held)}.") with
                {
                    Status = held.Any(static line => line.Excluded is not null) ? Tokens.StatusPartial : Tokens.StatusReplayed,
                    CoveredGrossShare = Covered(held),
                    Search = search,
                    ProposalUnavailable = Refused(refused),
                    Checks = Checks(included, window, 0, window.Dates.Length - 1, request, volatility, search, asOf),
                    Limitations = Limitations(included, request)
                });
            }

            (first, last) = worst;
        }
        else if ((long)last * options > MaximumOptionValues)
        {
            return Nothing($"Repricing {options} options on {last:N0} days is more than one replay may calculate. Choose a shorter period.");
        }

        // Every unit is valued once per close and scaled by both sets of quantities.
        var steps = last - first;
        var changes = new decimal[included.Length][];
        Parallel.For(0, included.Length, new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = ct }, i =>
        {
            var path = new decimal[steps + 1];
            for (var t = 1; t <= steps; t++)
            {
                if ((t & 63) == 0)
                    ct.ThrowIfCancellationRequested();
                path[t] = UnitChange(included[i], window, first, first + t, volatility);
            }

            changes[i] = path;
        });
        decimal[] Total(Func<Line, decimal> quantity) =>
            [.. Enumerable.Range(0, steps + 1).Select(t => included.Select((line, i) => changes[i][t] * quantity(line)).Sum())];
        var current = Total(static line => line.Quantity);
        var proposed = proposing ? Total(static line => line.ProposedQuantity) : null;
        var dates = window.Dates[first..(last + 1)];
        var figures = Measure(current, dates, book.PortfolioValue);
        var low = figures.WorstDate is { } worstOn ? Array.IndexOf(dates, worstOn) : -1;

        var index = included.Select(static (line, i) => (line, i)).ToDictionary(static pair => pair.line, static pair => pair.i);
        var holdings = lines.Select(line =>
        {
            var dto = ToDto(line);
            if (!index.TryGetValue(line, out var i))
                return dto;
            var closes = window.Closes[line.Mover!];
            return dto with
            {
                PeriodReturn = closes[last] / closes[first] - 1d,
                ReturnAtWorst = low < 0 ? null : closes[first + low] / closes[first] - 1d,
                Change = Round(changes[i][steps] * line.Quantity),
                ChangeAtWorst = low < 0 ? null : Round(changes[i][low] * line.Quantity),
                ExpiresOn = line.Priced.IsOption && line.Priced.DaysLeft <= dates[^1].DayNumber - dates[0].DayNumber ? line.Priced.Expires : null,
                ProposedQuantity = trades.Count > 0 ? line.ProposedQuantity : null,
                ProposedChange = proposing ? Round(changes[i][steps] * line.ProposedQuantity) : null,
                SourceMoves = SourceMoves(line.Mover!, dates[0], dates[^1])
            };
        }).ToArray();

        // For the comparison of kept replays: what one unit does by the end, in the terms a scenario uses.
        foreach (var (line, i) in included.Select(static (line, i) => (line, i)))
        {
            var unit = changes[i][steps] / line.Priced.ValuePerQuote;
            line.Priced.Effects = new MoveEffects(unit, unit, 0m, 0m, 0m, 0m, unit);
        }

        var left = held.Count(static line => line.Excluded is not null);
        var result = new HoldingsPeriodReplayDto(
            left == 0 ? Tokens.StatusReplayed : Tokens.StatusPartial,
            Summarize(held.Length > 0 || proposed is null ? figures : Measure(proposed, dates, book.PortfolioValue), dates, request, book.Currency, held,
                held.Length > 0 && search is { Worst.Count: 0, WorstAfterTrades: not null } ? search : null),
            ModelVersion,
            now,
            book.Currency,
            book.PortfolioValue,
            request,
            dates[0],
            dates[^1],
            steps,
            window.Calendar.Count(date => date > dates[0] && date < dates[^1]) - (steps - 1),
            Covered(held),
            figures,
            proposed is null ? null : Measure(proposed, dates, book.PortfolioValue),
            Refused(refused),
            [.. dates.Select((date, t) => new HoldingsReplayPointDto(date, Round(current[t]), proposed is null ? null : Round(proposed[t])))],
            holdings,
            search,
            Checks(included, window, first, last, request, volatility, search, asOf),
            Methodology(options > 0, request),
            Limitations(included, request),
            Digest(lines, window, first, last, request, book));
        return new Replayed(result, [.. lines.Select(static line => line.Priced)], (dates,
        [
            .. movers.Values.OrderBy(static mover => mover.Symbol, StringComparer.Ordinal).Select(mover => window.Closes.TryGetValue(mover, out var closes)
                ? new KeptCloses(mover.Symbol, mover.Selected!.Source, mover.Selected.Basis.ToString(), closes[first..(last + 1)], null)
                : new KeptCloses(mover.Symbol, null, null, null, mover.Excluded))
        ]));
    }

    // ------------------------------------------------------------------ //
    //  History                                                             //
    // ------------------------------------------------------------------ //

    private static async Task LoadAsync(ReplayInputs inputs, Mover mover, string? currency, HoldingsPeriodReplayRequest request, DateOnly asOf, CancellationToken ct)
    {
        var card = await inputs.IdentifyAsync(mover.Symbol, asOf, ct).ConfigureAwait(false);
        mover.SecurityId = card?.SecurityId;
        if (currency is not null && card?.Currency is { } trades && !trades.Equals(currency, StringComparison.OrdinalIgnoreCase))
        {
            mover.Excluded = $"It trades in {trades.ToUpperInvariant()} and the book is in {currency}; its price moves leave out the exchange rate.";
            return;
        }

        var closes = await inputs.ReadClosesAsync(mover.Symbol, asOf, request, ct).ConfigureAwait(false);
        (mover.Sources, mover.Readings, mover.Selected, mover.Excluded) = (closes.Sources, closes.Readings, closes.Selected, closes.Problem);
    }

    /// <summary>
    /// Finds the closes every included symbol has. Only what holdings follow shapes them: a symbol that
    /// only a trade adds must fit, so trying a trade never moves the figures it is compared with.
    /// </summary>
    private static async Task<Window> AlignAsync(ReplayInputs inputs, IReadOnlyList<Mover> movers, HoldingsPeriodReplayRequest request, DateOnly asOf, CancellationToken ct)
    {
        var to = request.To is { } asked && asked < asOf ? asked : asOf;
        if (request.From is { } from)
        {
            foreach (var mover in movers.Where(static mover => mover.Excluded is null))
            {
                var dates = mover.Selected!.Prices.Keys;
                if (!dates.Any(date => date <= from && date >= from.AddDays(-CloseGapDays)))
                    mover.Excluded = dates.Min() > from ? $"Its stored closes start on {dates.Min():yyyy-MM-dd}, after the period does." : $"It has no stored close in the {CloseGapDays} days up to {from:yyyy-MM-dd}.";
                else if (!dates.Any(date => date <= to && date >= to.AddDays(-CloseGapDays)))
                    mover.Excluded = dates.Max() < to ? $"Its stored closes end on {dates.Max():yyyy-MM-dd}, before the period does." : $"It has no stored close in the {CloseGapDays} days up to {to:yyyy-MM-dd}.";
            }
        }

        while (true)
        {
            var shaping = movers.Where(static mover => mover.Shapes && mover.Excluded is null).ToArray();
            if (shaping.Length == 0)
                return Window.Empty;
            var calendar = Calendar(shaping, request, to);
            foreach (var mover in shaping)
            {
                var prices = mover.Selected!.Prices;
                var stored = calendar.Where(prices.ContainsKey).ToArray();
                if (calendar.Length < 2 || stored.Length < HoldingsLossStudyService.MinimumCoverage * calendar.Length)
                    mover.Excluded = $"It has a stored close on {stored.Length} of the {calendar.Length} dates used; {HoldingsLossStudyService.MinimumCoverage * 100d:0}% is needed.";
                else if (request.From is not null && (stored[0] != calendar[0] || stored[^1] != calendar[^1]))
                    mover.Excluded = $"It has no stored close on {(stored[0] != calendar[0] ? calendar[0] : calendar[^1]):yyyy-MM-dd}, where the period {(stored[0] != calendar[0] ? "starts" : "ends")}.";
                else if (stored.Max(date => prices[date]) / stored.Min(date => prices[date]) > LargestRatio)
                    mover.Excluded = "Its stored closes change by more than 10,000 times in the period, which is taken to be bad data.";
            }

            // Leaving one out can change which dates the others share.
            if (shaping.Any(static mover => mover.Excluded is not null))
                continue;
            var common = calendar.Where(date => shaping.All(mover => mover.Selected!.Prices.ContainsKey(date))).ToArray();
            if (common.Length < 2)
                return Window.Empty;
            foreach (var mover in shaping)
                await RefuseReusedTickerAsync(inputs, mover, common[0], ct).ConfigureAwait(false);
            if (shaping.Any(static mover => mover.Excluded is not null))
                continue;

            var used = new List<Mover>(shaping);
            foreach (var mover in movers.Where(static mover => !mover.Shapes && mover.Excluded is null))
            {
                var missing = common.Count(date => !mover.Selected!.Prices.ContainsKey(date));
                if (missing > 0 && common.Any(StoredCloses.IsWeekend) && !mover.Selected!.Prices.Keys.Any(StoredCloses.IsWeekend))
                    mover.Excluded = "It does not trade at weekends and the holdings do, so the two cannot be compared on the same dates.";
                else if (missing > 0)
                    mover.Excluded = $"It has no stored close on {missing} of the {common.Length} dates the holdings are replayed on.";
                else if (common.Max(date => mover.Selected!.Prices[date]) / common.Min(date => mover.Selected!.Prices[date]) > LargestRatio)
                    mover.Excluded = "Its stored closes change by more than 10,000 times in the period, which is taken to be bad data.";
                else
                    await RefuseReusedTickerAsync(inputs, mover, common[0], ct).ConfigureAwait(false);
                if (mover.Excluded is null)
                    used.Add(mover);
            }

            return new Window(calendar, common, used.ToDictionary(static mover => mover, mover => common.Select(date => mover.Selected!.Prices[date]).ToArray()));
        }
    }

    /// <summary>
    /// The window of a kept study: exactly its dates. A symbol without a close on each of them is left out
    /// by name, so what is held today can never move the period the two sides are compared over.
    /// </summary>
    private static async Task<Window> FitAsync(ReplayInputs inputs, IReadOnlyList<Mover> movers, DateOnly[] dates, CancellationToken ct)
    {
        foreach (var mover in movers.Where(static mover => mover.Excluded is null))
        {
            var prices = mover.Selected!.Prices;
            var stored = dates.Where(prices.ContainsKey).Select(date => prices[date]).ToArray();
            if (stored.Length < dates.Length && dates.Any(StoredCloses.IsWeekend) && !prices.Keys.Any(StoredCloses.IsWeekend))
                mover.Excluded = "It does not trade at weekends and the kept replay's dates include them, so it cannot be carried through the same dates.";
            else if (stored.Length < dates.Length)
                mover.Excluded = $"It has no stored close on {dates.Length - stored.Length} of the {dates.Length} dates the kept replay used.";
            else if (stored.Max() / stored.Min() > LargestRatio)
                mover.Excluded = "Its stored closes change by more than 10,000 times in the period, which is taken to be bad data.";
            // The kept closes of a symbol that only stands in are the series that was chosen, whatever its ticker names today.
            else if (mover.Followed || !inputs.HasKept(mover.Symbol))
                await RefuseReusedTickerAsync(inputs, mover, dates[0], ct).ConfigureAwait(false);
        }

        return new Window(dates, dates, movers.Where(static mover => mover.Excluded is null).ToDictionary(static mover => mover, mover => dates.Select(date => mover.Selected!.Prices[date]).ToArray()));
    }

    private static DateOnly[] Calendar(IReadOnlyList<Mover> movers, HoldingsPeriodReplayRequest request, DateOnly to)
    {
        if (request.From is not { } from)
            return [.. StoredCloses.Calendar([.. movers.Select(static mover => mover.Selected!.Prices)]).TakeLast(request.SearchSessions + 1)];
        var dates = StoredCloses.Calendar([.. movers.Select(mover =>
            mover.Selected!.Prices.Where(close => close.Key >= from.AddDays(-CloseGapDays) && close.Key <= to).ToDictionary())]).ToArray();
        var start = Array.FindLastIndex(dates, date => date <= from);
        return start < 0 ? [] : dates[start..];
    }

    private static async Task RefuseReusedTickerAsync(ReplayInputs inputs, Mover mover, DateOnly start, CancellationToken ct)
    {
        if (mover.SecurityId is not { } now)
            return;
        var then = (await inputs.IdentifyAsync(mover.Symbol, start, ct).ConfigureAwait(false))?.SecurityId;
        mover.Unidentified = then is null;
        if (then is not null && then != now)
            mover.Excluded = $"The ticker named a different security on {start:yyyy-MM-dd}, so its stored history is not this one's throughout.";
    }

    private static HoldingsReplaySourceMoveDto[] SourceMoves(Mover mover, DateOnly from, DateOnly to) => mover.Sources.Count < 2 ? [] :
    [
        .. mover.Readings.Select(reading => new HoldingsReplaySourceMoveDto(reading.Source, reading.Basis.ToString(),
            reading.Prices.TryGetValue(from, out var start) && reading.Prices.TryGetValue(to, out var end) ? end / start - 1d : null))
    ];

    // ------------------------------------------------------------------ //
    //  Figures                                                             //
    // ------------------------------------------------------------------ //

    /// <summary>Change in the money one unit is worth when the closes from <paramref name="start"/> to <paramref name="t"/> happen from today.</summary>
    private static decimal UnitChange(Line line, Window window, int start, int t, double volatility)
    {
        var closes = window.Closes[line.Mover!];
        var elapsed = window.Dates[t].DayNumber - window.Dates[start].DayNumber;
        var yearsLater = elapsed / HoldingPricing.DaysPerYear;
        var priced = t;
        if (line.Priced.IsOption && elapsed >= line.Priced.DaysLeft)
        {
            // An option that has run out is worth what it could be exercised for at its last close, not at a
            // later one. Days are counted whole, so the hour the replay runs at does not move that close.
            yearsLater = Math.Max(yearsLater, line.Priced.Years);
            while (priced > start && window.Dates[priced].DayNumber - window.Dates[start].DayNumber > line.Priced.DaysLeft)
                priced--;
        }

        var move = new HoldingMove((decimal)(closes[priced] / closes[start] - 1d), volatility, 0m, yearsLater);
        return HoldingScenarios.Change(line.Priced.Exposure!, line.Priced.UnitNow, move) * line.Priced.ValuePerQuote;
    }

    private static HoldingsReplayMeasureDto Measure(decimal[] path, DateOnly[] dates, decimal? portfolioValue)
    {
        decimal? Fraction(decimal change) => portfolioValue > 0m ? Math.Round(change / portfolioValue.Value, 6, MidpointRounding.AwayFromZero) : null;
        var (worst, high, fallFrom, fallTo) = (0, 0, 0, 0);
        for (var t = 1; t < path.Length; t++)
        {
            if (path[t] < path[worst])
                worst = t;
            if (path[t] > path[high])
                high = t;
            if (path[high] - path[t] > path[fallFrom] - path[fallTo])
                (fallFrom, fallTo) = (high, t);
        }

        var recovered = worst == 0 ? -1 : Array.FindIndex(path, worst, static change => change >= 0m);
        return new HoldingsReplayMeasureDto(
            Round(path[^1]), Fraction(path[^1]),
            Round(path[worst]), Fraction(path[worst]), worst == 0 ? null : dates[worst],
            Round(path[fallFrom] - path[fallTo]), fallTo == 0 ? null : dates[fallFrom], fallTo == 0 ? null : dates[fallTo],
            recovered < 0 ? null : dates[recovered]);
    }

    /// <summary>Every stretch of the wanted length that starts and ends on a close all symbols have.</summary>
    private static (int Start, int End)[] Stretches(Window window, int length)
    {
        var at = window.Dates.Select(static (date, i) => (date, i)).ToDictionary(static pair => pair.date, static pair => pair.i);
        return
        [
            .. Enumerable.Range(0, Math.Max(0, window.Calendar.Length - length))
                .Where(i => at.ContainsKey(window.Calendar[i]) && at.ContainsKey(window.Calendar[i + length]))
                .Select(i => (at[window.Calendar[i]], at[window.Calendar[i + length]]))
        ];
    }

    private static (HoldingsReplaySearchDto Search, (int Start, int End)? Worst) Search(
        Window window, (int Start, int End)[] stretches, Line[] included, double volatility, bool rankHoldings, bool proposing, decimal? portfolioValue, int length, CancellationToken ct)
    {
        var changes = new decimal[included.Length][];
        Parallel.For(0, included.Length, new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = ct }, i =>
        {
            var ends = new decimal[stretches.Length];
            for (var s = 0; s < stretches.Length; s++)
            {
                if ((s & 63) == 0)
                    ct.ThrowIfCancellationRequested();
                ends[s] = UnitChange(included[i], window, stretches[s].Start, stretches[s].End, volatility);
            }

            changes[i] = ends;
        });

        var now = new decimal[stretches.Length];
        var after = new decimal[stretches.Length];
        for (var i = 0; i < included.Length; i++)
        {
            for (var s = 0; s < stretches.Length; s++)
            {
                now[s] += changes[i][s] * included[i].Quantity;
                after[s] += changes[i][s] * included[i].ProposedQuantity;
            }
        }

        HoldingsReplayStretchDto Describe(int s, bool trades)
        {
            decimal Part(int i) => changes[i][s] * (trades ? included[i].ProposedQuantity : included[i].Quantity);
            var main = Enumerable.Range(0, included.Length).MinBy(Part);
            var change = rankHoldings ? now[s] : 0m;
            return new HoldingsReplayStretchDto(window.Dates[stretches[s].Start], window.Dates[stretches[s].End], Round(change),
                portfolioValue > 0m ? Math.Round(change / portfolioValue.Value, 6, MidpointRounding.AwayFromZero) : null,
                proposing ? Round(after[s]) : null, included[main].Symbol, Round(Part(main)));
        }

        var ranked = rankHoldings ? now : after;
        var chosen = new List<int>(WorstStretchCount);
        foreach (var s in Enumerable.Range(0, stretches.Length).Where(s => ranked[s] < 0m).OrderBy(s => ranked[s]).ThenByDescending(static s => s))
        {
            // Two stretches may share a close, never a move.
            if (chosen.All(other => stretches[s].Start >= stretches[other].End || stretches[s].End <= stretches[other].Start))
                chosen.Add(s);
            if (chosen.Count == WorstStretchCount)
                break;
        }

        var lowest = proposing ? Enumerable.Range(0, stretches.Length).MinBy(s => after[s]) : -1;
        var search = new HoldingsReplaySearchDto(length, window.Dates[stretches[0].Start], window.Dates[stretches[^1].End], stretches.Length,
            [.. chosen.Select(s => Describe(s, !rankHoldings))],
            lowest >= 0 && after[lowest] < 0m ? Describe(lowest, true) : null);
        // Trades can lose money where the holdings never did; that stretch is then the one to show.
        return (search, chosen.Count > 0 ? stretches[chosen[0]] : search.WorstAfterTrades is not null ? stretches[lowest] : null);
    }

    private static decimal? Covered(IReadOnlyList<Line> held)
    {
        if (held.Any(static line => line.Priced.Value is null))
            return null;
        var gross = held.Sum(static line => Math.Abs(line.Priced.Value!.Value));
        return gross > 0m ? Round(held.Where(static line => line.Excluded is null).Sum(static line => Math.Abs(line.Priced.Value!.Value)) / gross) : null;
    }

    private static decimal Round(decimal value) => Math.Round(value, 4, MidpointRounding.AwayFromZero);

    // ------------------------------------------------------------------ //
    //  Presentation                                                        //
    // ------------------------------------------------------------------ //

    private static string? Refused(IReadOnlyList<Line> refused) =>
        refused.Count == 0 ? null : $"The trades were not compared: {string.Join(" ", refused.Select(static line => $"{line.Symbol}: {line.Excluded}"))}";

    private static List<string> Checks(IReadOnlyList<Line> included, Window window, int first, int last, HoldingsPeriodReplayRequest request, double volatility, HoldingsReplaySearchDto? search, DateOnly asOf)
    {
        var checks = HoldingPricing.MarkChecks([.. included.Select(static line => line.Priced)]);
        var movers = included.Select(static line => line.Mover!).Distinct().ToArray();
        var (from, to) = (window.Dates[first], window.Dates[last]);
        if (request.To is { } asked && asked.DayNumber - to.DayNumber > CloseGapDays)
            checks.Add($"You asked for a period ending on {asked:yyyy-MM-dd}. The latest stored close is {to:yyyy-MM-dd}, so the replay stops there.");
        if (search is not null)
        {
            var latest = window.Dates[^1];
            if (asOf.DayNumber - latest.DayNumber > CloseGapDays)
            {
                var behind = window.Calendar[^1] > latest ? movers.Where(mover => mover.Selected!.LastDate <= latest).Select(static mover => mover.Symbol).ToArray() : [];
                checks.Add($"The latest close every holding has is {latest:yyyy-MM-dd}{(behind.Length > 0 ? $", where the closes of {string.Join(", ", behind)} end" : "")}. Anything since then was not looked through.");
            }

            var possible = Math.Max(0, window.Calendar.Length - search.StretchSessions);
            if (search.Compared < possible)
                checks.Add($"{possible - search.Compared} of {possible} stretches were not compared because a holding has no close where they start or end. One of them may have cost more.");
        }

        var dividends = included.Where(static line => line.Priced.IsOption && line.Mover!.Selected!.Basis is HistoricalPriceBasis.FullyAdjusted or HistoricalPriceBasis.DividendAdjusted).Select(static line => line.Symbol).Distinct().ToArray();
        if (dividends.Length > 0 && to.DayNumber - from.DayNumber > 90)
            checks.Add($"The closes {string.Join(", ", dividends)} follow include dividends, but an option is exercised against the price alone. Over a period this long, calls read too high and puts too low if dividends were paid.");
        var undeclared = movers.Where(static mover => mover.Selected!.Basis == HistoricalPriceBasis.Unknown).Select(static mover => mover.Symbol).ToArray();
        if (undeclared.Length > 0)
            checks.Add($"The source of {string.Join(", ", undeclared)} does not declare whether its closes are adjusted. A split would read as a gain or a loss.");
        var unidentified = movers.Where(static mover => mover.Unidentified).Select(static mover => mover.Symbol).ToArray();
        if (unidentified.Length > 0)
            checks.Add($"The Security Master does not say what {string.Join(", ", unidentified)} named on {window.Dates[0]:yyyy-MM-dd}. If the ticker was reused, its older moves belong to another security.");
        var unused = request.StandIns!.Where(item => included.All(line => line.StandIn != item.MovesLike || line.Priced.Underlying != item.Symbol)).Select(static item => $"{item.Symbol} ({item.MovesLike})").ToArray();
        if (unused.Length > 0)
            checks.Add($"The stand-in for {string.Join(", ", unused)} had no effect: nothing in the figures follows it.");
        foreach (var mover in movers)
        {
            var moves = SourceMoves(mover, from, to).Where(static move => move.Return is not null).ToArray();
            if (moves.Length > 1 && moves.Max(static move => move.Return) - moves.Min(static move => move.Return) >= SourceGap)
                checks.Add($"Providers disagree about {mover.Symbol} from {from:yyyy-MM-dd} to {to:yyyy-MM-dd}: {string.Join(", ", moves.Select(static move => string.Create(CultureInfo.InvariantCulture, $"{move.Source} {move.Return * 100d:+0.0;-0.0;0.0}%")))}. The figures read {mover.Selected!.Source}.");
        }

        if (volatility < 0d)
        {
            var stopped = included.Where(line => HoldingScenarios.StopsAtFloor(line.Priced.Exposure!, new HoldingMove(0m, volatility, 0m, 0d))).Select(static line => line.Symbol).ToArray();
            if (stopped.Length > 0)
                checks.Add($"The volatility used for {string.Join(", ", stopped)} was kept at the lowest the model can use, 1% or a little more.");
        }

        checks.AddRange(movers
            .SelectMany(mover => Enumerable.Range(first + 1, last - first).Select(t => (mover, t, Move: window.Closes[mover][t] / window.Closes[mover][t - 1] - 1d)))
            .Where(static item => Math.Abs(item.Move) >= CheckMove)
            .OrderByDescending(static item => Math.Abs(item.Move))
            .Take(10)
            .Select(item => string.Create(CultureInfo.InvariantCulture,
                $"{item.mover.Symbol} moved {item.Move * 100d:+0.0;-0.0}% from {window.Dates[item.t - 1]:yyyy-MM-dd} to {window.Dates[item.t]:yyyy-MM-dd} in the {item.mover.Selected!.Source} bars. Confirm it is a real move and not an unadjusted split or a bad print.")));
        return checks;
    }

    private static List<string> Methodology(bool hasOptions, HoldingsPeriodReplayRequest request)
    {
        var method = new List<string>
        {
            "Each holding starts at its value on this page and changes by the same proportion its stored closes did, always measured from the period's first close.",
            "The path shows only dates every holding in the figures has a close for."
        };
        if (hasOptions)
        {
            method.Add(string.Create(CultureInfo.InvariantCulture,
                $"Options are repriced in full on every date as days pass. Each starts from the volatility that returns today's price at an assumed {request.OptionRatePercent:0.##}% interest rate and {request.OptionDividendYieldPercent:0.##}% dividend yield. That volatility is {(request.VolatilityChangePoints == 0m ? "kept" : $"changed by {request.VolatilityChangePoints:+0.##;-0.##} points")} for the whole period."));
            method.Add("An option that expires during the period is worth what it could be exercised for at its last close, and that amount stays as cash.");
        }

        if (request.StretchSessions is not null)
            method.Add("Stretches are compared by the change from their first close to their last. A deeper low inside a stretch does not rank it higher. Those listed do not overlap.");
        if (request.StandIns!.Count > 0)
            method.Add("A stand-in's past moves are used in full. Nothing adjusts them for how strongly the two symbols move together.");
        if (request.Trades!.Count > 0)
            method.Add("Trades happen at today's price, so on their own they change no value. Fees, spread and any borrowing they need are left out.");
        return method;
    }

    private static List<string> Limitations(IReadOnlyList<Line> included, HoldingsPeriodReplayRequest request)
    {
        var limits = new List<string>
        {
            "This is what today's holdings would do if past moves happened again from here. It is not what the account earned then, and not a forecast. No order or risk limit reads it.",
            "Holdings are kept unchanged throughout. Trading, margin calls, financing cost and the cost of selling are left out.",
            request.PriceBasis == LossTokens.BasisAdjusted
                ? "Split-adjusted closes leave dividends out, which makes a long period look worse than it was. Fully adjusted closes include them."
                : "Closes that are not adjusted leave dividends out and show a split as a loss.",
            "Stored bars are read as they stand now, including any later revision."
        };
        if (included.Any(static line => line.Priced.IsOption))
            limits.Add("Option volatility is not read from history. In a real fall it usually rises, and more for near expiries, so set a change to see its effect. Early assignment of options you sold is not modeled.");
        if (included.Any(static line => !line.Held && line.Priced.IsOption))
            limits.Add("An option that is not held is taken to cover 100 units.");
        return limits;
    }

    private static string Scope(IReadOnlyList<Line> held)
    {
        var left = held.Count(static line => line.Excluded is not null);
        return held.Count == 0 ? "the trades on their own" : left == 0 ? "today's holdings" : $"{held.Count - left} of today's {held.Count} holdings";
    }

    private static string Summarize(HoldingsReplayMeasureDto measure, DateOnly[] dates, HoldingsPeriodReplayRequest request, string? currency, IReadOnlyList<Line> held, HoldingsReplaySearchDto? onlyAfterTrades)
    {
        string Money(decimal value) => $"{Math.Abs(value).ToString("#,##0.00", CultureInfo.InvariantCulture)} {currency ?? "(currency not stated)"}";
        if (onlyAfterTrades is { WorstAfterTrades: { } created })
            return $"No {onlyAfterTrades.StretchSessions}-session stretch between {onlyAfterTrades.From:yyyy-MM-dd} and {onlyAfterTrades.To:yyyy-MM-dd} would have lost money on {Scope(held)}. After the trades, {created.From:yyyy-MM-dd} to {created.To:yyyy-MM-dd} would lose {Money(created.ProposedChange!.Value)}.";
        var opening = request.StretchSessions is { } length ? $"The costliest {length} sessions in a row were {dates[0]:yyyy-MM-dd} to {dates[^1]:yyyy-MM-dd}. If they" : $"If {dates[0]:yyyy-MM-dd} to {dates[^1]:yyyy-MM-dd}";
        var end = measure.EndChange == 0m ? "end where they started" : $"{(measure.EndChange < 0m ? "lose" : "gain")} {Money(measure.EndChange)} by the end";
        var low = measure.WorstDate is not { } date ? "They would not fall below today's value on the way."
            : date == dates[^1] ? "The end is also the lowest point."
            : $"At the lowest point, {date:yyyy-MM-dd}, they would be down {Money(measure.WorstChange)}.";
        return $"{opening} happened again, {Scope(held)} would {end}. {low}";
    }

    private static HoldingsReplayHoldingDto ToDto(Line line)
    {
        var priced = line.LeftOut != Tokens.LeftOutPricing && line.Priced.Exposure is not null;
        var read = line.Mover?.Selected;
        return new HoldingsReplayHoldingDto(
            line.Symbol, line.Quantity, line.Priced.Value is { } value ? Round(value) : null,
            priced ? line.Priced.IsOption ? ScenarioTokens.KindOption : ScenarioTokens.KindShare : null,
            line.Priced.Underlying, line.StandIn, read?.Source, read?.Basis.ToString(), line.Mover?.Sources ?? [],
            null, null, null, null, null, null, null, [], line.Excluded, line.LeftOut);
    }

    private static string Digest(IReadOnlyList<Line> lines, Window window, int first, int last, HoldingsPeriodReplayRequest request, HoldingsScenarioBook book)
    {
        static string Plain(decimal? value) => value?.ToString("0.############################", CultureInfo.InvariantCulture) ?? "none";
        var text = new StringBuilder(ModelVersion).Append('\n').Append(CultureInfo.InvariantCulture,
            $"{book.Currency}|{Plain(book.PortfolioValue)}|{request.PriceBasis}|{request.StretchSessions}|{(request.StretchSessions is null ? null : request.SearchSessions)}|{Plain(request.VolatilityChangePoints)}|{Plain(request.OptionRatePercent)}|{Plain(request.OptionDividendYieldPercent)}\n");
        foreach (var line in lines.OrderBy(static line => line.Symbol, StringComparer.Ordinal).ThenBy(static line => line.Quantity))
            text.Append(CultureInfo.InvariantCulture, $"{line.Symbol}|{Plain(line.Quantity)}|{Plain(line.ProposedQuantity)}|{Plain(line.Priced.ValuePerQuote)}|{Plain(line.Priced.UnitQuote)}|{Plain(line.Priced.Spot)}|{line.Priced.Volatility:R}|{line.Priced.Years:R}|{line.Mover?.Symbol}|{line.Excluded}\n");
        // A search depends on every close looked through, not only on those of the stretch it found.
        var (from, to) = request.StretchSessions is null ? (first, last) : (0, window.Dates.Length - 1);
        foreach (var (mover, closes) in window.Closes.OrderBy(static pair => pair.Key.Symbol, StringComparer.Ordinal))
        {
            text.Append(CultureInfo.InvariantCulture, $"closes|{mover.Symbol}|{mover.Selected!.Source}|{mover.Selected.Basis}");
            for (var t = from; t <= to; t++)
                text.Append(CultureInfo.InvariantCulture, $"|{window.Dates[t]:yyyy-MM-dd}={closes[t]:R}");
            text.Append('\n');
        }

        return Sha256Digest.ComputeUtf8(text.ToString());
    }

    /// <param name="Calendar">Dates the period covers.</param>
    /// <param name="Dates">Those every symbol used has a close for.</param>
    /// <param name="Closes">Each symbol's closes, in step with <paramref name="Dates"/>.</param>
    private sealed record Window(DateOnly[] Calendar, DateOnly[] Dates, IReadOnlyDictionary<Mover, double[]> Closes)
    {
        public static Window Empty { get; } = new([], [], new Dictionary<Mover, double[]>());
    }

    /// <summary>A symbol whose stored closes move one or more holdings.</summary>
    private sealed class Mover(string symbol)
    {
        public string Symbol { get; } = symbol;

        /// <summary>A holding follows it, so its dates help decide which ones are used.</summary>
        public bool Shapes { get; set; }

        /// <summary>Something follows it in its own right, and not only through a stand-in.</summary>
        public bool Followed { get; set; }
        public Guid? SecurityId { get; set; }
        public bool Unidentified { get; set; }
        public IReadOnlyList<string> Sources { get; set; } = [];
        public IReadOnlyList<StoredReading> Readings { get; set; } = [];
        public StoredReading? Selected { get; set; }
        public string? Excluded { get; set; }
    }

    /// <summary>A holding while it is being replayed. Reference identity: two lines never compare equal.</summary>
    private sealed class Line(PricedHolding priced)
    {
        public PricedHolding Priced { get; } = priced;
        public string Symbol => Priced.Symbol;
        public decimal Quantity => Priced.Quantity;
        public bool Held => Priced.Held;
        public decimal ProposedQuantity { get => Priced.ProposedQuantity; set => Priced.ProposedQuantity = value; }
        public string? Excluded { get => Priced.Excluded; set => Priced.Excluded = value; }
        public string? LeftOut { get; set; }
        public string? StandIn { get; set; }
        public Mover? Mover { get; set; }
    }
}
