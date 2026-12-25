using System.Globalization;
using Meridian.Contracts.Workstation;
using Meridian.FSharp.Risk;
using RecordTokens = Meridian.Contracts.Workstation.HoldingsScenarioRecordTokens;

namespace Meridian.Backtesting.HoldingsRisk;

// A kept scenario against today's holdings: is the kept result still what the model says, and what changed.
public sealed partial class HoldingsScenarioService
{
    // Money figures are kept to four decimals. A cent is far below what any input is known to.
    private const decimal ReproductionTolerance = 0.01m;

    /// <summary>
    /// Applies the kept assumptions to the kept holdings and to <paramref name="book"/>, both with
    /// today's model, and splits the difference into what the holdings, the market, both together and
    /// coverage account for. The kept result itself is never changed.
    /// </summary>
    public async Task<HoldingsScenarioSinceDto> CompareSinceAsync(
        HoldingsScenarioRecordDto record, HoldingsScenarioBaseline baseline, HoldingsScenarioBook book, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(book);

        // The kept request, trades included, shows whether the model still says the same.
        var again = await EvaluateAsync(ScenarioInputs.Kept(baseline), record.Result.Assumptions, ct).ConfigureAwait(false);
        var note = ReproductionNote(record.Result, again);

        // Trades were ideas, not holdings. Both sides of the comparison leave them out.
        var request = record.Result.Assumptions with { Trades = [] };
        var today = ScenarioInputs.Live(book, references, _clock.GetUtcNow());
        var then = await SideAsync(ScenarioInputs.Kept(baseline), request, ct).ConfigureAwait(false);
        var now = await SideAsync(today, request, ct).ConfigureAwait(false);

        var checks = new List<string>();
        var comparable = then.Measure is not null && now.Measure is not null;
        var (was, isNow) = (CurrencyOf(baseline.Currency, then.Prepared), CurrencyOf(book.Currency, now.Prepared));
        if (was is not null && isNow is not null && was != isNow)
        {
            comparable = false;
            checks.Add($"The kept holdings were in {was} and today's are in {isNow}. No exchange rate is assumed, so the difference is not worked out.");
        }
        else if (comparable && (was is null || isNow is null))
        {
            checks.Add("The currency is not known at one or both times. The difference assumes it was the same.");
        }

        if (note is not null)
            checks.Add($"{note} Both columns use today's model, so they can be compared with each other but not with the kept figures.");
        foreach (var (side, when) in new[] { (then, "then"), (now, "now") })
        {
            if (side.Prepared.Problem is { } problem)
                checks.Add($"Holdings {when}: {problem}");
            else if (side.Prepared.Left.Length > 0)
                checks.Add($"Left out {when}: {string.Join(", ", side.Prepared.Left.Select(static line => line.Symbol))}. The figures say nothing about them.");
        }

        if (record.Result.Assumptions.Trades is { Count: > 0 })
            checks.Add("The kept scenario also tried trades. They were never holdings, so they are not in this comparison.");

        var rows = Rows(then.Prepared, now.Prepared);
        HoldingsScenarioDifferenceDto? difference = null;
        var splits = comparable ? PossibleSplits(then.Prepared, now.Prepared) : [];
        if (splits.Length > 0)
            checks.Add($"{string.Join(", ", splits)}: the quantity and the price changed the way a share split changes them. If it was a split, its holdings, market and overlap parts are not trades or market moves, and mostly cancel.");
        if (comparable)
        {
            decimal Part(Func<HoldingsScenarioDifferenceDto, decimal> part) => Round(rows.Sum(row => row.Difference is null ? 0m : part(row.Difference)));
            var total = now.Measure!.Change - then.Measure!.Change;
            var (holdings, market, coverage) = (Part(static row => row.FromHoldings), Part(static row => row.FromMarket), Part(static row => row.FromCoverage));
            // Taken as the rest, so the parts always add up to the difference shown.
            difference = new HoldingsScenarioDifferenceDto(total, holdings, market, total - holdings - market - coverage, coverage);
        }
        else
        {
            rows = [.. rows.Select(static row => row with { Difference = null })];
        }

        return new HoldingsScenarioSinceDto(
            record.RecordId, record.Name, record.KeptAt, today.Now, SummarizeSince(record, then.Measure, now.Measure, difference, isNow, splits.Length > 0),
            ModelVersion, record.Result.ModelVersion, note is null, note, was, isNow, request, then.Measure, now.Measure, difference,
            request.LossLimitPercent, then.Fall, now.Fall,
            [.. rows.OrderByDescending(static row => Math.Abs(row.Difference?.Total ?? 0m)).ThenBy(static row => row.Symbol, StringComparer.Ordinal)],
            checks,
            [
                "The same assumptions are applied to both sets of holdings, each from its own prices, so a 20% fall today starts from today's price.",
                "Changes in holdings use the sensitivity each holding had then; an opened holding counts in full. Changes in the market use the quantities held then: prices, option volatility and the time options have left. What needs both is shown apart.",
                "A share split changes both the quantity and the price, so it appears in those two parts and in the part that needs both. They cancel.",
                "Holdings are matched by symbol. A security that was renamed shows as one closed and another opened."
            ]);
    }

    /// <summary>The book's stated currency, or the one its holdings trade in when it states none.</summary>
    private static string? CurrencyOf(string? stated, Prepared side) =>
        stated ?? (side.Included.Select(static line => line.Currency).OfType<string>().Distinct(StringComparer.Ordinal).ToArray() is [var only] ? only : null);

    // New shares per old share in common splits and reverse splits. Three for two is left out: it looks like selling a third.
    private static readonly decimal[] SplitRatios = [2m, 3m, 4m, 5m, 6m, 7m, 8m, 10m, 15m, 20m, 25m, 30m, 40m, 50m, 100m];

    /// <summary>Shares whose quantity changed by a split ratio while the price moved about as far the other way.</summary>
    private static string[] PossibleSplits(Prepared then, Prepared now)
    {
        static Dictionary<string, PricedHolding> Shares(Prepared side) => side.Included.Where(static line => !line.IsOption)
            .GroupBy(static line => line.Symbol, StringComparer.Ordinal).Where(static group => group.Count() == 1)
            .ToDictionary(static group => group.Key, static group => group.Single(), StringComparer.Ordinal);
        var after = Shares(now);
        return [.. Shares(then).Values.Where(was =>
        {
            if (!after.TryGetValue(was.Symbol, out var line) || was.Quantity == 0m || line.Quantity == 0m || Math.Sign(was.Quantity) != Math.Sign(line.Quantity))
                return false;
            var ratio = line.Quantity / was.Quantity;
            var size = ratio < 1m ? 1m / ratio : ratio;
            // Fractions left over from a split are often paid in cash, and the price moves a little between the dates.
            var split = SplitRatios.Any(known => Math.Abs(size / known - 1m) <= 0.01m);
            return split && line.UnitQuote!.Value * ratio / was.UnitQuote!.Value is > 0.85m and < 1.18m;
        }).Select(static line => line.Symbol).Order(StringComparer.Ordinal)];
    }

    private sealed record Side(Prepared Prepared, HoldingsScenarioMeasureDto? Measure, HoldingsScenarioBreachDto? Fall);

    private static async Task<Side> SideAsync(ScenarioInputs inputs, HoldingsScenarioRequest request, CancellationToken ct)
    {
        var prepared = await PrepareAsync(inputs, [], request.OptionRatePercent, request.OptionDividendYieldPercent, ct).ConfigureAwait(false);
        // Holding nothing is an answer: it can neither lose nor gain.
        if (prepared.Lines.Count == 0)
            return new Side(prepared with { Problem = null }, Measure([], static line => line.Quantity, inputs.Book.PortfolioValue),
                request.LossLimitPercent is null ? null : new HoldingsScenarioBreachDto(Meridian.Contracts.Workstation.HoldingsScenarioTokens.BreachNotReached, null));
        if (prepared.Problem is not null)
            return new Side(prepared, null, null);
        var move = ApplyMoves(prepared.Included, request);
        HoldingsScenarioBreachDto? fall = null;
        if (request.LossLimitPercent is { } percent && inputs.Book.PortfolioValue is > 0m and var worth)
        {
            var total = UniformTotals(prepared.Included, ct);
            fall = Breach(HoldingScenarios.FindBreach(price => total(With(move, price)).Now, worth * percent / 100m, SearchFrom, SearchStep));
        }

        return new Side(prepared, Measure(prepared.Included, static line => line.Quantity, inputs.Book.PortfolioValue), fall);
    }

    private static List<HoldingsScenarioSinceRowDto> Rows(Prepared then, Prepared now)
    {
        var before = then.Lines.ToLookup(static line => line.Symbol, StringComparer.Ordinal);
        var after = now.Lines.ToLookup(static line => line.Symbol, StringComparer.Ordinal);
        return [.. before.Select(static group => group.Key).Union(after.Select(static group => group.Key), StringComparer.Ordinal).Select(symbol => Row(symbol, [.. before[symbol]], [.. after[symbol]], then.Problem, now.Problem))];
    }

    private static HoldingsScenarioSinceRowDto Row(string symbol, PricedHolding[] then, PricedHolding[] now, string? problemThen, string? problemNow)
    {
        // A symbol can be on more than one line. Only lines in the figures count, as in the totals.
        static (decimal Change, decimal Units) Sum(PricedHolding[] lines)
        {
            var counted = lines.Where(static line => line.Excluded is null && line.Exposure is not null);
            return counted.Aggregate((Change: 0m, Units: 0m), static (sum, line) =>
                (sum.Change + line.Effects.Total * line.ValuePerQuote * line.Quantity, sum.Units + line.ValuePerQuote * line.Quantity));
        }

        // When a side has no figures at all, none of its lines was measured, whatever each line says.
        static string? Missing(PricedHolding[] lines, string? problem) =>
            lines.Select(static line => line.Excluded).FirstOrDefault(static reason => reason is not null) ?? (lines.Length > 0 ? problem : null);
        var (was, unitsThen) = Sum(then);
        var (isNow, unitsNow) = Sum(now);
        var (missingThen, missingNow) = (Missing(then, problemThen), Missing(now, problemNow));
        var (quantityThen, quantityNow) = (then.Sum(static line => line.Quantity), now.Sum(static line => line.Quantity));
        HoldingsScenarioSinceRowDto Make(string status, decimal holdings, decimal market, decimal coverage, string? reason = null)
        {
            var total = Round(isNow - was);
            var (h, m, c) = (Round(holdings), Round(market), Round(coverage));
            return new HoldingsScenarioSinceRowDto(symbol, status, quantityThen, quantityNow,
                missingThen is null ? Round(was) : null, missingNow is null ? Round(isNow) : null,
                problemThen is not null || problemNow is not null || missingThen is not null && missingNow is not null ? null : new HoldingsScenarioDifferenceDto(total, h, m, total - h - m - c, c), reason);
        }

        if (missingThen is not null || missingNow is not null)
            return Make(RecordTokens.RowCoverage, 0m, 0m, isNow - was,
                missingThen == missingNow ? missingNow : string.Join(" ", new[] { missingThen is null ? null : $"Then: {missingThen}", missingNow is null ? null : $"Now: {missingNow}" }.OfType<string>()));
        if (then.Length == 0)
            return Make(RecordTokens.RowOpened, isNow, 0m, 0m);
        if (now.Length == 0)
            return Make(RecordTokens.RowClosed, -was, 0m, 0m);
        // Long and short lines that cancel have no sensitivity per unit, so nothing can be split.
        if (unitsThen == 0m || unitsNow == 0m)
            return Make(RecordTokens.RowHeld, 0m, 0m, 0m);
        var (perUnitThen, perUnitNow) = (was / unitsThen, isNow / unitsNow);
        return Make(RecordTokens.RowHeld, (unitsNow - unitsThen) * perUnitThen, unitsThen * (perUnitNow - perUnitThen), 0m);
    }

    private static string? ReproductionNote(HoldingsScenarioDto kept, HoldingsScenarioDto again)
    {
        static bool Apart(decimal? a, decimal? b) => a.HasValue != b.HasValue || a.HasValue && Math.Abs(a.Value - b!.Value) > ReproductionTolerance;
        static string Text(decimal? value) => value is { } figure ? string.Create(CultureInfo.InvariantCulture, $"{figure:#,##0.00}") : "no figure";
        var model = kept.ModelVersion == again.ModelVersion ? "" : $" It was kept with model {kept.ModelVersion}; today's is {again.ModelVersion}.";
        if (Apart(kept.Current?.Change, again.Current?.Change))
            return $"Today's model gives {Text(again.Current?.Change)} on the kept holdings, not the kept {Text(kept.Current?.Change)}.{model}";
        if (Apart(kept.Proposed?.Change, again.Proposed?.Change))
            return $"Today's model gives {Text(again.Proposed?.Change)} after the kept trades, not the kept {Text(kept.Proposed?.Change)}.{model}";
        static bool Measures(HoldingsScenarioMeasureDto? a, HoldingsScenarioMeasureDto? b) =>
            Apart(a?.PriceEffect, b?.PriceEffect) || Apart(a?.VolatilityEffect, b?.VolatilityEffect) || Apart(a?.RateEffect, b?.RateEffect)
            || Apart(a?.TimeEffect, b?.TimeEffect) || Apart(a?.StraightLineChange, b?.StraightLineChange);
        static bool Breaches(HoldingsScenarioBreachDto? a, HoldingsScenarioBreachDto? b) => a?.Status != b?.Status || Apart(a?.PriceChangePercent, b?.PriceChangePercent);
        static decimal?[] Cells(HoldingsScenarioGridDto? grid) => grid is null ? [] : [.. grid.Cells.SelectMany(static row => row).SelectMany(static cell => new[] { cell.Change, cell.ProposedChange })];

        var parts = new List<string>();
        if (kept.Holdings.Count != again.Holdings.Count)
            parts.Add("the list of holdings");
        else
            parts.AddRange(kept.Holdings.Zip(again.Holdings)
                .Where(static pair => pair.First.Symbol != pair.Second.Symbol || Apart(pair.First.Change, pair.Second.Change) || Apart(pair.First.ProposedChange, pair.Second.ProposedChange))
                .Select(static pair => pair.First.Symbol));
        if (Measures(kept.Current, again.Current) || Measures(kept.Proposed, again.Proposed))
            parts.Add("the causes");
        var (cells, cellsAgain) = (Cells(kept.Grid), Cells(again.Grid));
        if (cells.Length != cellsAgain.Length || cells.Zip(cellsAgain).Any(static pair => Apart(pair.First, pair.Second)))
            parts.Add("the grid");
        if (Breaches(kept.LossLimit?.Falling, again.LossLimit?.Falling) || Breaches(kept.LossLimit?.Rising, again.LossLimit?.Rising)
            || Breaches(kept.LossLimit?.ProposedFalling, again.LossLimit?.ProposedFalling) || Breaches(kept.LossLimit?.ProposedRising, again.LossLimit?.ProposedRising))
            parts.Add("the move that reaches the loss");
        return parts.Count == 0 ? null : $"Today's model gives the kept total but differs for {string.Join(", ", parts)}.{model}";
    }

    private static string SummarizeSince(HoldingsScenarioRecordDto record, HoldingsScenarioMeasureDto? then, HoldingsScenarioMeasureDto? now, HoldingsScenarioDifferenceDto? difference, string? currency, bool maybeSplit)
    {
        if (difference is null || then is null || now is null)
            return $"The holdings kept on {record.KeptAt.UtcDateTime:yyyy-MM-dd} and today's cannot be compared. The reason is listed.";
        static string Outcome(decimal change) => change == 0m ? "would not change in value"
            : string.Create(CultureInfo.InvariantCulture, $"would {(change < 0m ? "lose" : "gain")} {Math.Abs(change):#,##0.00}");
        var unit = currency is null ? "" : $" {currency}";
        var sentence = $"Under the same assumptions, the holdings kept on {record.KeptAt.UtcDateTime:yyyy-MM-dd} {Outcome(then.Change)}{unit} and today's {Outcome(now.Change)}{unit}.";
        if (difference.Total == 0m)
            return sentence + " The total is the same.";
        var amount = string.Create(CultureInfo.InvariantCulture, $"{sentence} That is {Math.Abs(difference.Total):#,##0.00}{unit} {(difference.Total < 0m ? "worse" : "better")}");
        // A split moves value between the parts, so none of them can be named as the cause.
        if (maybeSplit)
            return amount + ". A share split may be mixed into the causes; see the checks.";
        var (_, cause) = new[]
        {
            (Math.Abs(difference.FromHoldings), "changes in what you hold"),
            (Math.Abs(difference.FromMarket), "changes in prices, volatility or time"),
            (Math.Abs(difference.FromBoth), "holdings and prices changing together"),
            (Math.Abs(difference.FromCoverage), "holdings that could be repriced at only one of the two times")
        }.MaxBy(static part => part.Item1);
        return $"{amount}, and the largest part is {cause}.";
    }
}
