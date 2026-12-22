using System.Globalization;
using System.Text;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.FSharp.Risk;
using Tokens = Meridian.Contracts.Workstation.HoldingsLossStudyTokens;

namespace Meridian.Backtesting.HoldingsRisk;

/// <summary>One current holding, as the host's authorized portfolio read values it.</summary>
/// <param name="Symbol">Symbol held.</param>
/// <param name="Quantity">Signed quantity.</param>
/// <param name="ValuePerQuote">Money one unit of quantity is worth per 1.0 of quoted price: the contract multiplier, or 0.01 for a bond quoted as a percentage of par.</param>
/// <param name="MarketValue">Signed value at the mark the portfolio page shows; null when it has none.</param>
public sealed record HoldingsLossPosition(string Symbol, decimal Quantity, decimal ValuePerQuote, decimal? MarketValue);

/// <summary>The book a study reads.</summary>
/// <param name="ResolveMark">Current mark of a symbol a trade adds; null when there is none.</param>
public sealed record HoldingsLossBook(
    IReadOnlyList<HoldingsLossPosition> Positions,
    string? Currency,
    decimal? PortfolioValue,
    Func<string, decimal?> ResolveMark);

/// <summary>
/// Replays stored daily moves on today's holdings: how much they would have lost on the worst past
/// sessions, which holdings were behind it, whether the answer depends on the provider read, and how
/// a trade would change it.
/// </summary>
/// <remarks>
/// <para>
/// Every figure uses one set of sessions on which every included holding has both closes, so moves
/// are always one session long and holdings are never compared over different days. A holding without
/// enough history is left out by name; its loss is never assumed to be zero, and a shorter history
/// never silently shortens everybody else's.
/// </para>
/// <para>Read-only: it retains nothing and grants no authority to trade.</para>
/// </remarks>
public sealed class HoldingsLossStudyService(StrategyBuilderDiscoveryService bars, TimeProvider? clock = null)
{
    public const int MinimumSessions = 20;
    public const int MaximumSessions = 1_000;
    public const int MaximumHoldings = 200;
    public const int MaximumTrades = 20;
    public const int MaximumSources = 4;

    /// <summary>Share of the window's sessions a holding must have closes for.</summary>
    public const double MinimumCoverage = 0.9;

    /// <summary>Largest quantity one trade may name; larger ones cannot be valued exactly.</summary>
    public const decimal MaximumTradeQuantity = 1_000_000_000_000m;

    /// <summary>Calendar days after which a stored close no longer values a holding.</summary>
    public const int MaximumCloseAgeDays = 7;

    /// <summary>A stored one-session move at least this large is listed for checking.</summary>
    public const double CheckMove = 0.4;

    private const int WorstDayCount = 5;
    private const int MovesPerDay = 6;
    private const int PeriodsPerYear = 252;
    private static readonly decimal[] Confidences = [0.90m, 0.95m, 0.975m, 0.99m];
    private static readonly HashSet<string> UnitPriced = new(StringComparer.OrdinalIgnoreCase) { SecurityAssetClassNames.Equity, "ETF", SecurityAssetClassNames.InvestmentFund, SecurityAssetClassNames.CryptoCurrency };
    private static readonly int Concurrency = Math.Clamp(Environment.ProcessorCount - 1, 1, 4);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>Why a request cannot be studied, or null when it can.</summary>
    public static string? Validate(HoldingsLossStudyRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Sessions is < MinimumSessions or > MaximumSessions)
            return $"Choose between {MinimumSessions} and {MaximumSessions} sessions.";
        if (!Confidences.Contains(request.Confidence))
            return "Choose a confidence of 0.90, 0.95, 0.975 or 0.99.";
        if (request.PriceBasis is not (Tokens.BasisAdjusted or Tokens.BasisAsTraded or Tokens.BasisAsStored))
            return $"The price basis must be {Tokens.BasisAdjusted}, {Tokens.BasisAsTraded} or {Tokens.BasisAsStored}.";
        var trades = request.Trades ?? [];
        if (trades.Count > MaximumTrades)
            return $"Try at most {MaximumTrades} trades at once.";
        if (trades.Any(static trade => trade is null || string.IsNullOrWhiteSpace(trade.Symbol) || trade.Quantity == 0m))
            return "Each trade needs a symbol and a quantity other than zero.";
        if (trades.Any(static trade => Math.Abs(trade.Quantity) > MaximumTradeQuantity))
            return "A trade's quantity is too large to value.";
        if (trades.Select(static trade => Normalise(trade.Symbol)).Distinct(StringComparer.Ordinal).Count() != trades.Count)
            return "Name each symbol once in the trades.";
        return null;
    }

    /// <summary>Studies <paramref name="book"/>.</summary>
    /// <exception cref="ArgumentException">The request is not valid; see <see cref="Validate"/>.</exception>
    /// <exception cref="OperationCanceledException">The study was cancelled; no partial result is returned.</exception>
    public async Task<HoldingsLossStudyDto> StudyAsync(HoldingsLossBook book, HoldingsLossStudyRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(book);
        if (Validate(request) is { } invalid)
            throw new ArgumentException(invalid, nameof(request));

        var now = _clock.GetUtcNow();
        var asOf = DateOnly.FromDateTime(now.UtcDateTime);
        var trades = (request.Trades ?? []).ToDictionary(static trade => Normalise(trade.Symbol), static trade => trade.Quantity, StringComparer.Ordinal);
        var lines = book.Positions
            .Where(static position => position.Quantity != 0m)
            .Select(static position => new Line(Normalise(position.Symbol), position.Quantity, position.ValuePerQuote, position.MarketValue, held: true))
            .ToList();
        foreach (var symbol in trades.Keys.Where(symbol => lines.All(line => line.Symbol != symbol)))
            lines.Add(new Line(symbol, 0m, 1m, null, held: false));

        HoldingsLossStudyDto Nothing(string summary) => new(
            Tokens.StatusUnavailable, summary, now, book.Currency, book.PortfolioValue, request.Sessions, request.Confidence, request.PriceBasis,
            null, null, null, 0, 0, 0d, null, null, null, null, [.. lines.Select(static line => line.ToDto(null))], [], [], null, [],
            Limitations(request, lines), null);

        if (lines.Count == 0)
            return Nothing("There are no holdings to study in this scope.");
        if (lines.Count > MaximumHoldings)
            return Nothing($"{lines.Count} holdings exceed the limit of {MaximumHoldings} for one study.");

        await Parallel.ForEachAsync(lines, new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = ct },
            async (line, token) => await LoadAsync(line, book, request, asOf, token).ConfigureAwait(false)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        foreach (var line in lines)
        {
            // A trade on a held symbol is worth what the holding itself is valued at per unit.
            var unit = line.Held ? line.Value / line.Quantity : line.UnitValue;
            line.Proposed = trades.TryGetValue(line.Symbol, out var quantity) ? line.Value + quantity * unit : line.Value;
        }

        // Only holdings shape the window, so trying a trade never moves the figures it is compared with.
        var held = lines.Where(static line => line.Held).ToArray();
        var window = await AlignIdentifiedAsync(held.Length > 0 ? held : [.. lines], request.Sessions, ct).ConfigureAwait(false);
        if (held.Length > 0 && window.Rows > 0)
            window = await AddTradedAsync(window, lines, ct).ConfigureAwait(false);
        var included = window.Members;
        var compared = CompareSources(lines, request);
        var left = held.Where(static line => line.Excluded is not null).ToArray();
        var tail = (double)(window.Rows * (1m - request.Confidence));

        // A book none of which can be measured has no loss figure, whatever is tried on top of it.
        if (included.Count == 0 || held.Length > 0 && !included.Any(static line => line.Held))
            return Nothing("None of the holdings has the stored history this study needs. Each one's reason is listed.") with { SourceComparison = compared };
        if (window.Rows < MinimumSessions || tail < 1d)
        {
            return Nothing($"Only {window.Rows} sessions have a close for every holding, too few for a {Percent(request.Confidence)} loss figure.") with
            {
                SourceComparison = compared,
                Sessions = window.Rows,
                SkippedSessions = window.Skipped,
                TailSessions = tail
            };
        }

        var refused = lines.Where(line => trades.ContainsKey(line.Symbol) && line.Excluded is not null).ToArray();
        var proposing = trades.Count > 0 && refused.Length == 0;
        var current = Measure([.. included.Select(static line => line.Value!.Value)], window, request.Confidence, book.PortfolioValue);
        var proposed = proposing
            ? Measure([.. included.Select(static line => line.Proposed!.Value)], window, request.Confidence, book.PortfolioValue)
            : null;

        var gross = held.All(static line => line.Value.HasValue) ? held.Sum(static line => Math.Abs(line.Value!.Value)) : (decimal?)null;
        double? covered = gross > 0m
            ? (double)(held.Where(static line => line.Excluded is null).Sum(static line => Math.Abs(line.Value!.Value)) / gross.Value)
            : null;
        var index = included.Select(static (line, i) => (line, i)).ToDictionary(static pair => pair.line, static pair => pair.i);
        var holdings = lines.Select(line =>
        {
            var dto = line.ToDto(trades.Count > 0 ? line.Proposed : null);
            return index.TryGetValue(line, out var i)
                ? dto with
                {
                    ShortfallContribution = current.Tail.Contributions[i],
                    VolatilityContribution = current.Volatility[i],
                    ProposedShortfallContribution = proposed?.Tail.Contributions[i]
                }
                : dto;
        }).ToArray();

        return new HoldingsLossStudyDto(
            left.Length == 0 ? Tokens.StatusStudied : Tokens.StatusPartial,
            Summarize(held.Length > 0 ? current.Dto : proposed?.Dto ?? current.Dto, window, request.Confidence, book.Currency, held.Length, left.Length),
            now,
            book.Currency,
            book.PortfolioValue,
            request.Sessions,
            request.Confidence,
            request.PriceBasis,
            covered,
            window.Starts[0],
            window.Ends[^1],
            window.Rows,
            window.Skipped,
            tail,
            window.Rows < 100 || tail < 5d ? Tokens.ReadingSmallSample : Tokens.ReadingMeasured,
            current.Dto,
            proposed?.Dto,
            refused.Length == 0 ? null : $"The trades were not compared: {string.Join(" ", refused.Select(static line => $"{line.Symbol}: {line.Excluded}"))}",
            holdings,
            WorstDays(included, window, current, proposed),
            [.. Enumerable.Range(0, window.Rows).Select(t => new HoldingsLossPointDto(window.Ends[t], current.Changes[t], proposed?.Changes[t]))],
            compared,
            Checks(included, window, asOf),
            Limitations(request, lines),
            Digest(lines, included, window, request));
    }

    // ------------------------------------------------------------------ //
    //  Reading                                                             //
    // ------------------------------------------------------------------ //

    private async Task LoadAsync(Line line, HoldingsLossBook book, HoldingsLossStudyRequest request, DateOnly asOf, CancellationToken ct)
    {
        if (OrderValuation.IsOccOptionSymbol(line.Symbol))
        {
            line.Excluded = "An option's past price moves do not describe the contract as it stands today.";
            return;
        }

        var card = await bars.ResolveAsync(line.Symbol, asOf, ct).ConfigureAwait(false);
        if (card?.AssetClass is { } assetClass && assetClass.Contains("Option", StringComparison.OrdinalIgnoreCase))
        {
            line.Excluded = "An option's past price moves do not describe the contract as it stands today.";
            return;
        }

        // Multipliers and par quotations come with a holding. Without one, only a share is worth its price.
        if (!line.Held && card?.AssetClass is { } traded && !UnitPriced.Contains(traded))
        {
            line.Excluded = $"It is a {traded} that is not held, so the value of one unit is not known here.";
            return;
        }

        if (book.Currency is { } currency && card?.Currency is { } trades && !trades.Equals(currency, StringComparison.OrdinalIgnoreCase))
        {
            line.Excluded = $"It trades in {trades.ToUpperInvariant()} and the book is in {currency}; its price moves leave out the exchange rate.";
            return;
        }

        line.SecurityId = card?.SecurityId;
        line.CurrencyKnown = card?.Currency is not null;

        // The reader's own basis verdict asks for one exact basis. A one-session move only needs the
        // two closes to share a basis, so the study judges the declared bases itself; see Admit.
        async Task<StrategyBuilderDiscoveryService.History> ReadAsync(string? source) =>
            await bars.LoadAsync(line.Symbol, asOf, StrategyBuilderDiscoveryPriceBasis.Adjusted, source, int.MaxValue, ct).ConfigureAwait(false);

        var wanted = request.BarSource?.Trim();
        var history = await ReadAsync(null).ConfigureAwait(false);
        line.StoredSources = history.Quality.Sources;
        if (line.StoredSources.Count <= 1)
        {
            Admit(line, history, request.PriceBasis);
        }
        else
        {
            foreach (var source in line.StoredSources.Where((source, i) => i < MaximumSources || source.Equals(wanted, StringComparison.OrdinalIgnoreCase)))
            {
                var reading = await ReadAsync(source).ConfigureAwait(false);
                Admit(line, reading, request.PriceBasis);
                if (source.Equals(wanted, StringComparison.OrdinalIgnoreCase))
                    history = reading;
            }
        }

        line.Selected = line.StoredSources.Count <= 1
            ? line.Readings.FirstOrDefault()
            : line.Readings.FirstOrDefault(reading => reading.Source.Equals(wanted, StringComparison.OrdinalIgnoreCase));
        if (line.Selected is null)
        {
            line.Excluded = line.StoredSources.Count > 1 && string.IsNullOrEmpty(wanted)
                ? $"Its bars come from {string.Join(" and ", line.StoredSources)}. Choose which source to read."
                : line.StoredSources.Count > 1 && !line.StoredSources.Contains(wanted, StringComparer.OrdinalIgnoreCase)
                    ? $"{wanted} stores no bars for it (stored sources: {string.Join(", ", line.StoredSources)}); another source was not substituted."
                    : BasisProblem(history, request.PriceBasis) ?? ReadProblem(history);
        }

        if (!line.Held && book.ResolveMark(line.Symbol) is > 0m and var mark)
        {
            line.UnitValue = mark * line.ValuePerQuote;
            line.ValuedAt = Tokens.ValuedAtMark;
        }
        else if (!line.Value.HasValue && line.Selected is { } selected && asOf.DayNumber - selected.LastDate.DayNumber <= MaximumCloseAgeDays)
        {
            line.UnitValue = selected.LastClose * line.ValuePerQuote;
            line.ValuedAt = Tokens.ValuedAtStoredClose;
            line.ValuedOn = selected.LastDate;
        }

        if (!line.Held)
            line.Value = line.UnitValue.HasValue ? 0m : null;
        else
            line.Value ??= line.Quantity * line.UnitValue;
        if (line.Value is null && line.Excluded is null)
            line.Excluded = $"It has no current mark, and its latest stored close ({line.Selected!.LastDate:yyyy-MM-dd}) is more than {MaximumCloseAgeDays} days old.";
    }

    // The reader's message for a failed read can name a path on the host.
    private static string ReadProblem(StrategyBuilderDiscoveryService.History history) => history.Quality.Findings.FirstOrDefault() switch
    {
        null => "No daily bars are stored for it.",
        var finding when finding.StartsWith("Could not read", StringComparison.Ordinal) => "Its stored bars could not be read.",
        var finding => finding
    };

    /// <summary>Why the stored bases cannot be read under the requested one, or null when they can.</summary>
    private static string? BasisProblem(StrategyBuilderDiscoveryService.History history, string wanted)
    {
        if (history.Bars.Count == 0)
            return null;
        var bases = history.Quality.PriceBases;
        var declared = string.Join(" and ", bases);
        if (bases.Count != 1)
            return $"Its stored closes mix price bases ({declared}), so a move between them is not a price move.";
        return (wanted, bases[0]) switch
        {
            (Tokens.BasisAsStored, _) => null,
            (Tokens.BasisAdjusted, HistoricalPriceBasis.SplitAdjusted or HistoricalPriceBasis.FullyAdjusted) => null,
            (Tokens.BasisAsTraded, HistoricalPriceBasis.Raw) => null,
            (_, HistoricalPriceBasis.Unknown) => "Its source does not declare whether the stored closes are adjusted. Study prices as stored to include it.",
            _ => $"Its stored closes are {declared}, not {wanted}; another basis was not substituted."
        };
    }

    private static void Admit(Line line, StrategyBuilderDiscoveryService.History history, string wanted)
    {
        if (history.Bars.Count == 0 || BasisProblem(history, wanted) is not null)
            return;
        // A close of zero or less has no return from it or to it.
        var prices = history.Bars.Where(static bar => bar.Close > 0d && double.IsFinite(bar.Close)).ToDictionary(static bar => bar.Date, static bar => bar.Close);
        if (prices.Count == 0)
            return;
        var last = prices.Keys.Max();
        line.Readings.Add(new Reading(history.Quality.Sources[0], history.Quality.PriceBases[0], prices, last, (decimal)prices[last]));
    }

    // ------------------------------------------------------------------ //
    //  One set of sessions                                                 //
    // ------------------------------------------------------------------ //

    /// <summary>
    /// Puts the members on one calendar and returns the moves they all have. The calendar is the
    /// dates more than half of them have a close for, so one holding's missing days do not define it;
    /// an even split counts only when the others had not begun trading. Weekends count only when
    /// every member trades them, so coins cannot push shares out of the study.
    /// </summary>
    private static Window<T> Align<T>(IReadOnlyList<T> members, Func<T, IReadOnlyDictionary<DateOnly, double>> prices, int sessions, Action<T, string> exclude)
        where T : class
    {
        if (members.Count == 0)
            return new Window<T>([], [], [], new double[0, 0], 0);

        var firsts = members.Select(member => prices(member).Keys.Min()).ToArray();
        var everyDay = members.All(member => prices(member).Keys.Any(IsWeekend));
        var calendar = members.SelectMany(member => prices(member).Keys)
            .Where(date => everyDay || !IsWeekend(date))
            .GroupBy(static date => date)
            .Where(group =>
            {
                var holders = group.Count();
                return holders * 2 > members.Count
                    || holders * 2 == members.Count && firsts.Count(first => first > group.Key) == members.Count - holders;
            })
            .Select(static group => group.Key)
            .Order()
            .TakeLast(sessions + 1)
            .ToArray();

        var included = new List<T>(members.Count);
        foreach (var member in members)
        {
            var stored = calendar.Count(prices(member).ContainsKey);
            if (calendar.Length > 1 && stored >= MinimumCoverage * calendar.Length)
                included.Add(member);
            else
                exclude(member, $"It has a stored close on {stored} of the window's {calendar.Length} dates; {Percent((decimal)MinimumCoverage)} is needed. A shorter window may include it.");
        }

        var steps = Enumerable.Range(1, Math.Max(0, calendar.Length - 1))
            .Where(t => included.Count > 0 && included.All(member => prices(member).ContainsKey(calendar[t - 1]) && prices(member).ContainsKey(calendar[t])))
            .ToArray();
        var returns = new double[steps.Length, included.Count];
        for (var row = 0; row < steps.Length; row++)
        {
            for (var column = 0; column < included.Count; column++)
            {
                var closes = prices(included[column]);
                returns[row, column] = closes[calendar[steps[row]]] / closes[calendar[steps[row] - 1]] - 1d;
            }
        }

        return new Window<T>(included, [.. steps.Select(t => calendar[t - 1])], [.. steps.Select(t => calendar[t])], returns,
            Math.Max(0, calendar.Length - 1) - steps.Length);
    }

    private static bool IsWeekend(DateOnly date) => date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;

    /// <summary>
    /// Aligns the lines, then leaves out any whose ticker named another security when the window
    /// opens, and aligns the rest again: a reused ticker's earlier bars are not this holding's.
    /// </summary>
    private async Task<Window<Line>> AlignIdentifiedAsync(Line[] lines, int sessions, CancellationToken ct)
    {
        while (true)
        {
            var window = Align([.. lines.Where(static line => line.Excluded is null)], static line => line.Selected!.Prices, sessions,
                static (line, reason) => line.Excluded = reason);
            if (window.Rows == 0)
                return window;
            var reused = false;
            foreach (var line in window.Members)
                reused |= await RefuseReusedTickerAsync(line, window.Starts[0], ct).ConfigureAwait(false);
            if (!reused)
                return window;
        }
    }

    private async Task<bool> RefuseReusedTickerAsync(Line line, DateOnly start, CancellationToken ct)
    {
        if (line.SecurityId is not { } now)
            return false;
        var then = (await bars.ResolveAsync(line.Symbol, start, ct).ConfigureAwait(false))?.SecurityId;
        line.UnidentifiedOn = then is null ? start : null;
        if (then is null || then == now)
            return false;
        line.Excluded = $"The ticker named a different security on {start:yyyy-MM-dd}, so its stored history is not this holding's throughout.";
        return true;
    }

    /// <summary>
    /// Adds the unheld symbols that have a close on every date the holdings' moves use. One that
    /// lacks a date is refused rather than dropping that date from the holdings' figures.
    /// </summary>
    private async Task<Window<Line>> AddTradedAsync(Window<Line> window, IReadOnlyList<Line> lines, CancellationToken ct)
    {
        var dates = window.Starts.Concat(window.Ends).Distinct().ToArray();
        var added = new List<Line>();
        foreach (var line in lines.Where(static line => !line.Held && line.Excluded is null))
        {
            var missing = dates.Count(date => !line.Selected!.Prices.ContainsKey(date));
            if (missing > 0)
                line.Excluded = $"It has no stored close on {missing} of the {dates.Length} dates the holdings are studied on.";
            else if (!await RefuseReusedTickerAsync(line, window.Starts[0], ct).ConfigureAwait(false))
                added.Add(line);
        }

        if (added.Count == 0)
            return window;
        Line[] members = [.. window.Members, .. added];
        var returns = new double[window.Rows, members.Length];
        for (var t = 0; t < window.Rows; t++)
        {
            for (var j = 0; j < members.Length; j++)
            {
                returns[t, j] = j < window.Members.Count
                    ? window.Returns[t, j]
                    : members[j].Selected!.Prices[window.Ends[t]] / members[j].Selected!.Prices[window.Starts[t]] - 1d;
            }
        }

        return window with { Members = members, Returns = returns };
    }

    private static Measured Measure<T>(decimal[] values, Window<T> window, decimal confidence, decimal? portfolioValue)
        where T : class
    {
        var tail = PortfolioRisk.TailContributions(values, window.Returns, confidence);
        var spread = PortfolioRisk.Diversification(values, window.Returns, PeriodsPerYear);
        var changes = new double[window.Rows];
        var worst = 0;
        for (var t = 0; t < window.Rows; t++)
        {
            for (var j = 0; j < values.Length; j++)
                changes[t] += (double)values[j] * window.Returns[t, j];
            if (changes[t] < changes[worst])
                worst = t;
        }

        return new Measured(
            new HoldingsLossMeasureDto(
                tail.Loss.ValueAtRisk,
                tail.Loss.ExpectedShortfall,
                portfolioValue > 0m ? tail.Loss.ExpectedShortfall / (double)portfolioValue.Value : null,
                Math.Max(0d, -changes[worst]),
                window.Ends[worst],
                spread.AnnualVolatility),
            tail, spread.VolatilityContributions, changes);
    }

    // ------------------------------------------------------------------ //
    //  Provider comparison                                                 //
    // ------------------------------------------------------------------ //

    private static HoldingsLossSourceComparisonDto? CompareSources(IReadOnlyList<Line> lines, HoldingsLossStudyRequest request)
    {
        // A holding left out only because its source is not chosen still belongs in the comparison.
        var held = lines.Where(static line => line.Held && line.Readings.Count > 0).ToArray();
        var sources = held.Where(static line => line.StoredSources.Count > 1)
            .SelectMany(static line => line.StoredSources)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (sources.Length < 2)
            return null;

        HoldingsLossSourceComparisonDto Refuse(string reason) => new([], [], [.. held.Select(static line => line.Symbol)], 0, null, null, null, [], reason);
        if (sources.Length > MaximumSources)
            return Refuse($"The holdings' bars come from {sources.Length} sources; at most {MaximumSources} are compared.");

        var pairs = held
            .Where(line => line.Value.HasValue && sources.All(source => line.ReadingFrom(source) is not null))
            .SelectMany(line => sources.Select(source => new SourceSeries(line, source, line.ReadingFrom(source)!)))
            .ToArray();
        if (pairs.Length == 0)
            return Refuse($"No valued holding has usable bars from all of {string.Join(", ", sources)}.");

        var dropped = new HashSet<Line>();
        Align(pairs, static pair => pair.Reading.Prices, request.Sessions, (pair, _) => dropped.Add(pair.Line));
        pairs = [.. pairs.Where(pair => !dropped.Contains(pair.Line))];
        var window = Align(pairs, static pair => pair.Reading.Prices, request.Sessions, (pair, _) => dropped.Add(pair.Line));
        if (window.Members.Count == 0 || window.Members.Count != pairs.Length || window.Rows < MinimumSessions || window.Rows * (1m - request.Confidence) < 1m)
            return Refuse($"The sources share only {window.Rows} sessions for these holdings, too few to compare.");

        var measured = sources.Select(source => Measure(
            [.. window.Members.Select(member => member.Source == source ? member.Line.Value!.Value : 0m)], window, request.Confidence, null)).ToArray();
        var symbols = window.Members.Select(static member => member.Line).Distinct().ToArray();

        DateOnly? date = null;
        double widest = 0d;
        var row = -1;
        for (var t = 0; t < window.Rows; t++)
        {
            var changes = measured.Select(side => side.Changes[t]).ToArray();
            // Below a millionth of the amounts involved the sources agree to stored precision.
            if (changes.Max() - changes.Min() is var gap && gap > widest && gap > 1e-6 * changes.Max(Math.Abs))
                (widest, row, date) = (gap, t, window.Ends[t]);
        }

        string? symbol = null;
        IReadOnlyList<double> moves = [];
        if (row >= 0)
        {
            var behind = symbols
                .Select(line => (Line: line, Returns: sources.Select(source => Move(line, source)).ToArray()))
                .MaxBy(item => Math.Abs((double)item.Line.Value!.Value) * (item.Returns.Max() - item.Returns.Min()));
            (symbol, moves) = (behind.Line.Symbol, behind.Returns);
        }

        return new HoldingsLossSourceComparisonDto(
            [.. sources.Select((source, i) => new HoldingsLossSourceDto(source,
                [.. window.Members.Where(member => member.Source == source).Select(static member => member.Reading.Basis.ToString()).Distinct().Order(StringComparer.Ordinal)],
                measured[i].Dto))],
            [.. symbols.Select(static line => line.Symbol)],
            [.. lines.Where(line => line.Held && !symbols.Contains(line)).Select(static line => line.Symbol)],
            window.Rows, date, row < 0 ? null : widest, symbol, moves, null);

        double Move(Line line, string source)
        {
            for (var column = 0; column < window.Members.Count; column++)
            {
                if (window.Members[column].Line == line && window.Members[column].Source == source)
                    return window.Returns[row, column];
            }

            return 0d;
        }
    }

    // ------------------------------------------------------------------ //
    //  Presentation                                                        //
    // ------------------------------------------------------------------ //

    private static HoldingsLossDayDto[] WorstDays(IReadOnlyList<Line> included, Window<Line> window, Measured current, Measured? proposed) =>
    [
        .. Enumerable.Range(0, window.Rows)
            .Where(t => current.Changes[t] < 0d)
            .OrderBy(t => current.Changes[t]).ThenByDescending(t => window.Ends[t])
            .Take(WorstDayCount)
            .Select(t =>
            {
                var moves = included
                    .Select((line, j) => new HoldingsLossMoveDto(line.Symbol, (double)line.Value!.Value * window.Returns[t, j], window.Returns[t, j]))
                    .Where(static move => move.Change != 0d)
                    .OrderByDescending(static move => Math.Abs(move.Change))
                    .ToArray();
                return new HoldingsLossDayDto(window.Ends[t], current.Changes[t], proposed?.Changes[t],
                    [.. moves.Take(MovesPerDay).OrderBy(static move => move.Change)],
                    moves.Skip(MovesPerDay).Sum(static move => move.Change));
            })
    ];

    private static IReadOnlyList<string> Checks(IReadOnlyList<Line> included, Window<Line> window, DateOnly asOf)
    {
        var checks = new List<string>();
        var age = asOf.DayNumber - window.Ends[^1].DayNumber;
        if (age > MaximumCloseAgeDays)
            checks.Add($"The latest session every holding has is {window.Ends[^1]:yyyy-MM-dd}, {age} days ago. Anything since then is not in the figures.");
        var undeclared = included.Where(static line => line.Selected!.Basis == HistoricalPriceBasis.Unknown).Select(static line => line.Symbol).ToArray();
        if (undeclared.Length > 0)
            checks.Add($"The source of {string.Join(", ", undeclared)} does not declare whether its closes are adjusted. A split would read as a gain or a loss.");
        var unidentified = included.Where(static line => line.UnidentifiedOn is not null).ToArray();
        if (unidentified.Length > 0)
            checks.Add($"The Security Master does not say what {string.Join(", ", unidentified.Select(static line => line.Symbol))} named on {unidentified[0].UnidentifiedOn:yyyy-MM-dd}. If the ticker was reused, its older moves belong to another security.");
        var assumed = included.Where(static line => !line.Held && line.SecurityId is null).Select(static line => line.Symbol).ToArray();
        if (assumed.Length > 0)
            checks.Add($"{string.Join(", ", assumed)} is not in the Security Master. The study assumes one unit is worth its price, in the book's currency.");
        checks.AddRange(included
            .SelectMany((line, j) => Enumerable.Range(0, window.Rows).Select(t => (line, t, Move: window.Returns[t, j])))
            .Where(static item => Math.Abs(item.Move) >= CheckMove)
            .OrderByDescending(static item => Math.Abs(item.Move))
            .Take(10)
            .Select(item => string.Create(CultureInfo.InvariantCulture,
                $"{item.line.Symbol} moved {item.Move * 100d:+0.0;-0.0}% on {window.Ends[item.t]:yyyy-MM-dd} in the {item.line.Selected!.Source} bars. Confirm it is a real move and not an unadjusted split or a bad print.")));
        return checks;
    }

    private static IReadOnlyList<string> Limitations(HoldingsLossStudyRequest request, IReadOnlyList<Line> lines)
    {
        var limitations = new List<string>
        {
            "The study asks what today's holdings would have done on past days. It is not what the account earned on those days, and not a forecast: a loss larger than any stored one can happen.",
            "Each move is one session, close to close, on a holding kept unchanged. Trading, financing, intraday moves and the cost of selling are left out.",
            request.PriceBasis == Tokens.BasisAdjusted
                ? "Adjusted closes carry the provider's own adjustment as of when they were stored. Split-adjusted closes still leave dividends out, so an ex-dividend day reads as a small loss."
                : "Closes that are not adjusted leave dividends out and show a split as a loss.",
            "Stored bars are read as they stand now, including any later revision."
        };
        if (lines.Any(static line => line.ValuedAt == Tokens.ValuedAtStoredClose))
            limitations.Add("Holdings without a current mark are valued at their latest stored close, dated beside each one.");
        if (lines.Any(static line => !line.Held))
            limitations.Add("A traded symbol that is not held is valued as one unit of price per unit of quantity.");
        if (lines.Any(static line => line is { Held: true, CurrencyKnown: false }))
            limitations.Add("Holdings whose trading currency is not recorded are taken to trade in the book's currency.");
        return limitations;
    }

    private static string Summarize(HoldingsLossMeasureDto measure, Window<Line> window, decimal confidence, string? currency, int held, int left)
    {
        var unit = currency ?? "(currency not stated)";
        var scope = held == 0 ? "the trades on their own" : left == 0 ? "today's holdings" : $"{held - left} of today's {held} holdings";
        var average = measure.ExpectedShortfall >= 0d
            ? $"would have lost {Money(measure.ExpectedShortfall)} {unit} on average"
            : $"would still have gained {Money(-measure.ExpectedShortfall)} {unit} on average";
        return $"On the worst {Percent(1m - confidence)} of {window.Rows} past sessions, {scope} {average}.";
    }

    private static string Money(double value) => value.ToString("#,##0.00", CultureInfo.InvariantCulture);

    private static string Percent(decimal value) => (value * 100m).ToString("0.##", CultureInfo.InvariantCulture) + "%";

    private static string Digest(IReadOnlyList<Line> lines, IReadOnlyList<Line> included, Window<Line> window, HoldingsLossStudyRequest request)
    {
        var text = new StringBuilder("holdings-loss-study/1\n")
            .Append(CultureInfo.InvariantCulture, $"{request.PriceBasis}|{request.Confidence}\n");
        foreach (var line in lines.Where(static line => line.Excluded is not null))
            text.Append(CultureInfo.InvariantCulture, $"left out|{line.Symbol}|{line.Quantity}|{line.Value}\n");
        foreach (var line in included)
            text.Append(CultureInfo.InvariantCulture, $"{line.Symbol}|{line.Selected!.Source}|{line.Value}|{line.Proposed}\n");
        for (var t = 0; t < window.Rows; t++)
        {
            text.Append(CultureInfo.InvariantCulture, $"{window.Starts[t]:yyyy-MM-dd}|{window.Ends[t]:yyyy-MM-dd}");
            for (var j = 0; j < included.Count; j++)
                text.Append(CultureInfo.InvariantCulture, $"|{window.Returns[t, j]:R}");
            text.Append('\n');
        }

        return Sha256Digest.ComputeUtf8(text.ToString());
    }

    private static string Normalise(string symbol) => symbol.Trim().ToUpperInvariant();

    private sealed record Reading(string Source, HistoricalPriceBasis Basis, IReadOnlyDictionary<DateOnly, double> Prices, DateOnly LastDate, decimal LastClose);

    private sealed record SourceSeries(Line Line, string Source, Reading Reading);

    private sealed record Window<T>(IReadOnlyList<T> Members, DateOnly[] Starts, DateOnly[] Ends, double[,] Returns, int Skipped)
        where T : class
    {
        public int Rows => Ends.Length;
    }

    private sealed record Measured(HoldingsLossMeasureDto Dto, TailAttribution Tail, double?[] Volatility, double[] Changes);

    /// <summary>A holding while it is being read. Reference identity: two lines never compare equal.</summary>
    private sealed class Line(string symbol, decimal quantity, decimal valuePerQuote, decimal? value, bool held)
    {
        public string Symbol { get; } = symbol;
        public decimal Quantity { get; } = quantity;
        public decimal ValuePerQuote { get; } = valuePerQuote;
        public bool Held { get; } = held;
        public decimal? Value { get; set; } = value;
        public decimal? UnitValue { get; set; }
        public decimal? Proposed { get; set; }
        public string? ValuedAt { get; set; } = value.HasValue ? Tokens.ValuedAtMark : null;
        public DateOnly? ValuedOn { get; set; }
        public string? Excluded { get; set; }
        public Guid? SecurityId { get; set; }
        public bool CurrencyKnown { get; set; }
        public DateOnly? UnidentifiedOn { get; set; }
        public Reading? Selected { get; set; }
        public IReadOnlyList<string> StoredSources { get; set; } = [];
        public List<Reading> Readings { get; } = [];

        public Reading? ReadingFrom(string source) =>
            Readings.FirstOrDefault(reading => reading.Source.Equals(source, StringComparison.OrdinalIgnoreCase));

        public HoldingsLossHoldingDto ToDto(decimal? proposed) => new(
            Symbol, Quantity, Value, ValuedAt, ValuedOn, Selected?.Source, Selected?.Basis.ToString(), StoredSources, Excluded, null, null, proposed, null);
    }
}
