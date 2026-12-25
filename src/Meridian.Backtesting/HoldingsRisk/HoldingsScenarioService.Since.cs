using System.Globalization;
using Meridian.Contracts.Workstation;
using Meridian.FSharp.Risk;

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

        var (before, after) = (Attributed(then, baseline.Currency), Attributed(now, book.Currency));
        var explained = HoldingsAttribution.Explain(before, after);
        var checks = new List<string>();
        if (note is not null)
            checks.Add($"{note} Both columns use today's model, so they can be compared with each other but not with the kept figures.");
        checks.AddRange(explained.Checks);
        checks.AddRange(HoldingsAttribution.SideChecks(before, after, HoldingPricing.MarkChecks([.. before.Included]), HoldingPricing.MarkChecks([.. after.Included])));
        if (record.Result.Assumptions.Trades is { Count: > 0 })
            checks.Add("The kept scenario also tried trades. They were never holdings, so they are not in this comparison.");

        return new HoldingsScenarioSinceDto(
            record.RecordId, record.Name, record.KeptAt, today.Now, explained.Summarize("Under the same assumptions", record.KeptAt, before, after),
            ModelVersion, record.Result.ModelVersion, note is null, note, before.Currency, after.Currency, request, then.Measure, now.Measure, explained.Difference,
            request.LossLimitPercent, then.Fall, now.Fall, explained.Rows, checks,
            ["The same assumptions are applied to both sets of holdings, each from its own prices, so a 20% fall today starts from today's price.", .. HoldingsAttribution.Methodology]);
    }

    private static AttributedSide Attributed(Side side, string? currency) => new(side.Prepared.Lines, side.Prepared.Problem, currency, side.Measure?.Change);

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
}
