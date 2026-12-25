using System.Globalization;
using Meridian.Contracts.Workstation;
using RecordTokens = Meridian.Contracts.Workstation.HoldingsScenarioRecordTokens;

namespace Meridian.Backtesting.HoldingsRisk;

/// <summary>One set of holdings a kept study is compared on. Each line's total effect is its change per 1.0 of quoted price.</summary>
/// <param name="Problem">Why there are no figures at all; null when there are.</param>
/// <param name="StatedCurrency">Currency the book states; null when it states none.</param>
/// <param name="Change">Change in value of the lines in the figures.</param>
internal sealed record AttributedSide(IReadOnlyList<PricedHolding> Lines, string? Problem, string? StatedCurrency, decimal? Change)
{
    public IEnumerable<PricedHolding> Included => Lines.Where(static line => line.Excluded is null && line.Exposure is not null);

    /// <summary>The stated currency, or the one the holdings trade in when the book states none.</summary>
    public string? Currency { get; } = StatedCurrency
        ?? (Lines.Where(static line => line.Excluded is null).Select(static line => line.Currency).OfType<string>().Distinct(StringComparer.Ordinal).ToArray() is [var only] ? only : null);
}

/// <summary>
/// Why the same question gives a different answer on two sets of holdings. Shared by every kept study,
/// so they split a difference the same way and warn about the same things.
/// </summary>
/// <param name="Difference">Null when the two cannot be compared.</param>
/// <param name="MaybeSplit">A share split may be mixed into the parts, so none can be named as the cause.</param>
internal sealed record HoldingsAttribution(IReadOnlyList<HoldingsScenarioSinceRowDto> Rows, HoldingsScenarioDifferenceDto? Difference, IReadOnlyList<string> Checks, bool MaybeSplit)
{
    internal static HoldingsAttribution Explain(AttributedSide then, AttributedSide now)
    {
        var checks = new List<string>();
        var comparable = then.Change is not null && now.Change is not null;
        if (then.Currency is { } was && now.Currency is { } isNow && was != isNow)
        {
            comparable = false;
            checks.Add($"The kept holdings were in {was} and today's are in {isNow}. No exchange rate is assumed, so the difference is not worked out.");
        }
        else if (comparable && (then.Currency is null || now.Currency is null))
        {
            checks.Add("The currency is not known at one or both times. The difference assumes it was the same.");
        }

        foreach (var (side, when) in new[] { (then, "then"), (now, "now") })
        {
            var left = side.Lines.Where(static line => line.Held && line.Excluded is not null).Select(static line => line.Symbol).ToArray();
            if (side.Problem is { } problem)
                checks.Add($"Holdings {when}: {problem}");
            else if (left.Length > 0)
                checks.Add($"Left out {when}: {string.Join(", ", left)}. The figures say nothing about them.");
        }

        var rows = RowsOf(then, now);
        if (!comparable)
            return new HoldingsAttribution(Ordered(rows.Select(static row => row with { Difference = null })), null, checks, false);

        var splits = PossibleSplits(then, now);
        if (splits.Length > 0)
            checks.Add($"{string.Join(", ", splits)}: the quantity and the price changed the way a share split changes them. If it was a split, its holdings, market and overlap parts are not trades or market moves, and mostly cancel.");
        decimal Part(Func<HoldingsScenarioDifferenceDto, decimal> part) => Round(rows.Sum(row => row.Difference is null ? 0m : part(row.Difference)));
        var total = now.Change!.Value - then.Change!.Value;
        var (holdings, market, coverage) = (Part(static row => row.FromHoldings), Part(static row => row.FromMarket), Part(static row => row.FromCoverage));
        // Taken as the rest, so the parts always add up to the difference shown.
        return new HoldingsAttribution(Ordered(rows), new HoldingsScenarioDifferenceDto(total, holdings, market, total - holdings - market - coverage, coverage), checks, splits.Length > 0);
    }

    /// <summary>The comparison in a sentence or two.</summary>
    /// <param name="condition">What is assumed, as the start of a sentence, for example <c>Under the same assumptions</c>.</param>
    internal string Summarize(string condition, DateTimeOffset keptAt, AttributedSide then, AttributedSide now, string outcome = "")
    {
        if (Difference is null)
            return $"The holdings kept on {keptAt.UtcDateTime:yyyy-MM-dd} and today's cannot be compared. The reason is listed.";
        static string Outcome(decimal change) => change == 0m ? "would not change in value"
            : string.Create(CultureInfo.InvariantCulture, $"would {(change < 0m ? "lose" : "gain")} {Math.Abs(change):#,##0.00}");
        var unit = now.Currency is null ? "" : $" {now.Currency}";
        var sentence = $"{condition}, the holdings kept on {keptAt.UtcDateTime:yyyy-MM-dd} {Outcome(then.Change!.Value)}{unit} and today's {Outcome(now.Change!.Value)}{unit}{outcome}.";
        if (Difference.Total == 0m)
            return sentence + " The total is the same.";
        var amount = string.Create(CultureInfo.InvariantCulture, $"{sentence} That is {Math.Abs(Difference.Total):#,##0.00}{unit} {(Difference.Total < 0m ? "worse" : "better")}");
        // A split moves value between the parts, so none of them can be named as the cause.
        if (MaybeSplit)
            return amount + ". A share split may be mixed into the causes; see the checks.";
        var (_, cause) = new[]
        {
            (Math.Abs(Difference.FromHoldings), "changes in what you hold"),
            (Math.Abs(Difference.FromMarket), "changes in prices, volatility or time"),
            (Math.Abs(Difference.FromBoth), "holdings and prices changing together"),
            (Math.Abs(Difference.FromCoverage), "holdings that could be repriced at only one of the two times")
        }.MaxBy(static part => part.Item1);
        return $"{amount}, and the largest part is {cause}.";
    }

    /// <summary>What to check about either side's own figures. What both share is said once.</summary>
    internal static IEnumerable<string> SideChecks(AttributedSide then, AttributedSide now, IReadOnlyList<string> checksThen, IReadOnlyList<string> checksNow)
    {
        // Each side names its own unidentified symbols. One list of all of them says the same.
        var was = checksThen.Where(check => check != HoldingPricing.Unidentified(then.Included)).ToArray();
        var isNow = checksNow.Where(check => check != HoldingPricing.Unidentified(now.Included)).ToArray();
        return
        [
            .. was.Intersect(isNow, StringComparer.Ordinal),
            .. was.Except(isNow, StringComparer.Ordinal).Select(static check => $"When kept: {check}"),
            .. isNow.Except(was, StringComparer.Ordinal).Select(static check => $"Today: {check}"),
            .. HoldingPricing.Unidentified(then.Included.Concat(now.Included)) is { } assumed ? new[] { assumed } : []
        ];
    }

    /// <summary>Notes every comparison of a kept study makes.</summary>
    internal static readonly string[] Methodology =
    [
        "Changes in holdings use the sensitivity each holding had then; an opened holding counts in full. Changes in the market use the quantities held then: prices, option volatility and the time options have left. What needs both is shown apart.",
        "A share split changes both the quantity and the price, so it appears in those two parts and in the part that needs both. They cancel.",
        "Holdings are matched by symbol. A security that was renamed shows as one closed and another opened."
    ];

    private static HoldingsScenarioSinceRowDto[] Ordered(IEnumerable<HoldingsScenarioSinceRowDto> rows) =>
        [.. rows.OrderByDescending(static row => Math.Abs(row.Difference?.Total ?? 0m)).ThenBy(static row => row.Symbol, StringComparer.Ordinal)];

    private static decimal Round(decimal value) => Math.Round(value, 4, MidpointRounding.AwayFromZero);

    // New shares per old share in common splits and reverse splits. Three for two is left out: it looks like selling a third.
    private static readonly decimal[] SplitRatios = [2m, 3m, 4m, 5m, 6m, 7m, 8m, 10m, 15m, 20m, 25m, 30m, 40m, 50m, 100m];

    /// <summary>Shares whose quantity changed by a split ratio while the price moved about as far the other way.</summary>
    private static string[] PossibleSplits(AttributedSide then, AttributedSide now)
    {
        static Dictionary<string, PricedHolding> Shares(AttributedSide side) => side.Included.Where(static line => !line.IsOption)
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

    private static List<HoldingsScenarioSinceRowDto> RowsOf(AttributedSide then, AttributedSide now)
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
}
