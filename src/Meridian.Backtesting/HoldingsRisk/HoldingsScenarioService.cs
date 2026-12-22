using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;
using Meridian.FSharp.Pricing;
using Meridian.FSharp.Risk;
using Tokens = Meridian.Contracts.Workstation.HoldingsScenarioTokens;

namespace Meridian.Backtesting.HoldingsRisk;

/// <summary>A price and when it was observed; the time is null when its source does not say.</summary>
public readonly record struct ScenarioMark(decimal Price, DateTimeOffset? ObservedAt);

/// <summary>One current holding, as the host's authorized portfolio read values it.</summary>
/// <param name="ValuePerQuote">Money one unit of quantity is worth per 1.0 of quoted price.</param>
/// <param name="MarketValue">Signed value at the mark the portfolio page shows; null when it has none.</param>
public sealed record HoldingsScenarioPosition(string Symbol, decimal Quantity, decimal ValuePerQuote, decimal? MarketValue, DateTimeOffset? ObservedAt = null);

/// <summary>The book a scenario starts from. It is a copy: nothing here can reach the portfolio.</summary>
/// <param name="ResolveMark">Current mark of a symbol the book does not hold; null when there is none.</param>
public sealed record HoldingsScenarioBook(
    IReadOnlyList<HoldingsScenarioPosition> Positions,
    string? Currency,
    decimal? PortfolioValue,
    Func<string, ScenarioMark?> ResolveMark);

/// <summary>
/// Reprices today's holdings under hypothetical prices, volatility, interest rates and time: how much
/// they would gain or lose, which factor caused it, how that varies, what fall in prices reaches a
/// chosen loss, and how a trade would change all of it.
/// </summary>
/// <remarks>
/// <para>
/// Options are repriced in full, not approximated by delta. Each option's volatility is solved from
/// its own mark, so the starting point is the value the portfolio page shows. The arithmetic is in
/// <see cref="HoldingScenarios"/>; this service decides what may be priced, and says what may not.
/// </para>
/// <para>
/// A holding that cannot be repriced is left out by name. Its change is never taken as zero.
/// </para>
/// </remarks>
public sealed partial class HoldingsScenarioService(StrategyBuilderDiscoveryService references, TimeProvider? clock = null)
{
    public const string ModelVersion = "holdings-scenario/1";
    public const int MaximumHoldings = 500;
    public const int MaximumTrades = 20;
    public const int MaximumSymbolMoves = 50;

    /// <summary>Tree steps for options that can be exercised early.</summary>
    internal const int AmericanSteps = 128;

    private const decimal MaximumTradeQuantity = 1_000_000_000m;
    private const double DaysPerYear = 365d;
    private const decimal SearchFrom = -0.95m;
    private const decimal SearchTo = 1m;
    private const decimal SearchStep = 0.01m;
    private static readonly TimeSpan MarksApart = TimeSpan.FromHours(1);
    private static readonly decimal[] GridPrices = [-40m, -30m, -20m, -10m, 0m, 10m, 20m];
    private static readonly decimal[] GridVolatilities = [-10m, 0m, 10m, 20m, 30m];
    private static readonly HashSet<string> PricedAsShares = new(StringComparer.OrdinalIgnoreCase) { SecurityAssetClassNames.Equity, "ETF", SecurityAssetClassNames.InvestmentFund, SecurityAssetClassNames.CryptoCurrency };
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static readonly int Concurrency = Math.Clamp(Environment.ProcessorCount - 1, 1, 4);

    // Cash-settled index options that can only be exercised at expiry, and the index each follows.
    private static readonly Dictionary<string, string> EuropeanIndexRoots = new(StringComparer.Ordinal)
    {
        ["SPX"] = "SPX",
        ["SPXW"] = "SPX",
        ["XSP"] = "XSP",
        ["NDX"] = "NDX",
        ["NDXP"] = "NDX",
        ["RUT"] = "RUT",
        ["RUTW"] = "RUT",
        ["DJX"] = "DJX",
        ["XEO"] = "OEX"
    };

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>Why a request cannot be evaluated, or null when it can.</summary>
    public static string? Validate(HoldingsScenarioRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.PriceChangePercent is < -99m or > 500m)
            return "The price change must be between -99% and +500%.";
        if (request.VolatilityChangePoints is < -100m or > 200m)
            return "The volatility change must be between -100 and +200 points.";
        if (request.RateChangeBasisPoints is < -1000m or > 1000m)
            return "The interest rate change must be between -1,000 and +1,000 basis points.";
        if (request.DaysLater is < 0 or > 365)
            return "The days that pass must be between 0 and 365.";
        if (request.OptionRatePercent is < -5m or > 25m)
            return "The interest rate for options must be between -5% and 25%.";
        if (request.OptionDividendYieldPercent is < 0m or > 25m)
            return "The dividend yield for options must be between 0% and 25%.";
        if (request.LossLimitPercent is <= 0m or > 100m)
            return "The loss to look for must be above 0% and at most 100% of portfolio value.";

        var moves = request.SymbolMoves ?? [];
        if (moves.Count > MaximumSymbolMoves)
            return $"Give at most {MaximumSymbolMoves} symbols their own price change.";
        if (moves.Any(static move => move is null || string.IsNullOrWhiteSpace(move.Symbol) || move.PriceChangePercent is < -99m or > 500m))
            return "Each symbol's price change needs a symbol and a change between -99% and +500%.";
        if (moves.Any(static move => OptionSymbol().IsMatch(Normalise(move.Symbol))))
            return "Give a price change to the underlying symbol, not to an option. Its options follow it.";
        if (moves.Select(static move => Normalise(move.Symbol)).Distinct(StringComparer.Ordinal).Count() != moves.Count)
            return "Name each symbol once in the price changes.";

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

    /// <summary>Evaluates <paramref name="request"/> on <paramref name="book"/>.</summary>
    /// <exception cref="ArgumentException">The request is not valid; see <see cref="Validate"/>.</exception>
    /// <exception cref="OperationCanceledException">The evaluation was cancelled; no partial result is returned.</exception>
    public async Task<HoldingsScenarioDto> EvaluateAsync(HoldingsScenarioBook book, HoldingsScenarioRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(book);
        if (Validate(request) is { } invalid)
            throw new ArgumentException(invalid, nameof(request));

        request = request with
        {
            SymbolMoves = [.. (request.SymbolMoves ?? []).Select(static move => move with { Symbol = Normalise(move.Symbol) })],
            Trades = [.. (request.Trades ?? []).Select(static trade => trade with { Symbol = Normalise(trade.Symbol) })]
        };
        var now = _clock.GetUtcNow();
        var trades = request.Trades!.ToDictionary(static trade => trade.Symbol, static trade => trade.Quantity, StringComparer.Ordinal);
        var lines = book.Positions
            .Where(static position => position.Quantity != 0m)
            .Select(static position => new Line(Normalise(position.Symbol), position.Quantity, position.ValuePerQuote, held: true)
            {
                Value = position.MarketValue,
                ObservedAt = position.ObservedAt
            })
            .ToList();
        foreach (var symbol in trades.Keys.Where(symbol => lines.All(line => line.Symbol != symbol)))
            lines.Add(new Line(symbol, 0m, OptionSymbol().IsMatch(symbol) ? OptionContractSizing.DefaultContractMultiplier : 1m, held: false));

        HoldingsScenarioDto Nothing(string summary) => new(
            Tokens.StatusUnavailable, summary, ModelVersion, now, book.Currency, book.PortfolioValue, request, null, null, null, null, null, null,
            [.. lines.Select(static line => line.ToDto(null, null, null))], null, null, null, [], [], [], null);

        if (lines.Count == 0)
            return Nothing("There are no holdings to evaluate in this scope.");
        if (lines.Count > MaximumHoldings)
            return Nothing($"{lines.Count} holdings exceed the limit of {MaximumHoldings} for one scenario.");

        // One price per underlying: a held share's own mark first, so its options start from the same observation.
        var spots = new Dictionary<string, ScenarioMark?>(StringComparer.Ordinal);
        foreach (var line in lines.Where(static line => line is { Held: true, Value: not null } && !OptionSymbol().IsMatch(line.Symbol)))
            spots.TryAdd(line.Symbol, new ScenarioMark(line.Value!.Value / (line.Quantity * line.ValuePerQuote), line.ObservedAt));
        ScenarioMark? Spot(string symbol)
        {
            if (!spots.TryGetValue(symbol, out var mark))
                spots[symbol] = mark = book.ResolveMark(symbol);
            return mark is { Price: > 0m } ? mark : null;
        }

        foreach (var line in lines)
            Prepare(line, Spot, book.ResolveMark);
        await Parallel.ForEachAsync(lines, new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = ct },
            async (line, token) =>
            {
                var card = await references.ResolveAsync(line.Symbol, DateOnly.FromDateTime(now.UtcDateTime), token).ConfigureAwait(false);
                Admit(line, card, book.Currency, now, (double)request.OptionRatePercent / 100d, (double)request.OptionDividendYieldPercent / 100d);
            }).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var held = lines.Where(static line => line.Held).ToArray();
        var left = held.Where(static line => line.Excluded is not null).ToArray();
        if (held.Length > 0 ? left.Length == held.Length : lines.All(static line => line.Excluded is not null))
            return Nothing("None of the holdings could be repriced. Each one's reason is listed.");

        var included = lines.Where(static line => line.Excluded is null).ToArray();
        var currencies = included.Select(static line => line.Currency).OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (book.Currency is null && currencies.Length > 1)
            return Nothing($"The book does not state its currency and its holdings trade in {string.Join(" and ", currencies)}, so their changes cannot be added together.");
        foreach (var line in included)
            line.ProposedQuantity = line.Quantity;
        foreach (var (symbol, quantity) in trades)
        {
            if (included.FirstOrDefault(line => line.Symbol == symbol) is { } traded)
                traded.ProposedQuantity += quantity;
        }

        var refused = lines.Where(line => trades.ContainsKey(line.Symbol) && line.Excluded is not null).ToArray();
        var proposing = trades.Count > 0 && refused.Length == 0;

        var overrides = request.SymbolMoves!.ToDictionary(static move => move.Symbol, static move => move.PriceChangePercent, StringComparer.Ordinal);
        var move = new HoldingMove(request.PriceChangePercent / 100m, (double)request.VolatilityChangePoints / 100d, request.RateChangeBasisPoints, request.DaysLater / DaysPerYear);
        foreach (var line in included)
        {
            line.Move = overrides.TryGetValue(line.Underlying!, out var own) ? With(move, own / 100m) : move;
            line.Effects = HoldingScenarios.Effects(line.Exposure!, line.UnitNow, HoldingScenarios.Delta(line.Exposure!), line.Move);
        }

        // Every unit is repriced once per move and scaled by both sets of quantities.
        var seen = new Dictionary<HoldingMove, (decimal Now, decimal Proposed)>();
        (decimal Now, decimal Proposed) Total(HoldingMove uniform)
        {
            if (seen.TryGetValue(uniform, out var known))
                return known;
            ct.ThrowIfCancellationRequested();
            var changes = new decimal[included.Length];
            Parallel.For(0, included.Length, new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = ct },
                i => changes[i] = HoldingScenarios.Change(included[i].Exposure!, included[i].UnitNow, uniform) * included[i].ValuePerQuote);
            decimal current = 0m, proposed = 0m;
            for (var i = 0; i < included.Length; i++)
            {
                current += changes[i] * included[i].Quantity;
                proposed += changes[i] * included[i].ProposedQuantity;
            }

            return seen[uniform] = (current, proposed);
        }

        var hasOptions = included.Any(static line => line.IsOption);
        var volatilities = hasOptions ? GridVolatilities : [0m];
        var grid = new HoldingsScenarioGridDto(GridPrices, volatilities,
        [
            .. GridPrices.Select(price => (IReadOnlyList<HoldingsScenarioCellDto>)
            [
                .. volatilities.Select(volatility =>
                {
                    var (current, proposed) = Total(new HoldingMove(price / 100m, (double)volatility / 100d, move.RateBps, move.YearsLater));
                    return new HoldingsScenarioCellDto(Round(current), proposing ? Round(proposed) : null);
                })
            ])
        ]);

        HoldingsScenarioLossLimitDto? limit = null;
        string? limitUnavailable = null;
        if (request.LossLimitPercent is { } percent)
        {
            if (book.PortfolioValue is > 0m and var worth)
            {
                var loss = worth * percent / 100m;
                HoldingsScenarioBreachDto Find(bool after, decimal towards) =>
                    Breach(HoldingScenarios.FindBreach(price => after ? Total(With(move, price)).Proposed : Total(With(move, price)).Now, loss, towards, SearchStep));
                limit = new HoldingsScenarioLossLimitDto(percent, Round(loss), SearchFrom * 100m, SearchTo * 100m,
                    Find(false, SearchFrom), Find(false, SearchTo),
                    proposing ? Find(true, SearchFrom) : null, proposing ? Find(true, SearchTo) : null);
            }
            else
            {
                limitUnavailable = "The portfolio's value is unknown or not positive, so a percentage of it is not a loss to look for.";
            }
        }

        var currentMeasure = Measure(included, static line => line.Quantity, book.PortfolioValue);
        var gross = held.All(static line => line.Value.HasValue) ? held.Sum(static line => Math.Abs(line.Value!.Value)) : (decimal?)null;
        var marks = included.SelectMany(static line => line.IsOption ? new[] { line.ObservedAt, line.SpotObservedAt } : [line.ObservedAt]).ToArray();
        var timed = marks.All(static mark => mark.HasValue);
        return new HoldingsScenarioDto(
            left.Length == 0 ? Tokens.StatusEvaluated : Tokens.StatusPartial,
            Summarize(request, currentMeasure, book.Currency, held.Length, left.Length, proposing),
            ModelVersion,
            now,
            book.Currency,
            book.PortfolioValue,
            request,
            timed ? marks.Min() : null,
            timed ? marks.Max() : null,
            gross > 0m ? Round(held.Where(static line => line.Excluded is null).Sum(static line => Math.Abs(line.Value!.Value)) / gross.Value) : null,
            currentMeasure,
            proposing ? Measure(included, static line => line.ProposedQuantity, book.PortfolioValue) : null,
            refused.Length == 0 ? null : $"The trades were not compared: {string.Join(" ", refused.Select(static line => $"{line.Symbol}: {line.Excluded}"))}",
            [.. lines.Select(line => line.Excluded is not null
                ? line.ToDto(null, null, null)
                : line.ToDto(
                    Round(line.Effects.Total * line.ValuePerQuote * line.Quantity),
                    trades.Count > 0 ? line.ProposedQuantity : null,
                    trades.Count > 0 ? Round(line.Effects.Total * line.ValuePerQuote * line.ProposedQuantity) : null))],
            grid,
            limit,
            limitUnavailable,
            Checks(included, overrides, request),
            Methodology(hasOptions, request),
            Limitations(included, hasOptions),
            Digest(lines, request, book));
    }

    // ------------------------------------------------------------------ //
    //  What may be priced                                                  //
    // ------------------------------------------------------------------ //

    /// <summary>Finds the prices a line needs. Not thread safe: the mark reader is shared.</summary>
    private static void Prepare(Line line, Func<string, ScenarioMark?> spot, Func<string, ScenarioMark?> resolve)
    {
        if (!line.Held && resolve(line.Symbol) is { Price: > 0m } mark)
        {
            line.UnitQuote = mark.Price;
            line.ObservedAt = mark.ObservedAt;
            line.Value = 0m;
        }
        else if (line.Held && line.Value is { } value)
        {
            line.UnitQuote = value / (line.Quantity * line.ValuePerQuote);
        }

        if (OptionSymbol().Match(line.Symbol) is not { Success: true } match)
        {
            line.Underlying = line.Symbol;
            line.Spot = line.UnitQuote;
            return;
        }

        line.IsOption = true;
        var root = match.Groups["root"].Value;
        line.Root = root;
        line.European = EuropeanIndexRoots.TryGetValue(root, out var index);
        line.Underlying = index ?? root;
        line.Right = match.Groups["right"].Value == "C" ? OptionKind.Call : OptionKind.Put;
        line.Strike = decimal.Parse(match.Groups["strike"].Value, CultureInfo.InvariantCulture) / 1000m;
        line.Expires = DateOnly.TryParseExact(match.Groups["expiry"].Value, "yyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var expires) ? expires : null;
        if (spot(line.Underlying) is { } underlying)
        {
            line.Spot = underlying.Price;
            line.SpotObservedAt = underlying.ObservedAt;
        }
    }

    private static void Admit(Line line, StrategyBuilderInstrumentCard? card, string? bookCurrency, DateTimeOffset now, double rate, double yield)
    {
        line.Identified = card is not null;
        line.Currency = card?.Currency?.ToUpperInvariant() ?? (line.IsOption ? "USD" : null);
        line.Excluded = Refusal(line, card, bookCurrency);
        if (line.Excluded is not null)
            return;
        if (!line.IsOption)
        {
            line.Exposure = UnitExposure.NewShare(line.UnitQuote!.Value);
            line.UnitNow = line.UnitQuote.Value;
            return;
        }

        var expiry = line.Expires!.Value.ToDateTime(new TimeOnly(16, 0));
        var years = (new DateTimeOffset(expiry, NewYork.GetUtcOffset(expiry)) - now).TotalDays / DaysPerYear;
        if (years <= 0d)
        {
            line.Excluded = $"It expired on {line.Expires:yyyy-MM-dd}.";
            return;
        }

        var steps = line.European ? 0 : AmericanSteps;
        var (quote, spot, strike) = ((double)line.UnitQuote!.Value, (double)line.Spot!.Value, (double)line.Strike);
        var tolerance = Math.Max(1e-9, spot * 1e-10);
        var solved = line.European
            ? BlackScholes.ImpliedVolatility(line.Right, quote, spot, strike, rate, yield, years, tolerance, 200)
            : BinomialTree.ImpliedVolatility(line.Right, quote, spot, strike, rate, yield, years, steps, tolerance);
        if (solved.Volatility is not { } volatility)
        {
            line.Excluded = string.Create(CultureInfo.InvariantCulture,
                $"No volatility explains its price of {line.UnitQuote:0.00##} with {line.Underlying} at {line.Spot:0.00##}, a {rate * 100d:0.##}% interest rate and a {yield * 100d:0.##}% dividend yield. The yield or rate may be wrong for it, the two prices may be from different times, or it may be worth only its exercise value.");
            return;
        }

        line.Years = years;
        line.Volatility = volatility;
        line.Exposure = UnitExposure.NewOption(new OptionSpec(line.Right, spot, strike, rate, yield, volatility, years), steps);
        line.UnitNow = HoldingScenarios.Value(line.Exposure);
    }

    /// <summary>Why a line may not be repriced, before any model is asked.</summary>
    private static string? Refusal(Line line, StrategyBuilderInstrumentCard? card, string? bookCurrency)
    {
        // An OCC contract trades in dollars even when the Security Master does not hold it.
        var currency = line.Currency;
        if (bookCurrency is not null && currency is not null && !currency.Equals(bookCurrency, StringComparison.OrdinalIgnoreCase))
            return $"It trades in {currency} and the book is in {bookCurrency}. No exchange rate is assumed.";

        if (line.IsOption)
        {
            if (line.Expires is null || line.Strike <= 0m)
                return "Its symbol does not state a valid expiry and strike.";
            if (!line.Root!.All(char.IsAsciiLetterUpper))
                return "Its contract was adjusted for a corporate action, so what it delivers is not known here.";
            if (line.Root is "VIX" or "VIXW")
                return "VIX options follow VIX futures, not the index, and their prices are not available here.";
        }
        else if (card?.AssetClass is { } assetClass && !PricedAsShares.Contains(assetClass))
        {
            return assetClass.Contains("Bond", StringComparison.OrdinalIgnoreCase)
                ? "It is a bond. Its value depends on rates and credit, not on this price change. An account's bond tools can stress it."
                : $"It is a {assetClass}. This scenario covers shares, funds, coins and the options on them.";
        }
        else if (line.ValuePerQuote != 1m)
        {
            return "Its price is quoted per contract or as a percentage of face value, and what it is cannot be confirmed here.";
        }

        if (line.UnitQuote is not > 0m)
            return line.Held ? "It has no current price on this page." : "It has no current price.";
        if (line.IsOption && line.Spot is not > 0m)
            return $"{line.Underlying} has no current price, so the option cannot be repriced.";
        return null;
    }

    // ------------------------------------------------------------------ //
    //  Figures                                                             //
    // ------------------------------------------------------------------ //

    private static HoldingMove With(HoldingMove move, decimal priceReturn) => new(priceReturn, move.VolatilityChange, move.RateBps, move.YearsLater);

    private static HoldingsScenarioMeasureDto Measure(IReadOnlyList<Line> lines, Func<Line, decimal> quantity, decimal? portfolioValue)
    {
        decimal Sum(Func<MoveEffects, decimal> effect) => Round(lines.Sum(line => effect(line.Effects) * line.ValuePerQuote * quantity(line)));
        var change = Sum(static effects => effects.Total);
        return new HoldingsScenarioMeasureDto(
            change,
            portfolioValue > 0m ? Math.Round(change / portfolioValue.Value, 6, MidpointRounding.AwayFromZero) : null,
            Sum(static effects => effects.Price),
            Sum(static effects => effects.Volatility),
            Sum(static effects => effects.Rate),
            Sum(static effects => effects.Time),
            Sum(static effects => effects.Interaction),
            Sum(static effects => effects.DeltaOnly));
    }

    private static HoldingsScenarioBreachDto Breach(Breach found) => found.Status switch
    {
        BreachStatus.Reached => new(Tokens.BreachReached, Math.Round(found.PriceReturn!.Value * 100m, 2, MidpointRounding.AwayFromZero)),
        BreachStatus.AlreadyReached => new(Tokens.BreachAlready, 0m),
        _ => new(Tokens.BreachNotReached, null)
    };

    private static decimal Round(decimal value) => Math.Round(value, 4, MidpointRounding.AwayFromZero);

    // ------------------------------------------------------------------ //
    //  Presentation                                                        //
    // ------------------------------------------------------------------ //

    private static IReadOnlyList<string> Checks(IReadOnlyList<Line> included, IReadOnlyDictionary<string, decimal> overrides, HoldingsScenarioRequest request)
    {
        var checks = new List<string>();
        var apart = included.Where(static line => line is { IsOption: true, ObservedAt: not null, SpotObservedAt: not null }
            && (line.ObservedAt.Value - line.SpotObservedAt.Value).Duration() > MarksApart).Select(static line => line.Symbol).ToArray();
        if (apart.Length > 0)
            checks.Add($"The prices of {string.Join(", ", apart)} and of what they follow were observed more than an hour apart. Their implied volatility, and so their change, may be wrong.");
        var untimed = included.Where(static line => line.IsOption && (line.ObservedAt is null || line.SpotObservedAt is null)).Select(static line => line.Symbol).ToArray();
        if (untimed.Length > 0)
            checks.Add($"The source does not say when the prices behind {string.Join(", ", untimed)} were observed. If they are from different times, the implied volatility may be wrong.");
        var extreme = included.Where(static line => line.Volatility is > 2d or < 0.03d).ToArray();
        if (extreme.Length > 0)
            checks.Add($"Check the marks of {string.Join(", ", extreme.Select(line => string.Create(CultureInfo.InvariantCulture, $"{line.Symbol} (implied volatility {line.Volatility * 100d:0.#}%)")))}. A stale or one-sided quote can cause this.");
        var stopped = included.Where(static line => HoldingScenarios.StopsAtFloor(line.Exposure!, line.Move)).Select(static line => line.Symbol).ToArray();
        if (stopped.Length > 0)
            checks.Add($"The volatility used for {string.Join(", ", stopped)} was kept at the lowest the model can use, 1% or a little more.");
        var lowest = included.Where(line => line.Volatility * 100d + (double)GridVolatilities[0] < HoldingScenarios.VolatilityFloor * 100d).Select(static line => line.Symbol).ToArray();
        if (lowest.Length > 0)
            checks.Add($"In the grid, {string.Join(", ", lowest)} cannot fall {-GridVolatilities[0]:0} points in volatility and is kept at the lowest the model can use.");
        var assumed = included.Where(static line => line is { IsOption: false, Identified: false }).Select(static line => line.Symbol).ToArray();
        if (assumed.Length > 0)
            checks.Add($"{string.Join(", ", assumed)}: not found in the Security Master, so taken to be a share in the book's currency.");
        var unused = overrides.Keys.Where(symbol => included.All(line => line.Underlying != symbol)).ToArray();
        if (unused.Length > 0)
            checks.Add($"The price change for {string.Join(", ", unused)} had no effect: nothing in the figures follows it.");
        if (request.DaysLater > 0 && included.Where(line => line.IsOption && line.Years * DaysPerYear <= request.DaysLater).Select(static line => line.Symbol).ToArray() is { Length: > 0 } expired)
            checks.Add($"{string.Join(", ", expired)} would have expired by then and count at exercise value. Exercise and assignment are not modeled.");
        return checks;
    }

    private static string[] Methodology(bool hasOptions, HoldingsScenarioRequest request)
    {
        var method = new List<string>
        {
            "Shares, funds and coins change in proportion to their price.",
            "Each effect changes one factor alone from today's values. The part that appears only when factors change together is shown as its own line.",
            "The grid and the loss search move every symbol by the same amount and hold the scenario's interest rate change and days. The loss search tries each 1% step and then narrows it down."
        };
        if (hasOptions)
        {
            method.Insert(1, string.Create(CultureInfo.InvariantCulture,
                $"Options are repriced in full. The volatility is the one that returns today's price at an assumed {request.OptionRatePercent:0.##}% interest rate and {request.OptionDividendYieldPercent:0.##}% dividend yield. Share and fund options use a {AmericanSteps}-step tree that allows early exercise; index options that cannot be exercised early use the Black-Scholes formula."));
        }

        if (request.Trades!.Count > 0)
            method.Add("Trades happen at today's price, so on their own they change no value. Fees, spread and any borrowing they need are left out.");
        return [.. method];
    }

    private static string[] Limitations(IReadOnlyList<Line> included, bool hasOptions)
    {
        var limits = new List<string>
        {
            "This is a what-if on assumptions you chose. It is not a forecast, a balance or a margin figure, and no order or risk limit reads it.",
            "Cash and borrowing stay as they are. Financing cost and margin calls are in Margin control.",
            "Every holding moves by the change given, unless you name a different one. Real falls are uneven."
        };
        if (hasOptions)
        {
            limits.Add("One dividend yield applies to every option, paid evenly over the year. One volatility change applies to every strike and expiry. In a real fall, near expiries usually move more.");
            limits.Add("Early assignment of options you sold is not modeled.");
        }

        if (included.Any(static line => !line.Held && line.IsOption))
            limits.Add("An option that is not held is taken to cover 100 units.");
        return [.. limits];
    }

    private static string Summarize(HoldingsScenarioRequest request, HoldingsScenarioMeasureDto measure, string? currency, int held, int left, bool proposing)
    {
        static string Text(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
        var conditions = new List<string>
        {
            request.PriceChangePercent == 0m ? "prices stayed where they are"
                : Text($"prices {(request.PriceChangePercent < 0m ? "fell" : "rose")} {Math.Abs(request.PriceChangePercent):0.##}%")
        };
        if (request.SymbolMoves!.Count > 0)
            conditions[0] += Text($" ({string.Join(", ", request.SymbolMoves.Select(static move => Text($"{move.Symbol} {move.PriceChangePercent:+0.##;-0.##;0}%")))})");
        if (request.VolatilityChangePoints != 0m)
            conditions.Add(Text($"option volatility {(request.VolatilityChangePoints < 0m ? "fell" : "rose")} {Math.Abs(request.VolatilityChangePoints):0.##} points"));
        if (request.RateChangeBasisPoints != 0m)
            conditions.Add(Text($"interest rates {(request.RateChangeBasisPoints < 0m ? "fell" : "rose")} {Math.Abs(request.RateChangeBasisPoints):0.##} basis points"));
        if (request.DaysLater > 0)
            conditions.Add(Text($"{request.DaysLater} {(request.DaysLater == 1 ? "day" : "days")} passed"));
        var scope = held == 0 ? "the trades on their own" : left == 0 ? "today's holdings" : $"{held - left} of today's {held} holdings";
        var outcome = held == 0 ? proposing ? "are shown after the trades" : "could not all be repriced"
            : measure.Change == 0m ? "would not change in value"
            : Text($"would {(measure.Change < 0m ? "lose" : "gain")} {Math.Abs(measure.Change):#,##0.00} {currency ?? "(currency not stated)"}");
        return $"If {string.Join(" and ", conditions)}, {scope} {outcome}.";
    }

    private static string Digest(IReadOnlyList<Line> lines, HoldingsScenarioRequest request, HoldingsScenarioBook book)
    {
        var text = new StringBuilder(ModelVersion).Append('\n').Append(CultureInfo.InvariantCulture,
            $"{book.Currency}|{Plain(book.PortfolioValue)}|{Plain(request.PriceChangePercent)}|{Plain(request.VolatilityChangePoints)}|{Plain(request.RateChangeBasisPoints)}|{request.DaysLater}|{Plain(request.OptionRatePercent)}|{Plain(request.OptionDividendYieldPercent)}|{Plain(request.LossLimitPercent)}\n");
        foreach (var move in request.SymbolMoves!.OrderBy(static move => move.Symbol, StringComparer.Ordinal))
            text.Append(CultureInfo.InvariantCulture, $"move|{move.Symbol}|{Plain(move.PriceChangePercent)}\n");
        foreach (var trade in request.Trades!.OrderBy(static trade => trade.Symbol, StringComparer.Ordinal))
            text.Append(CultureInfo.InvariantCulture, $"trade|{trade.Symbol}|{Plain(trade.Quantity)}\n");
        foreach (var line in lines.OrderBy(static line => line.Symbol, StringComparer.Ordinal).ThenBy(static line => line.Quantity))
            text.Append(CultureInfo.InvariantCulture, $"{line.Symbol}|{Plain(line.Quantity)}|{Plain(line.ValuePerQuote)}|{Plain(line.UnitQuote)}|{Plain(line.Spot)}|{line.Volatility:R}|{line.Excluded}\n");
        return Sha256Digest.ComputeUtf8(text.ToString());
    }

    // 100 and 100.00 are the same input.
    private static string Plain(decimal? value) => value?.ToString("0.############################", CultureInfo.InvariantCulture) ?? "none";

    // Some brokers pad an option's root with spaces. Only an option symbol is compacted.
    private static string Normalise(string symbol)
    {
        var trimmed = symbol.Trim().ToUpperInvariant();
        var compact = Whitespace().Replace(trimmed, string.Empty);
        return OptionSymbol().IsMatch(compact) ? compact : trimmed;
    }

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();

    // OCC option symbol without padding. Digits in the root mark an adjusted contract, which is refused by name.
    [GeneratedRegex(@"^(?<root>[A-Z0-9.]{1,6}?)(?<expiry>[0-9]{6})(?<right>[CP])(?<strike>[0-9]{8})$", RegexOptions.CultureInvariant)]
    private static partial Regex OptionSymbol();

    /// <summary>A holding while it is being priced. Reference identity: two lines never compare equal.</summary>
    private sealed class Line(string symbol, decimal quantity, decimal valuePerQuote, bool held)
    {
        public string Symbol { get; } = symbol;
        public decimal Quantity { get; } = quantity;
        public decimal ValuePerQuote { get; } = valuePerQuote;
        public bool Held { get; } = held;
        public decimal? Value { get; set; }
        public decimal? UnitQuote { get; set; }
        public DateTimeOffset? ObservedAt { get; set; }
        public bool IsOption { get; set; }
        public bool Identified { get; set; }
        public string? Currency { get; set; }
        public bool European { get; set; }
        public string? Root { get; set; }
        public string? Underlying { get; set; }
        public decimal? Spot { get; set; }
        public DateTimeOffset? SpotObservedAt { get; set; }
        public OptionKind Right { get; set; }
        public decimal Strike { get; set; }
        public DateOnly? Expires { get; set; }
        public double Years { get; set; }
        public double? Volatility { get; set; }
        public UnitExposure? Exposure { get; set; }
        public decimal UnitNow { get; set; }
        public decimal ProposedQuantity { get; set; }
        public HoldingMove Move { get; set; }
        public MoveEffects Effects { get; set; }
        public string? Excluded { get; set; }

        public HoldingsScenarioHoldingDto ToDto(decimal? change, decimal? proposedQuantity, decimal? proposedChange)
        {
            var priced = Excluded is null && Exposure is not null;
            return new HoldingsScenarioHoldingDto(
                Symbol, Quantity, Value is { } value ? Round(value) : null,
                priced ? IsOption ? Tokens.KindOption : Tokens.KindShare : null,
                Underlying, Spot, priced ? Move.PriceReturn * 100m : null,
                priced && Volatility is { } now ? Math.Round((decimal)now, 6) : null,
                priced && IsOption ? Math.Round((decimal)HoldingScenarios.VolatilityUnder(Exposure!, Move), 6) : null,
                Expires, change, proposedQuantity, proposedChange, Excluded);
        }
    }
}
