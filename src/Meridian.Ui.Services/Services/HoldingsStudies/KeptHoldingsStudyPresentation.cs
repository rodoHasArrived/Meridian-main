using Meridian.Contracts.Workstation;
using static Meridian.Ui.Services.Services.HoldingsStudyText;

namespace Meridian.Ui.Services.Services;

/// <summary>
/// Wording for kept scenarios and replays, and for their comparison with today. The browser applies the
/// same rules in <c>portfolio-kept-studies.tsx</c>; keep them aligned.
/// </summary>
internal static class KeptHoldingsStudyPresentation
{
    /// <summary>The figures of one comparison that both kinds of study share.</summary>
    public sealed record Comparison(
        string Summary,
        string Assumptions,
        DateTimeOffset AsOf,
        bool Reproduced,
        string? CurrencyThen,
        string? Currency,
        HoldingsScenarioDifferenceDto? Difference,
        IReadOnlyList<HoldingsScenarioSinceRowDto> Rows,
        IReadOnlyList<string> Checks,
        IReadOnlyList<string> Methodology,
        string KeptModelVersion,
        string ModelVersion);

    public static string KeptText(DateTimeOffset keptAt, string source) =>
        $"{Moment(keptAt)}, {(source == HoldingsScenarioRecordTokens.SourceBroker ? "broker holdings" : "simulated book")}";

    public static string ChangeText(decimal? change, string? currency, int leftOut) => Money(change, currency) + (leftOut > 0 ? $", {leftOut} left out" : "");

    public static string RecordDetail(DateTimeOffset keptAt, string keptBy, string source, string? note) => Sentences(
        $"Kept {Moment(keptAt)} by {keptBy}, from {(source == HoldingsScenarioRecordTokens.SourceBroker ? "holdings a broker reported" : "this host's simulated book")}. Today's prices do not change it.",
        string.IsNullOrWhiteSpace(note) ? "" : note.Trim());

    public static string ListNote(int unreadable, int notShown) => Sentences(
        unreadable > 0 ? $"{Count(unreadable, "kept file")} could not be read." : "",
        notShown > 0 ? $"{notShown} older {(notShown == 1 ? "one is" : "ones are")} not listed." : "");

    /// <summary>A share of portfolio value on each side, or no row when neither is known.</summary>
    public static IEnumerable<HoldingsStudyRow> Share(string label, decimal? then, decimal? now)
    {
        static string Text(decimal? share) => share is { } known ? Fraction(known) : "Not known";
        return then is null && now is null ? [] : [new([label, Text(then), Text(now)])];
    }

    /// <param name="measures">Label, then, and today.</param>
    /// <param name="differenceTitle">Start of the title over the parts; the amount follows.</param>
    public static HoldingsStudyView Build(Comparison since, IReadOnlyList<HoldingsStudyRow> measures, string differenceTitle)
    {
        var currency = since.Currency;
        var tables = new List<HoldingsStudyTable> { new("Measures", "Under the same assumptions", [new("Measure", 280), new("Holdings then", 250), new("Holdings today", 250)], measures) };
        if (since.Difference is { } difference)
        {
            List<HoldingsStudyRow> parts =
            [
                new(["What you hold changed", Money(difference.FromHoldings, currency)]),
                new(["Prices, volatility and time", Money(difference.FromMarket, currency)])
            ];
            if (difference.FromBoth != 0m)
                parts.Add(new(["Both changing together", Money(difference.FromBoth, currency)]));
            if (difference.FromCoverage != 0m)
                parts.Add(new(["Repriced at one time only", Money(difference.FromCoverage, currency)]));
            tables.Add(new("Parts", $"{differenceTitle} {Money(difference.Total, currency)}", [new("Cause", 280), new("Part of the difference", 220)], parts,
                "The parts add up to the difference. A negative part makes today's result worse."));
        }

        tables.Add(new("Holdings", "Difference by holding",
            [
                new("Symbol", 150), new("Quantity then and today", 170), new("Change then", 140), new("Change today", 140), new("Difference", 140),
                new("From holdings", 140), new("From the market", 140), new("From both", 140), new("Status", 380)
            ],
            [
                .. since.Rows.Select(row => new HoldingsStudyRow(
                [
                    row.Symbol, $"{Quantity(row.QuantityThen)} → {Quantity(row.QuantityNow)}", Money(row.ChangeThen, since.CurrencyThen), Money(row.ChangeNow, currency), Money(row.Difference?.Total, currency),
                    row.Difference is { } a ? Money(a.FromHoldings, currency) : "", row.Difference is { } b ? Money(b.FromMarket, currency) : "", row.Difference is { } c ? Money(c.FromBoth, currency) : "",
                    Status(row.Status) + (row.Reason is { } reason ? $": {reason}" : "")
                ]))
            ]));
        return new HoldingsStudyView(since.Summary,
            $"{(since.Reproduced ? "Kept result reproduced." : "Kept result not reproduced.")} Assumptions: {since.Assumptions}. Compared {Moment(since.AsOf)}.",
            "", since.Checks, tables, [], "", since.Methodology, $"Kept with {since.KeptModelVersion}; compared with {since.ModelVersion}.");
    }

    private static string Status(string status) => status switch
    {
        HoldingsScenarioRecordTokens.RowHeld => "Held",
        HoldingsScenarioRecordTokens.RowOpened => "Opened since",
        HoldingsScenarioRecordTokens.RowClosed => "Closed since",
        HoldingsScenarioRecordTokens.RowCoverage => "Not measured both times",
        _ => status
    };
}
