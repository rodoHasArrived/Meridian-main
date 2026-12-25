using System.Globalization;
using System.Text;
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
/// <param name="Cash">Cash in the book's currency, negative when borrowed; null when it is not known.</param>
public sealed record HoldingsScenarioBook(
    IReadOnlyList<HoldingsScenarioPosition> Positions,
    string? Currency,
    decimal? PortfolioValue,
    Func<string, ScenarioMark?> ResolveMark,
    decimal? Cash = null);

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

    private const decimal MaximumTradeQuantity = 1_000_000_000m;
    private const decimal SearchFrom = -0.95m;
    private const decimal SearchTo = 1m;
    private const decimal SearchStep = 0.01m;
    private static readonly decimal[] GridPrices = [-40m, -30m, -20m, -10m, 0m, 10m, 20m];
    private static readonly decimal[] GridVolatilities = [-10m, 0m, 10m, 20m, 30m];
    private static readonly int Concurrency = Math.Clamp(Environment.ProcessorCount - 1, 1, 4);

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
        if (moves.Any(static move => HoldingPricing.OptionSymbol().IsMatch(HoldingPricing.Normalise(move.Symbol))))
            return "Give a price change to the underlying symbol, not to an option. Its options follow it.";
        if (moves.Select(static move => HoldingPricing.Normalise(move.Symbol)).Distinct(StringComparer.Ordinal).Count() != moves.Count)
            return "Name each symbol once in the price changes.";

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

    /// <summary>Evaluates <paramref name="request"/> on <paramref name="book"/>.</summary>
    /// <exception cref="ArgumentException">The request is not valid; see <see cref="Validate"/>.</exception>
    /// <exception cref="OperationCanceledException">The evaluation was cancelled; no partial result is returned.</exception>
    public async Task<HoldingsScenarioDto> EvaluateAsync(HoldingsScenarioBook book, HoldingsScenarioRequest request, CancellationToken ct = default) =>
        (await EvaluateAndCaptureAsync(book, request, ct).ConfigureAwait(false)).Result;

    /// <summary>The same, with everything it read, so the result can be reproduced later.</summary>
    public async Task<(HoldingsScenarioDto Result, HoldingsScenarioBaseline Baseline)> EvaluateAndCaptureAsync(
        HoldingsScenarioBook book, HoldingsScenarioRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(book);
        if (Validate(request) is { } invalid)
            throw new ArgumentException(invalid, nameof(request));

        var inputs = ScenarioInputs.Live(book, references, _clock.GetUtcNow());
        var result = await EvaluateAsync(inputs, Normalise(request), ct).ConfigureAwait(false);
        return (result, inputs.Capture());
    }

    private static HoldingsScenarioRequest Normalise(HoldingsScenarioRequest request) => request with
    {
        SymbolMoves = Normalise(request.SymbolMoves),
        Trades = Normalise(request.Trades)
    };

    private static HoldingsScenarioSymbolMoveDto[] Normalise(IReadOnlyList<HoldingsScenarioSymbolMoveDto>? moves) =>
        [.. (moves ?? []).Select(static move => move with { Symbol = HoldingPricing.Normalise(move.Symbol) })];

    private static HoldingsScenarioTradeDto[] Normalise(IReadOnlyList<HoldingsScenarioTradeDto>? trades) =>
        [.. (trades ?? []).Select(static trade => trade with { Symbol = HoldingPricing.Normalise(trade.Symbol) })];

    /// <summary>Holdings ready to reprice. <see cref="Problem"/> says why there are none, and is null otherwise.</summary>
    private sealed record Prepared(List<PricedHolding> Lines, PricedHolding[] Included, PricedHolding[] Left, int HeldCount, string? Problem);

    /// <summary>Prices the book and the traded symbols it does not hold, and leaves out by name what cannot be priced.</summary>
    /// <param name="traded">Normalised symbols.</param>
    /// <param name="refuse">
    /// Given when several choices are prepared together: why a traded symbol may not be priced, or null.
    /// A traded symbol is then judged on its own, so one choice never makes the others unavailable.
    /// </param>
    private static async Task<Prepared> PrepareAsync(ScenarioInputs inputs, IEnumerable<string> traded, decimal ratePercent, decimal yieldPercent, CancellationToken ct,
        Func<string, string?>? refuse = null)
    {
        var book = inputs.Book;
        var lines = HoldingPricing.Open(book, traded);
        Prepared Nothing(string problem) => new(lines, [], [.. lines.Where(static line => line.Held && line.Excluded is not null)], lines.Count(static line => line.Held), problem);

        if (lines.Count == 0)
            return Nothing("There are no holdings to evaluate in this scope.");
        var counted = refuse is null ? lines.Count : lines.Count(static line => line.Held);
        if (counted > MaximumHoldings)
            return Nothing($"{counted} holdings exceed the limit of {MaximumHoldings} for one scenario.");

        await HoldingPricing.PriceAsync(lines, book, inputs.References, inputs.Now, ratePercent, yieldPercent, ct).ConfigureAwait(false);

        var held = lines.Where(static line => line.Held).ToArray();
        if (refuse is not null)
            RefuseTraded(lines, held, book.Currency, refuse);
        var left = held.Where(static line => line.Excluded is not null).ToArray();
        if (held.Length > 0 ? left.Length == held.Length : lines.All(static line => line.Excluded is not null))
            return Nothing("None of the holdings could be repriced. Each one's reason is listed.");

        var included = lines.Where(static line => line.Excluded is null).ToArray();
        var currencies = included.Select(static line => line.Currency).OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (book.Currency is null && currencies.Length > 1)
            return Nothing($"The book does not state its currency and its holdings trade in {string.Join(" and ", currencies)}, so their changes cannot be added together.");
        foreach (var line in included)
            line.ProposedQuantity = line.Quantity;
        return new Prepared(lines, included, left, held.Length, null);
    }

    private static void RefuseTraded(IReadOnlyList<PricedHolding> lines, IReadOnlyList<PricedHolding> held, string? bookCurrency, Func<string, string?> refuse)
    {
        var currencies = held.Where(static line => line.Excluded is null).Select(static line => line.Currency).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        foreach (var line in lines.Where(static line => !line.Held))
        {
            line.Excluded = refuse(line.Symbol) ?? line.Excluded;
            if (line.Excluded is null && bookCurrency is null && currencies.Length == 1 && line.Currency is { } other && other != currencies[0])
                line.Excluded = $"It trades in {other} and the holdings trade in {currencies[0]}. No exchange rate is assumed.";
        }
    }

    /// <summary>Gives each holding its own move and works out what each factor does to one unit.</summary>
    private static HoldingMove ApplyMoves(IReadOnlyList<PricedHolding> included, HoldingsScenarioRequest request)
    {
        var overrides = Overrides(request.SymbolMoves);
        var move = Move(request.PriceChangePercent, request.VolatilityChangePoints, request.RateChangeBasisPoints, request.DaysLater);
        foreach (var line in included)
        {
            line.Move = overrides.TryGetValue(line.Underlying!, out var own) ? With(move, own / 100m) : move;
            line.Effects = HoldingScenarios.Effects(line.Exposure!, line.UnitNow, HoldingScenarios.Delta(line.Exposure!), line.Move);
        }

        return move;
    }

    private static Dictionary<string, decimal> Overrides(IReadOnlyList<HoldingsScenarioSymbolMoveDto>? moves) =>
        (moves ?? []).ToDictionary(static move => move.Symbol, static move => move.PriceChangePercent, StringComparer.Ordinal);

    private static HoldingMove Move(decimal pricePercent, decimal volatilityPoints, decimal rateBasisPoints, int days) =>
        new(pricePercent / 100m, (double)volatilityPoints / 100d, rateBasisPoints, days / HoldingPricing.DaysPerYear);

    /// <summary>Change in value when every symbol moves alike, for today's quantities and for the proposed ones.</summary>
    private static Func<HoldingMove, (decimal Now, decimal Proposed)> UniformTotals(PricedHolding[] included, CancellationToken ct)
    {
        // Every unit is repriced once per move and scaled by both sets of quantities.
        var seen = new Dictionary<HoldingMove, (decimal Now, decimal Proposed)>();
        return uniform =>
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
        };
    }

    private static (DateTimeOffset? From, DateTimeOffset? To) MarkTimes(IReadOnlyList<PricedHolding> included)
    {
        var marks = included.SelectMany(static line => line.IsOption ? new[] { line.ObservedAt, line.SpotObservedAt } : [line.ObservedAt]).ToArray();
        return marks.All(static mark => mark.HasValue) ? (marks.Min(), marks.Max()) : (null, null);
    }

    /// <summary>Gross value of the holdings in the figures over all gross value; null when any holding has no value.</summary>
    private static decimal? CoveredGrossShare(IReadOnlyList<PricedHolding> lines)
    {
        var held = lines.Where(static line => line.Held).ToArray();
        var gross = held.All(static line => line.Value.HasValue) ? held.Sum(static line => Math.Abs(line.Value!.Value)) : 0m;
        return gross > 0m ? Round(held.Where(static line => line.Excluded is null).Sum(static line => Math.Abs(line.Value!.Value)) / gross) : null;
    }

    private static async Task<HoldingsScenarioDto> EvaluateAsync(ScenarioInputs inputs, HoldingsScenarioRequest request, CancellationToken ct)
    {
        var (book, now) = (inputs.Book, inputs.Now);
        var trades = request.Trades!.ToDictionary(static trade => trade.Symbol, static trade => trade.Quantity, StringComparer.Ordinal);
        var (lines, included, left, heldCount, problem) = await PrepareAsync(inputs, trades.Keys, request.OptionRatePercent, request.OptionDividendYieldPercent, ct).ConfigureAwait(false);
        if (problem is not null)
            return new HoldingsScenarioDto(
                Tokens.StatusUnavailable, problem, ModelVersion, now, book.Currency, book.PortfolioValue, request, null, null, null, null, null, null,
                [.. lines.Select(static line => ToDto(line, null, null, null))], null, null, null, [], [], [], null);

        foreach (var (symbol, quantity) in trades)
        {
            if (included.FirstOrDefault(line => line.Symbol == symbol) is { } traded)
                traded.ProposedQuantity += quantity;
        }

        var refused = lines.Where(line => trades.ContainsKey(line.Symbol) && line.Excluded is not null).ToArray();
        var proposing = trades.Count > 0 && refused.Length == 0;
        var overrides = Overrides(request.SymbolMoves);
        var move = ApplyMoves(included, request);
        var total = UniformTotals(included, ct);

        var hasOptions = included.Any(static line => line.IsOption);
        var volatilities = hasOptions ? GridVolatilities : [0m];
        var grid = new HoldingsScenarioGridDto(GridPrices, volatilities,
        [
            .. GridPrices.Select(price => (IReadOnlyList<HoldingsScenarioCellDto>)
            [
                .. volatilities.Select(volatility =>
                {
                    var (current, proposed) = total(new HoldingMove(price / 100m, (double)volatility / 100d, move.RateBps, move.YearsLater));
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
                    Breach(HoldingScenarios.FindBreach(price => after ? total(With(move, price)).Proposed : total(With(move, price)).Now, loss, towards, SearchStep));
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
        var (pricesFrom, pricesTo) = MarkTimes(included);
        return new HoldingsScenarioDto(
            left.Length == 0 ? Tokens.StatusEvaluated : Tokens.StatusPartial,
            Summarize(request, currentMeasure, book.Currency, heldCount, left.Length, proposing),
            ModelVersion,
            now,
            book.Currency,
            book.PortfolioValue,
            request,
            pricesFrom,
            pricesTo,
            CoveredGrossShare(lines),
            currentMeasure,
            proposing ? Measure(included, static line => line.ProposedQuantity, book.PortfolioValue) : null,
            refused.Length == 0 ? null : $"The trades were not compared: {string.Join(" ", refused.Select(static line => $"{line.Symbol}: {line.Excluded}"))}",
            [.. lines.Select(line => line.Excluded is not null
                ? ToDto(line, null, null, null)
                : ToDto(line,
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
    //  Figures                                                             //
    // ------------------------------------------------------------------ //

    private static HoldingMove With(HoldingMove move, decimal priceReturn) => new(priceReturn, move.VolatilityChange, move.RateBps, move.YearsLater);

    private static HoldingsScenarioMeasureDto Measure(IReadOnlyList<PricedHolding> lines, Func<PricedHolding, decimal> quantity, decimal? portfolioValue)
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

    private static IReadOnlyList<string> Checks(IReadOnlyList<PricedHolding> included, IReadOnlyDictionary<string, decimal> overrides, HoldingsScenarioRequest request)
    {
        var checks = HoldingPricing.MarkChecks(included);
        checks.AddRange(FloorChecks(included));
        var lowest = included.Where(line => line.Volatility * 100d + (double)GridVolatilities[0] < HoldingScenarios.VolatilityFloor * 100d).Select(static line => line.Symbol).ToArray();
        if (lowest.Length > 0)
            checks.Add($"In the grid, {string.Join(", ", lowest)} cannot fall {-GridVolatilities[0]:0} points in volatility and is kept at the lowest the model can use.");
        checks.AddRange(OverrideAndExpiryChecks(included, overrides, request.DaysLater));
        return checks;
    }

    /// <summary>Checks on one set of conditions, whichever study applies them. Reads each holding's current move.</summary>
    private static IEnumerable<string> MoveChecks(IReadOnlyList<PricedHolding> included, IReadOnlyDictionary<string, decimal> overrides, int daysLater) =>
        FloorChecks(included).Concat(OverrideAndExpiryChecks(included, overrides, daysLater));

    private static IEnumerable<string> FloorChecks(IReadOnlyList<PricedHolding> included)
    {
        var stopped = included.Where(static line => HoldingScenarios.StopsAtFloor(line.Exposure!, line.Move)).Select(static line => line.Symbol).ToArray();
        if (stopped.Length > 0)
            yield return $"The volatility used for {string.Join(", ", stopped)} was kept at the lowest the model can use, 1% or a little more.";
    }

    private static IEnumerable<string> OverrideAndExpiryChecks(IReadOnlyList<PricedHolding> included, IReadOnlyDictionary<string, decimal> overrides, int daysLater)
    {
        var unused = overrides.Keys.Where(symbol => included.All(line => line.Underlying != symbol)).ToArray();
        if (unused.Length > 0)
            yield return $"The price change for {string.Join(", ", unused)} had no effect: nothing in the figures follows it.";
        if (daysLater > 0 && included.Where(line => line.IsOption && line.Years * HoldingPricing.DaysPerYear <= daysLater).Select(static line => line.Symbol).ToArray() is { Length: > 0 } expired)
            yield return $"{string.Join(", ", expired)} would have expired by then and count at exercise value. Exercise and assignment are not modeled.";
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
                $"Options are repriced in full. The volatility is the one that returns today's price at an assumed {request.OptionRatePercent:0.##}% interest rate and {request.OptionDividendYieldPercent:0.##}% dividend yield. Share and fund options use a {HoldingPricing.AmericanSteps}-step tree that allows early exercise; index options that cannot be exercised early use the Black-Scholes formula."));
        }

        if (request.Trades!.Count > 0)
            method.Add("Trades happen at today's price, so on their own they change no value. Fees, spread and any borrowing they need are left out.");
        return [.. method];
    }

    private static string[] Limitations(IReadOnlyList<PricedHolding> included, bool hasOptions)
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

    private static string Digest(IReadOnlyList<PricedHolding> lines, HoldingsScenarioRequest request, HoldingsScenarioBook book)
    {
        var text = new StringBuilder(ModelVersion).Append('\n').Append(CultureInfo.InvariantCulture,
            $"{book.Currency}|{Plain(book.PortfolioValue)}|{Plain(request.PriceChangePercent)}|{Plain(request.VolatilityChangePoints)}|{Plain(request.RateChangeBasisPoints)}|{request.DaysLater}|{Plain(request.OptionRatePercent)}|{Plain(request.OptionDividendYieldPercent)}|{Plain(request.LossLimitPercent)}\n");
        foreach (var move in request.SymbolMoves!.OrderBy(static move => move.Symbol, StringComparer.Ordinal))
            text.Append(CultureInfo.InvariantCulture, $"move|{move.Symbol}|{Plain(move.PriceChangePercent)}\n");
        foreach (var trade in request.Trades!.OrderBy(static trade => trade.Symbol, StringComparer.Ordinal))
            text.Append(CultureInfo.InvariantCulture, $"trade|{trade.Symbol}|{Plain(trade.Quantity)}\n");
        return Sha256Digest.ComputeUtf8(AppendLines(text, lines).ToString());
    }

    private static StringBuilder AppendLines(StringBuilder text, IReadOnlyList<PricedHolding> lines)
    {
        foreach (var line in lines.OrderBy(static line => line.Symbol, StringComparer.Ordinal).ThenBy(static line => line.Quantity))
            text.Append(CultureInfo.InvariantCulture, $"{line.Symbol}|{Plain(line.Quantity)}|{Plain(line.ValuePerQuote)}|{Plain(line.UnitQuote)}|{Plain(line.Spot)}|{line.Volatility:R}|{line.Excluded}\n");
        return text;
    }

    // 100 and 100.00 are the same input.
    private static string Plain(decimal? value) => value?.ToString("0.############################", CultureInfo.InvariantCulture) ?? "none";

    private static HoldingsScenarioHoldingDto ToDto(PricedHolding line, decimal? change, decimal? proposedQuantity, decimal? proposedChange)
    {
        var priced = line.Excluded is null && line.Exposure is not null;
        return new HoldingsScenarioHoldingDto(
            line.Symbol, line.Quantity, line.Value is { } value ? Round(value) : null,
            priced ? line.IsOption ? Tokens.KindOption : Tokens.KindShare : null,
            line.Underlying, line.Spot, priced ? line.Move.PriceReturn * 100m : null,
            priced && line.Volatility is { } now ? Math.Round((decimal)now, 6) : null,
            priced && line.IsOption ? Math.Round((decimal)HoldingScenarios.VolatilityUnder(line.Exposure!, line.Move), 6) : null,
            line.Expires, change, proposedQuantity, proposedChange, line.Excluded);
    }
}
