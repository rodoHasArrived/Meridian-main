using System.Globalization;
using Meridian.Contracts.Workstation;
using static Meridian.Ui.Services.Services.HoldingsStudyText;

namespace Meridian.Ui.Services.Services;

/// <summary>Scenario inputs as the operator typed them.</summary>
public sealed record HoldingsScenarioForm(
    string Price, string Volatility, string Days, string Rate, string OptionRate, string DividendYield, string LossLimit, string Symbols, string Trades)
{
    public static HoldingsScenarioForm Default { get; } = new("-20", "0", "0", "0", "4", "0", "", "", "");
}

/// <summary>
/// Client-neutral input parsing, wording and formatting for the holdings scenario
/// (<c>/api/portfolio/scenario</c>). The browser applies the same rules in
/// <c>portfolio-scenario.form.ts</c> and <c>portfolio-scenario-result.tsx</c>; keep them aligned.
/// </summary>
public static class HoldingsScenarioPresentation
{
    public static HoldingsStudyParse<HoldingsScenarioRequest> Parse(HoldingsScenarioForm form)
    {
        ArgumentNullException.ThrowIfNull(form);
        var problems = new List<string>();
        var price = Number(form.Price, "price change", problems);
        var volatility = Number(form.Volatility, "option volatility change", problems);
        var before = problems.Count;
        var typedDays = Number(form.Days, "days that pass", problems);
        if (problems.Count == before && (typedDays != decimal.Truncate(typedDays) || typedDays is < 0m or > int.MaxValue || form.Days.Contains('.', StringComparison.Ordinal)))
        {
            problems.Add("Enter whole days, zero or more.");
            typedDays = 0m;
        }

        var request = new HoldingsScenarioRequest(
            price,
            VolatilityChangePoints: volatility,
            DaysLater: (int)typedDays,
            RateChangeBasisPoints: Number(form.Rate, "interest rate change", problems),
            OptionRatePercent: Number(form.OptionRate, "interest rate for options", problems),
            OptionDividendYieldPercent: Number(form.DividendYield, "dividend yield for options", problems),
            LossLimitPercent: string.IsNullOrWhiteSpace(form.LossLimit) ? null : Number(form.LossLimit, "loss to look for", problems),
            SymbolMoves: SymbolNumbers(form.Symbols, problems,
                    static entry => $"\"{entry}\" is not a price change. Write a symbol and a percentage, such as AAPL -40.",
                    static symbol => $"{symbol} has more than one price change. Keep one.", percent: true)
                .ConvertAll(static item => new HoldingsScenarioSymbolMoveDto(item.Symbol, item.Value)),
            Trades: Trades(form.Trades, problems).ConvertAll(static item => new HoldingsScenarioTradeDto(item.Symbol, item.Value)));
        return problems.Count > 0 ? new(null, problems) : new(request, []);
    }

    /// <summary>The form that asks for the same assumptions again.</summary>
    public static HoldingsScenarioForm FormFor(HoldingsScenarioRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new HoldingsScenarioForm(
            Typed(request.PriceChangePercent), Typed(request.VolatilityChangePoints), Typed(request.DaysLater), Typed(request.RateChangeBasisPoints),
            Typed(request.OptionRatePercent), Typed(request.OptionDividendYieldPercent), request.LossLimitPercent is { } loss ? Typed(loss) : "",
            TypedPairs((request.SymbolMoves ?? []).Select(static move => (move.Symbol, move.PriceChangePercent))),
            TypedPairs((request.Trades ?? []).Select(static trade => (trade.Symbol, trade.Quantity))));
    }

    /// <summary>The assumptions in a few words, naming only what changes.</summary>
    public static string Describe(HoldingsScenarioRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var parts = new List<string> { $"Prices {SignedPercent(request.PriceChangePercent)}" };
        parts.AddRange((request.SymbolMoves ?? []).Select(static move => $"{move.Symbol} {SignedPercent(move.PriceChangePercent)}"));
        if (request.VolatilityChangePoints != 0m)
            parts.Add($"volatility {Signed(request.VolatilityChangePoints)} points");
        if (request.RateChangeBasisPoints != 0m)
            parts.Add($"rates {Signed(request.RateChangeBasisPoints)} bp");
        if (request.DaysLater > 0)
            parts.Add($"{Count(request.DaysLater, "day")} later");
        if (request.Trades is { Count: > 0 } trades)
            parts.Add($"{Count(trades.Count, "trade")} tried");
        return string.Join(", ", parts);
    }

    /// <param name="kept">Whether it is a result kept earlier: its holdings are those of that day, and not today's.</param>
    public static HoldingsStudyView Build(HoldingsScenarioDto scenario, bool kept = false)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        var tables = new List<HoldingsStudyTable>();
        if (scenario.Current is { } current)
        {
            tables.Add(Causes(scenario, current, kept));
            if (scenario.LossLimit is { } limit)
                tables.Add(LossLimit(scenario, limit, kept));
            if (scenario.Grid is { } grid)
                tables.AddRange(Grids(scenario, grid, kept));
        }

        if (scenario.Holdings.Count > 0)
            tables.Add(Holdings(scenario, kept));
        return new HoldingsStudyView(
            scenario.Summary, scenario.Current is null ? "" : Coverage(scenario), scenario.ProposalUnavailable ?? "",
            scenario.LossLimitUnavailable is { } unavailable ? [$"The loss could not be looked for. {unavailable}", .. scenario.Checks] : scenario.Checks,
            tables, [], "", [.. scenario.Methodology, .. scenario.Limitations], Provenance(scenario.InputDigest, scenario.ModelVersion));
    }

    /// <summary>The price move that reached a loss, for a comparison.</summary>
    internal static string Fall(HoldingsScenarioBreachDto? breach) => breach?.Status switch
    {
        null => "Not measured",
        HoldingsScenarioTokens.BreachAlready => "Reached before prices move",
        HoldingsScenarioTokens.BreachReached when breach.PriceChangePercent is { } move => SignedPercent(move),
        HoldingsScenarioTokens.BreachNotReached => "Not reached",
        _ => "Not measured"
    };

    private static string Holder(bool kept) => kept ? "Holdings then" : "Holdings now";

    private static string Coverage(HoldingsScenarioDto scenario) => Sentences(
        scenario is { PricesFrom: { } from, PricesTo: { } to }
            ? from == to ? $"Starts from prices observed {Moment(to)}." : $"Starts from prices observed {Moment(from)} to {Moment(to)}."
            : "The source does not say when every price was observed.",
        scenario.Currency is null ? "The book does not state its currency." : "",
        LeftOut(scenario.Status == HoldingsScenarioTokens.StatusPartial, scenario.CoveredGrossShare,
            scenario.Holdings.Where(static row => row.Excluded is not null && row.Quantity != 0m).Select(static row => row.Symbol)));

    private static HoldingsStudyTable Causes(HoldingsScenarioDto scenario, HoldingsScenarioMeasureDto current, bool kept)
    {
        var (after, currency) = (scenario.Proposed, scenario.Currency);
        var rows = new List<HoldingsStudyRow>();
        void Add(string label, Func<HoldingsScenarioMeasureDto, decimal> read, bool always = false, bool share = false)
        {
            if (!always && read(current) == 0m && (after is null || read(after) == 0m))
                return;
            string Cell(HoldingsScenarioMeasureDto measure) => Money(read(measure), currency) + (share && measure.OfPortfolio is { } part ? $", {Fraction(part)} of portfolio value" : "");
            rows.Add(new(after is null ? [label, Cell(current)] : [label, Cell(current), Cell(after), Money(read(after) - read(current), currency)]));
        }

        Add("Change in value", static measure => measure.Change, always: true, share: true);
        Add("From prices alone", static measure => measure.PriceEffect, always: true);
        Add("From option volatility alone", static measure => measure.VolatilityEffect);
        Add("From interest rates alone", static measure => measure.RateEffect);
        Add("From time passing alone", static measure => measure.TimeEffect);
        Add("Only when they change together", static measure => measure.Interaction);
        static bool Bent(HoldingsScenarioMeasureDto? measure) => measure is not null && Math.Abs(measure.PriceEffect - measure.StraightLineChange) >= 0.01m;
        var note = !Bent(current) && !Bent(after) ? ""
            : $"Options bend the result. If each kept {(kept ? "that day's" : "today's")} sensitivity, prices alone would change the value by {Money(current.StraightLineChange, currency)}"
                + (after is null ? "." : $", or {Money(after.StraightLineChange, currency)} after the trades.");
        return new HoldingsStudyTable("Causes", "Change in value by cause",
            after is null ? [new("Cause", 260), new(Holder(kept), 320)] : [new("Cause", 240), new(Holder(kept), 300), new("After the trades", 300), new("Difference", 160)], rows, note);
    }

    private static HoldingsStudyTable LossLimit(HoldingsScenarioDto scenario, HoldingsScenarioLossLimitDto limit, bool kept)
    {
        string Text(HoldingsScenarioBreachDto? breach, decimal searched) => breach?.Status == HoldingsScenarioTokens.BreachNotReached ? $"Not reached by {SignedPercent(searched)}" : Fall(breach);
        var after = limit.ProposedFalling is not null;
        HoldingsStudyRow Row(string label, HoldingsScenarioBreachDto now, HoldingsScenarioBreachDto? then, decimal searched) =>
            new(after ? [label, Text(now, searched), Text(then, searched)] : [label, Text(now, searched)]);
        return new HoldingsStudyTable("LossLimit",
            string.Create(CultureInfo.InvariantCulture, $"What it takes to lose {limit.LossPercent:0.##}% ({Amount(limit.LossAmount, scenario.Currency)})"),
            after ? [new("Direction", 200), new(Holder(kept), 240), new("After the trades", 240)] : [new("Direction", 200), new(Holder(kept), 240)],
            [Row("If prices fall", limit.Falling, limit.ProposedFalling, limit.SearchedFromPercent), Row("If prices rise", limit.Rising, limit.ProposedRising, limit.SearchedToPercent)],
            "Every symbol moves by the same amount, with this scenario's volatility, interest rate and days."
                + (scenario.Status == HoldingsScenarioTokens.StatusPartial ? " Holdings left out are not counted, so the real answer may be nearer." : ""));
    }

    private static IEnumerable<HoldingsStudyTable> Grids(HoldingsScenarioDto scenario, HoldingsScenarioGridDto grid, bool kept)
    {
        var single = grid.VolatilityChangePoints.Count == 1;
        IReadOnlyList<HoldingsStudyColumn> columns =
        [
            new("Prices", 110),
            .. grid.VolatilityChangePoints.Select(points => new HoldingsStudyColumn(single ? "Change in value" : points == 0m ? "Volatility unchanged" : $"{Signed(points)} points", 150))
        ];
        HoldingsStudyTable Table(string id, string title, Func<HoldingsScenarioCellDto, decimal?> read, string note) => new(id, title, columns,
            [.. grid.PriceChangePercents.Zip(grid.Cells, (price, cells) => new HoldingsStudyRow([SignedPercent(price), .. cells.Select(cell => Money(read(cell), scenario.Currency))]))], note);
        const string Note = "Every symbol moves by the same amount here. This scenario's interest rate change and days are kept.";
        yield return Table("Conditions", scenario.Proposed is null ? "How it varies with prices and option volatility" : $"How it varies: {Holder(kept).ToLowerInvariant()}", static cell => cell.Change, Note);
        if (scenario.Proposed is not null)
            yield return Table("ConditionsAfter", "How it varies: after the trades", static cell => cell.ProposedChange, "");
    }

    private static HoldingsStudyTable Holdings(HoldingsScenarioDto scenario, bool kept)
    {
        var after = scenario.Proposed is not null;
        static string How(HoldingsScenarioHoldingDto row) => row switch
        {
            { Excluded: { } reason } => $"Left out: {reason}",
            { Kind: HoldingsScenarioTokens.KindOption } => string.Create(CultureInfo.InvariantCulture,
                $"Option on {row.Underlying} at {row.UnderlyingPrice:#,##0.####}, moved {SignedPercent(row.PriceChangePercent ?? 0m)}. Volatility {Fraction(row.ImpliedVolatility ?? 0m)} now, {Fraction(row.ScenarioVolatility ?? 0m)} in the scenario."),
            { Kind: null } => "Not repriced.",
            _ => $"Moves with its price, {SignedPercent(row.PriceChangePercent ?? 0m)}."
        };
        HoldingsStudyColumn[] first = [new("Symbol", 170), new(kept ? "Value then" : "Value now", 160), new("Change", 160)];
        return new HoldingsStudyTable("Holdings", "Change by holding",
            after ? [.. first, new("Quantity after", 120), new("Change after", 160), new("How it was repriced", 460)] : [.. first, new("How it was repriced", 560)],
            [
                .. scenario.Holdings.OrderBy(static row => row.Change is null).ThenBy(static row => row.Change).ThenBy(static row => row.Symbol, StringComparer.Ordinal).Select(row =>
                {
                    string[] cells = [row.Symbol, row.MarketValue is { } value ? Amount(value, scenario.Currency) : "No current value", Money(row.Change, scenario.Currency)];
                    return new HoldingsStudyRow(after ? [.. cells, Quantity(row.ProposedQuantity), Money(row.ProposedChange, scenario.Currency), How(row)] : [.. cells, How(row)]);
                })
            ]);
    }
}
