using System.Globalization;
using Meridian.Contracts.Workstation;
using static Meridian.Ui.Services.Services.HoldingsStudyText;

namespace Meridian.Ui.Services.Services;

/// <summary>Replay inputs as the operator typed or chose them.</summary>
/// <param name="Period"><see cref="HoldingsPeriodReplayPresentation.Costliest"/>, <see cref="HoldingsPeriodReplayPresentation.ChosenDates"/> or a known period.</param>
/// <param name="From">First date as <c>yyyy-MM-dd</c>; not used when looking for the costliest stretch.</param>
public sealed record HoldingsPeriodReplayForm(
    string Period, string From, string To, string Stretch, string Search, string PriceBasis, string BarSource,
    string Volatility, string OptionRate, string DividendYield, string StandIns, string Trades)
{
    public static HoldingsPeriodReplayForm Default { get; } = new(
        HoldingsPeriodReplayPresentation.Costliest, "", "", "21", "1000", HoldingsLossStudyTokens.BasisAdjusted, "", "0", "4", "0", "", "");
}

/// <summary>A stretch the replay found, to replay on its own.</summary>
public sealed record HoldingsReplayStretchChoice(string Label, DateOnly From, DateOnly To);

/// <summary>
/// Client-neutral input parsing, wording and formatting for the period replay
/// (<c>/api/portfolio/period-replay</c>). The browser applies the same rules in
/// <c>portfolio-period-replay.form.ts</c> and <c>portfolio-period-replay-result.tsx</c>; keep them aligned.
/// </summary>
public static class HoldingsPeriodReplayPresentation
{
    public const string Costliest = "worst";
    public const string ChosenDates = "dates";

    // Closing highs and lows of the S&P 500, so each period is its fall from peak to low.
    private static readonly (string Id, string Label, string From, string To)[] KnownPeriods =
    [
        ("dotcom", "Dot-com fall, 2000 to 2002", "2000-03-24", "2002-10-09"),
        ("financial-crisis", "Financial crisis, 2007 to 2009", "2007-10-09", "2009-03-09"),
        ("late-2018", "Late 2018 fall", "2018-09-20", "2018-12-24"),
        ("covid", "Covid fall, early 2020", "2020-02-19", "2020-03-23"),
        ("rates-2022", "2022 fall as rates rose", "2022-01-03", "2022-10-12"),
        ("tariffs-2025", "Early 2025 fall", "2025-02-19", "2025-04-08")
    ];

    public static IReadOnlyList<HoldingsLossOption> PeriodChoices { get; } =
    [
        new(Costliest, "Find the costliest stretch"),
        .. KnownPeriods.Select(static period => new HoldingsLossOption(period.Id, period.Label)),
        new(ChosenDates, "Two dates I choose")
    ];

    public static IReadOnlyList<HoldingsLossOption> StretchChoices { get; } =
    [
        new("5", "1 week (5 days)"), new("10", "2 weeks (10 days)"), new("21", "1 month (21 days)"),
        new("63", "3 months (63 days)"), new("126", "6 months (126 days)"), new("252", "1 year (252 days)")
    ];

    public static IReadOnlyList<HoldingsLossOption> SearchChoices { get; } =
        [.. new[] { 250, 500, 1000, 1500, 2520 }.Select(static days => new HoldingsLossOption(days.ToString(CultureInfo.InvariantCulture), days.ToString("N0", CultureInfo.InvariantCulture)))];

    /// <summary>The form on another entry of the period list. A known period brings its dates; choosing dates starts empty.</summary>
    public static HoldingsPeriodReplayForm WithPeriod(HoldingsPeriodReplayForm form, string choice)
    {
        ArgumentNullException.ThrowIfNull(form);
        if (choice == Costliest)
            return form with { Period = Costliest };
        var known = KnownPeriods.FirstOrDefault(period => period.Id == choice);
        return known.Id is null ? form with { Period = ChosenDates, From = "", To = "" } : form with { Period = known.Id, From = known.From, To = known.To };
    }

    /// <summary>The form with one date changed. Its period follows the dates.</summary>
    public static HoldingsPeriodReplayForm WithDates(HoldingsPeriodReplayForm form, string from, string to)
    {
        ArgumentNullException.ThrowIfNull(form);
        var known = KnownPeriods.FirstOrDefault(period => period.From == from && period.To == to);
        return form with { Period = known.Id ?? ChosenDates, From = from, To = to };
    }

    public static HoldingsStudyParse<HoldingsPeriodReplayRequest> Parse(HoldingsPeriodReplayForm form)
    {
        ArgumentNullException.ThrowIfNull(form);
        var problems = new List<string>();
        DateOnly? from = null, to = null;
        if (form.Period != Costliest)
        {
            from = Date(form.From, "first", problems);
            to = Date(form.To, "last", problems);
            if (from >= to)
                problems.Add("The last date must be after the first.");
        }

        var volatility = Number(form.Volatility, "option volatility change", problems);
        var optionRate = Number(form.OptionRate, "interest rate for options", problems);
        var dividendYield = Number(form.DividendYield, "dividend yield for options", problems);
        var standIns = new List<HoldingsReplayStandInDto>();
        foreach (var entry in Entries(form.StandIns))
        {
            if (entry.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) is not [var symbol, var movesLike])
                problems.Add($"\"{entry}\" is not a stand-in. Write the symbol and the one it moves like, such as ABNB QQQ.");
            else if (standIns.Any(item => item.Symbol == symbol.ToUpperInvariant()))
                problems.Add($"{symbol.ToUpperInvariant()} has more than one stand-in. Keep one.");
            else
                standIns.Add(new(symbol.ToUpperInvariant(), movesLike.ToUpperInvariant()));
        }

        var trades = Trades(form.Trades, problems).ConvertAll(static item => new HoldingsReplayTradeDto(item.Symbol, item.Value));
        return problems.Count > 0 ? new(null, problems) : new(
            new HoldingsPeriodReplayRequest(from, to,
                form.Period == Costliest ? int.Parse(form.Stretch, CultureInfo.InvariantCulture) : null, int.Parse(form.Search, CultureInfo.InvariantCulture),
                form.PriceBasis, string.IsNullOrWhiteSpace(form.BarSource) ? null : form.BarSource.Trim(), volatility, optionRate, dividendYield, standIns, trades), []);
    }

    /// <summary>The form that asks for the same replay again.</summary>
    public static HoldingsPeriodReplayForm FormFor(HoldingsPeriodReplayRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var form = HoldingsPeriodReplayForm.Default with
        {
            Search = request.SearchSessions.ToString(CultureInfo.InvariantCulture),
            PriceBasis = request.PriceBasis,
            BarSource = request.BarSource ?? "",
            Volatility = Typed(request.VolatilityChangePoints),
            OptionRate = Typed(request.OptionRatePercent),
            DividendYield = Typed(request.OptionDividendYieldPercent),
            StandIns = string.Join(", ", (request.StandIns ?? []).Select(static item => $"{item.Symbol} {item.MovesLike}")),
            Trades = TypedPairs((request.Trades ?? []).Select(static trade => (trade.Symbol, trade.Quantity)))
        };
        return request.StretchSessions is { } stretch
            ? form with { Stretch = stretch.ToString(CultureInfo.InvariantCulture) }
            : WithDates(form, Text(request.From), Text(request.To));
    }

    /// <summary>The period and assumptions in a few words, naming only what is not the default.</summary>
    public static string Describe(HoldingsPeriodReplayRequest request, DateOnly? from, DateOnly? to)
    {
        ArgumentNullException.ThrowIfNull(request);
        var parts = new List<string> { $"{Text(from)} to {Text(to)}" };
        if (request.StretchSessions is { } stretch)
            parts.Add($"costliest {stretch} days");
        if (request.PriceBasis != HoldingsLossStudyTokens.BasisAdjusted)
            parts.Add($"closes {(HoldingsLossStudyPresentation.PriceBasisChoices.FirstOrDefault(choice => choice.Value == request.PriceBasis)?.Label ?? request.PriceBasis).ToLowerInvariant()}");
        if (request.BarSource is { Length: > 0 } source)
            parts.Add($"from {source}");
        if (request.VolatilityChangePoints != 0m)
            parts.Add($"volatility {Signed(request.VolatilityChangePoints)} points");
        if (request.OptionRatePercent != 4m)
            parts.Add($"option rate {Typed(request.OptionRatePercent)}%");
        if (request.OptionDividendYieldPercent != 0m)
            parts.Add($"option dividend yield {Typed(request.OptionDividendYieldPercent)}%");
        parts.AddRange((request.StandIns ?? []).Select(static item => $"{item.Symbol} moved like {item.MovesLike}"));
        if (request.Trades is { Count: > 0 } trades)
            parts.Add($"{Count(trades.Count, "trade")} tried");
        return string.Join(", ", parts);
    }

    /// <summary>Providers worth choosing between: those stored where a holding has several, and the one in use.</summary>
    public static IReadOnlyList<string> SelectableSources(HoldingsPeriodReplayDto replay, string? chosen)
    {
        ArgumentNullException.ThrowIfNull(replay);
        return
        [
            .. replay.Holdings.Where(static row => row.StoredSources.Count > 1).SelectMany(static row => row.StoredSources)
                .Concat(string.IsNullOrWhiteSpace(chosen) ? [] : [chosen])
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)
        ];
    }

    /// <summary>Stretches found besides the one replayed.</summary>
    public static IReadOnlyList<HoldingsReplayStretchChoice> OtherStretches(HoldingsPeriodReplayDto replay)
    {
        ArgumentNullException.ThrowIfNull(replay);
        return [.. Stretches(replay).Where(row => row.From != replay.From || row.To != replay.To).Select(static row => new HoldingsReplayStretchChoice($"Replay {Text(row.From)} to {Text(row.To)}", row.From, row.To))];
    }

    /// <param name="kept">Whether it is a result kept earlier: its holdings are those of that day, and not today's.</param>
    public static HoldingsStudyView Build(HoldingsPeriodReplayDto replay, bool kept = false)
    {
        ArgumentNullException.ThrowIfNull(replay);
        var tables = new List<HoldingsStudyTable>();
        if (Stretches(replay) is { Count: > 0 } stretches)
            tables.Add(StretchTable(replay, stretches, kept));
        if (replay.Current is { } current)
            tables.Add(Measures(replay, current, kept));
        if (replay.Holdings.Count > 0)
            tables.Add(Holdings(replay, kept));
        return new HoldingsStudyView(
            replay.Summary, Coverage(replay), replay.ProposalUnavailable ?? "", replay.Checks, tables,
            replay.Current is null ? [] : [.. replay.Path.Select(static point => new HoldingsStudyPoint(point.Date, (double)point.Change, (double?)point.ProposedChange))],
            $"Change in value through the period{(string.IsNullOrWhiteSpace(replay.Currency) ? "" : $" ({replay.Currency})")}",
            [.. replay.Methodology, .. replay.Limitations], Provenance(replay.InputDigest, replay.ModelVersion));
    }

    private static string Coverage(HoldingsPeriodReplayDto replay)
    {
        var left = replay.Holdings.Where(static row => row.Excluded is not null && row.Quantity != 0m).ToArray();
        var noHistory = left.Where(static row => row.LeftOut == HoldingsPeriodReplayTokens.LeftOutHistory).Select(static row => row.Symbol).ToArray();
        return Sentences(
            replay.Current is null ? "" : $"{Count(replay.Sessions, "price move")} replayed.",
            replay.Current is not null && replay.SkippedSessions > 0 ? $"{Count(replay.SkippedSessions, "date")} not shown because a holding had no close." : "",
            replay.Current is not null && replay.Currency is null ? "The book does not state its currency." : "",
            LeftOut(replay.Status == HoldingsPeriodReplayTokens.StatusPartial, replay.CoveredGrossShare, left.Select(static row => row.Symbol)),
            noHistory.Length == 0 ? "" : $"To include {string.Join(", ", noHistory)}, backfill the period or enter a stand-in: a symbol with history that you expect to move alike.");
    }

    private static List<HoldingsReplayStretchDto> Stretches(HoldingsPeriodReplayDto replay)
    {
        if (replay.Search is not { } search)
            return [];
        var rows = search.Worst.ToList();
        if (AfterTradesOnly(search) is { } after)
            rows.Add(after);
        return rows;
    }

    /// <summary>The costliest stretch after the trades, when it is not among the others.</summary>
    private static HoldingsReplayStretchDto? AfterTradesOnly(HoldingsReplaySearchDto search) =>
        search.WorstAfterTrades is { } after && !search.Worst.Any(row => row.From == after.From && row.To == after.To) ? after : null;

    private static HoldingsStudyTable StretchTable(HoldingsPeriodReplayDto replay, IReadOnlyList<HoldingsReplayStretchDto> rows, bool kept)
    {
        var (search, currency) = (replay.Search!, replay.Currency);
        var moved = AfterTradesOnly(search);
        var after = rows.Any(static row => row.ProposedChange is not null);
        var note = Sentences(
            string.Create(CultureInfo.InvariantCulture, $"{search.Compared:N0} stretches compared from {Text(search.From)} to {Text(search.To)}, by the change from first close to last. Those listed do not overlap."),
            moved is not null && search.Worst.Count > 0 ? "The trades move the costliest stretch to a different period." : "",
            replay.Status == HoldingsPeriodReplayTokens.StatusPartial ? "Replaying one can include a holding that was left out here for lack of earlier history." : "");
        HoldingsStudyColumn[] first = [new("Period", 330), new(Holder(kept), 300)];
        return new HoldingsStudyTable("Stretches", $"Costliest {search.StretchSessions}-day stretches",
            after ? [.. first, new("After the trades", 170), new("Largest loss", 240)] : [.. first, new("Largest loss", 260)],
            [
                .. rows.Select(row =>
                {
                    string[] cells =
                    [
                        $"{Text(row.From)} to {Text(row.To)}{(row == moved ? ", costliest after the trades" : "")}",
                        Money(row.Change, currency) + (row.OfPortfolio is { } share ? $", {Fraction(share)} of portfolio value" : "")
                    ];
                    var main = row.MainSymbol is null ? "" : $"{row.MainSymbol} ({Money(row.MainChange, currency)})";
                    return new HoldingsStudyRow(after ? [.. cells, Money(row.ProposedChange, currency), main] : [.. cells, main]);
                })
            ], note);
    }

    private static HoldingsStudyTable Measures(HoldingsPeriodReplayDto replay, HoldingsReplayMeasureDto current, bool kept)
    {
        var (after, currency) = (replay.Proposed, replay.Currency);
        var start = kept ? "value at the start" : "today's value";
        static string Share(decimal? share) => share is { } part ? $", {Fraction(part)} of portfolio value" : "";
        HoldingsStudyRow Row(string label, Func<HoldingsReplayMeasureDto, string> read) => new(after is null ? [label, read(current)] : [label, read(current), read(after)]);
        return new HoldingsStudyTable("Measures", "Replay figures",
            after is null ? [new("Measure", 260), new(Holder(kept), 420)] : [new("Measure", 240), new(Holder(kept), 380), new("After the trades", 380)],
            [
                Row("Change by the end", measure => Money(measure.EndChange, currency) + Share(measure.EndOfPortfolio)),
                Row($"Lowest point against {(kept ? "the start" : "today")}", measure => measure.WorstDate is null ? $"Never below {start}"
                    : $"{Money(measure.WorstChange, currency)}{Share(measure.WorstOfPortfolio)}, on {Text(measure.WorstDate)}"),
                Row("Largest fall from a high point", measure => measure.FallTo is null ? "None" : $"{Amount(measure.LargestFall, currency)}, {Text(measure.FallFrom)} to {Text(measure.FallTo)}"),
                Row($"Back at {start}", static measure => measure.WorstDate is null ? "Not needed" : measure.RecoveredOn is { } on ? Text(on) : "Not within the period")
            ]);
    }

    private static HoldingsStudyTable Holdings(HoldingsPeriodReplayDto replay, bool kept)
    {
        var currency = replay.Currency;
        var after = replay.Proposed is not null;
        var atLow = replay.Current?.WorstDate is { } low && low != replay.To;
        static string How(HoldingsReplayHoldingDto row)
        {
            if (row.Excluded is { } reason)
                return $"Left out: {reason}";
            var others = row.SourceMoves.Where(move => move.Source != row.Source).Select(static move => $"{move.Source} {(move.Return is { } moved ? Return(moved) : "Not available")}").ToArray();
            return Sentences(
                row.StandIn is null ? "" : $"Moved like {row.StandIn}.",
                row.Kind == HoldingsScenarioTokens.KindOption ? $"Option on {row.Underlying}." : "",
                row.Source is null ? "" : $"{row.Source}, {HoldingsLossStudyPresentation.DeclaredBasis(row.PriceBasis)}.",
                row.ExpiresOn is null ? "" : "Expires during the period and keeps its exercise value.",
                others.Length == 0 ? "" : $"Other providers: {string.Join(", ", others)}.");
        }

        List<HoldingsStudyColumn> columns = [new("Symbol", 170), new(kept ? "Value then" : "Value now", 150), new("Price move", 90), new("Change by the end", 150)];
        if (atLow)
            columns.Add(new("At the lowest point", 150));
        if (after)
            columns.AddRange([new("Quantity after", 110), new("Change after", 150)]);
        columns.Add(new("Price history", 460));
        return new HoldingsStudyTable("Holdings", "Change by holding", columns,
            [
                .. replay.Holdings.OrderBy(static row => row.Change is null).ThenBy(static row => row.Change).ThenBy(static row => row.Symbol, StringComparer.Ordinal).Select(row =>
                {
                    List<string> cells =
                    [
                        row.Symbol, row.MarketValue is { } value ? Amount(value, currency) : "No current value", row.PeriodReturn is { } moved ? Return(moved) : "", Money(row.Change, currency)
                    ];
                    if (atLow)
                        cells.Add(Money(row.ChangeAtWorst, currency));
                    if (after)
                        cells.AddRange([Quantity(row.ProposedQuantity), Money(row.ProposedChange, currency)]);
                    cells.Add(How(row));
                    return new HoldingsStudyRow([.. cells]);
                })
            ]);
    }

    private static string Holder(bool kept) => kept ? "Holdings then" : "Holdings now";

    /// <summary>A date as the form reads it.</summary>
    public static string Text(DateOnly? date) => HoldingsLossStudyPresentation.Date(date);

    private static DateOnly? Date(string? text, string which, List<string> problems)
    {
        if (DateOnly.TryParseExact(text?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return date;
        problems.Add($"Enter the period's {which} date as year-month-day, such as 2020-02-19.");
        return null;
    }
}
