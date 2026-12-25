using System.Globalization;
using Meridian.Contracts.Workstation;

namespace Meridian.Backtesting.HoldingsRisk;

// A kept replay against today's holdings: is the kept result still what the model says, and what changed.
public sealed partial class HoldingsPeriodReplayService
{
    private const decimal ReproductionTolerance = 0.01m;

    /// <summary>
    /// Carries the kept holdings and <paramref name="book"/> through the kept period, over the kept closes,
    /// and splits the difference by the end. The kept result itself is never changed.
    /// </summary>
    public async Task<HoldingsReplaySinceDto> CompareSinceAsync(
        HoldingsReplayRecordDto record, HoldingsReplayBaseline baseline, HoldingsScenarioBook book, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(book);

        // The period itself is the question. A search today might find another one, which would compare two things at once.
        var pinned = record.Result.Assumptions with { From = baseline.Dates[0], To = baseline.Dates[^1], StretchSessions = null };
        var again = await RunAsync(ReplayInputs.Kept(baseline), pinned, ct).ConfigureAwait(false);
        var note = ReproductionNote(record.Result, again.Result);

        var request = pinned with { Trades = [] };
        var today = ReplayInputs.Today(bars, book, _clock.GetUtcNow(), baseline);
        var then = await SideAsync(ReplayInputs.Kept(baseline), request, ct).ConfigureAwait(false);
        var now = await SideAsync(today, request, ct).ConfigureAwait(false);
        var explained = HoldingsAttribution.Explain(then.Side, now.Side);

        var checks = new List<string>();
        if (note is not null)
            checks.Add($"{note} Both columns use today's model, so they can be compared with each other but not with the kept figures.");
        checks.AddRange(explained.Checks);
        checks.AddRange(await ReplayInputs.RevisionsAsync(bars, baseline, request, DateOnly.FromDateTime(today.Scenario.Now.UtcDateTime), Concurrency, ct).ConfigureAwait(false));
        checks.AddRange(HoldingsAttribution.SideChecks(then.Side, now.Side, then.Checks, now.Checks));
        if (record.Result.Search is not null)
        {
            // A search needs history far beyond the stretch it finds. Only the stretch matters here.
            var refused = baseline.Closes.Where(static item => item.Values is null).Select(static item => item.Symbol).ToHashSet(StringComparer.Ordinal);
            var standIns = request.StandIns!.ToDictionary(static item => item.Symbol, static item => item.MovesLike, StringComparer.Ordinal);
            var admitted = now.Side.Included.Where(line => refused.Contains(standIns.GetValueOrDefault(line.Underlying!) ?? line.Underlying!)).Select(static line => line.Symbol).Distinct(StringComparer.Ordinal).ToArray();
            if (admitted.Length > 0)
                checks.Add($"Left out of the kept search but in today's figures: {string.Join(", ", admitted)}. The search needed more history than the stretch it found. That part of the difference is coverage, not a change in risk.");
            checks.Add("The kept replay searched for the costliest stretch. Today's holdings are carried through that same stretch; another one may now cost them more.");
        }

        if (record.Result.Assumptions.Trades is { Count: > 0 })
            checks.Add("The kept replay also tried trades. They were never holdings, so they are not in this comparison.");

        return new HoldingsReplaySinceDto(
            record.RecordId, record.Name, record.KeptAt, today.Scenario.Now,
            explained.Summarize($"If {baseline.Dates[0]:yyyy-MM-dd} to {baseline.Dates[^1]:yyyy-MM-dd} happened again", record.KeptAt, then.Side, now.Side, " by the end"),
            ModelVersion, record.Result.ModelVersion, note is null, note, then.Side.Currency, now.Side.Currency, request, baseline.Dates[0], baseline.Dates[^1],
            then.Measure, now.Measure, explained.Difference, explained.Rows, checks,
            [
                "Both sets of holdings go through the same dates, each from its own prices. The closes are the kept ones, so a later correction to stored history does not look like a change in risk. A symbol that had none kept is read from stored history, and left out if it lacks any of the dates.",
                "The parts explain the change by the end of the period. The lowest points are shown but not split, because the two can fall on different days.",
                .. HoldingsAttribution.Methodology
            ]);
    }

    private static async Task<(AttributedSide Side, HoldingsReplayMeasureDto? Measure, IReadOnlyList<string> Checks)> SideAsync(ReplayInputs inputs, HoldingsPeriodReplayRequest request, CancellationToken ct)
    {
        var book = inputs.Scenario.Book;
        // Holding nothing is an answer: it can neither lose nor gain.
        if (book.Positions.All(static position => position.Quantity == 0m))
        {
            decimal? none = book.PortfolioValue > 0m ? 0m : null;
            return (new AttributedSide([], null, book.Currency, 0m), new HoldingsReplayMeasureDto(0m, none, 0m, none, null, 0m, null, null, null), []);
        }

        var replayed = await RunAsync(inputs, request, ct).ConfigureAwait(false);
        var measure = replayed.Result.Current;
        return (new AttributedSide(replayed.Lines, measure is null ? replayed.Result.Summary : null, book.Currency, measure?.EndChange), measure, replayed.Result.Checks);
    }

    private static string? ReproductionNote(HoldingsPeriodReplayDto kept, HoldingsPeriodReplayDto again)
    {
        static bool Apart(decimal? a, decimal? b) => a.HasValue != b.HasValue || a.HasValue && Math.Abs(a.Value - b!.Value) > ReproductionTolerance;
        static string Text(decimal? value) => value is { } figure ? string.Create(CultureInfo.InvariantCulture, $"{figure:#,##0.00}") : "no figure";
        static bool Lows(HoldingsReplayMeasureDto? a, HoldingsReplayMeasureDto? b) =>
            Apart(a?.WorstChange, b?.WorstChange) || Apart(a?.LargestFall, b?.LargestFall) || a?.WorstDate != b?.WorstDate || a?.RecoveredOn != b?.RecoveredOn;
        var model = kept.ModelVersion == again.ModelVersion ? "" : $" It was kept with model {kept.ModelVersion}; today's is {again.ModelVersion}.";
        if (Apart(kept.Current?.EndChange, again.Current?.EndChange))
            return $"Today's model gives {Text(again.Current?.EndChange)} by the end on the kept holdings, not the kept {Text(kept.Current?.EndChange)}.{model}";
        if (Apart(kept.Proposed?.EndChange, again.Proposed?.EndChange))
            return $"Today's model gives {Text(again.Proposed?.EndChange)} after the kept trades, not the kept {Text(kept.Proposed?.EndChange)}.{model}";

        var parts = new List<string>();
        if (kept.Holdings.Count != again.Holdings.Count)
            parts.Add("the list of holdings");
        else
            parts.AddRange(kept.Holdings.Zip(again.Holdings)
                .Where(static pair => pair.First.Symbol != pair.Second.Symbol || Apart(pair.First.Change, pair.Second.Change) || Apart(pair.First.ProposedChange, pair.Second.ProposedChange))
                .Select(static pair => pair.First.Symbol));
        if (Lows(kept.Current, again.Current) || Lows(kept.Proposed, again.Proposed))
            parts.Add("the lowest point or the largest fall");
        if (kept.Path.Count != again.Path.Count || kept.Path.Zip(again.Path).Any(static pair => pair.First.Date != pair.Second.Date || Apart(pair.First.Change, pair.Second.Change)))
            parts.Add("the path");
        return parts.Count == 0 ? null : $"Today's model gives the kept change by the end but differs for {string.Join(", ", parts)}.{model}";
    }
}
