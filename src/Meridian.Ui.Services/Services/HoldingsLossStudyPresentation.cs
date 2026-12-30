using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Services.Services;

/// <summary>One choice in a study input list: the wire value and its label.</summary>
public sealed record HoldingsLossOption(string Value, string Label);

/// <summary>Study inputs as the operator typed or chose them.</summary>
public sealed record HoldingsLossStudyForm(string Sessions, string Confidence, string PriceBasis, string BarSource, string Trades)
{
    public static HoldingsLossStudyForm Default { get; } = new("250", "0.95", HoldingsLossStudyTokens.BasisAdjusted, "", "");
}

/// <summary>A parsed request, or every problem that stops the study from running.</summary>
public sealed record HoldingsLossStudyFormResult(HoldingsLossStudyRequest? Request, IReadOnlyList<string> Problems);

public sealed record HoldingsLossMeasureRow(string Label, string Now, string After, string Change);

public sealed record HoldingsLossHoldingRow(string Symbol, string Value, string ValueAfter, string Part, string PartAfter, string PriceHistory);

public sealed record HoldingsLossDayRow(string Date, string Change, string After, string Moves);

public sealed record HoldingsLossProviderRow(string Provider, string Prices, string AverageBadDay, string ValueAtRisk, string LargestLoss, string InUse);

/// <summary>A loss study worded and formatted for a table-and-chart view. It calculates no loss figure.</summary>
public sealed record HoldingsLossStudyView(
    string Summary,
    string Coverage,
    bool HasFigures,
    bool HasProposal,
    string ProposalProblem,
    IReadOnlyList<string> Checks,
    IReadOnlyList<HoldingsLossMeasureRow> Measures,
    IReadOnlyList<HoldingsLossHoldingRow> Holdings,
    IReadOnlyList<HoldingsLossDayRow> WorstDays,
    IReadOnlyList<HoldingsLossProviderRow> Providers,
    string ProviderNote,
    IReadOnlyList<string> SelectableSources,
    IReadOnlyList<HoldingsLossPointDto> Series,
    IReadOnlyList<string> Limitations,
    string InputDigest)
{
    public string DistributionNote { get; init; } = "";
    public IReadOnlyList<HoldingsLossMeasureRow> DistributionRows { get; init; } = [];
}

/// <summary>
/// Client-neutral input parsing, wording and formatting for the holdings loss study
/// (<c>/api/portfolio/loss-study</c>). The browser applies the same rules in
/// <c>portfolio-loss-study.form.ts</c> and <c>portfolio-loss-study.tsx</c>; keep them aligned.
/// </summary>
public static partial class HoldingsLossStudyPresentation
{
    public static IReadOnlyList<HoldingsLossOption> SessionChoices { get; } =
        new[] { "60", "125", "250", "500", "1000" }
            .Select(static value => new HoldingsLossOption(value, int.Parse(value, CultureInfo.InvariantCulture).ToString("N0", CultureInfo.InvariantCulture)))
            .ToArray();

    public static IReadOnlyList<HoldingsLossOption> ConfidenceChoices { get; } =
        new[] { "0.9", "0.95", "0.975", "0.99" }
            .Select(static value => new HoldingsLossOption(value, $"{Percent(1 - double.Parse(value, CultureInfo.InvariantCulture))} of days"))
            .ToArray();

    public static IReadOnlyList<HoldingsLossOption> PriceBasisChoices { get; } =
    [
        new(HoldingsLossStudyTokens.BasisAdjusted, "Adjusted for splits"),
        new(HoldingsLossStudyTokens.BasisAsTraded, "As traded"),
        new(HoldingsLossStudyTokens.BasisAsStored, "As stored, adjusted or not")
    ];

    /// <summary>Parses the inputs. Trades are <c>SYMBOL quantity</c> separated by commas or lines; a minus sign sells.</summary>
    public static HoldingsLossStudyFormResult Parse(HoldingsLossStudyForm form)
    {
        ArgumentNullException.ThrowIfNull(form);
        var problems = new List<string>();
        var trades = new List<HoldingsLossTradeDto>();
        foreach (var entry in (form.Trades ?? "").Split([',', ';', '\n', '\r'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var match = TradePattern().Match(entry);
            if (!match.Success
                || !decimal.TryParse(match.Groups[2].Value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var quantity)
                || quantity == 0m)
            {
                problems.Add($"\"{entry}\" is not a trade. Write a symbol and a quantity, such as AAPL -50.");
                continue;
            }

            var symbol = match.Groups[1].Value.ToUpperInvariant();
            if (trades.Any(trade => trade.Symbol == symbol))
            {
                problems.Add($"{symbol} appears more than once. Combine its quantities.");
            }
            else
            {
                trades.Add(new HoldingsLossTradeDto(symbol, quantity));
            }
        }

        if (problems.Count > 0)
        {
            return new HoldingsLossStudyFormResult(null, problems);
        }

        var source = form.BarSource?.Trim();
        return new HoldingsLossStudyFormResult(
            new HoldingsLossStudyRequest(
                int.Parse(form.Sessions, CultureInfo.InvariantCulture),
                decimal.Parse(form.Confidence, CultureInfo.InvariantCulture),
                form.PriceBasis,
                string.IsNullOrEmpty(source) ? null : source,
                trades),
            []);
    }

    /// <summary>Words a failed request. The host's own reason is kept when it sent one.</summary>
    public static string DescribeFailure(int statusCode, bool isConnectionError, string? body) => statusCode switch
    {
        _ when isConnectionError => "The workstation service could not be reached. Check that it is running and try again.",
        401 => "Sign in again to study your holdings.",
        403 => "You do not have permission to read these holdings.",
        400 or 409 or 503 when ReadReason(body) is { } reason => reason,
        429 => "Too many studies were started. Wait a minute and try again.",
        _ => "The loss study could not run. Check the workstation service and try again."
    };

    public static HoldingsLossStudyView Build(HoldingsLossStudyDto study, string? chosenSource)
    {
        ArgumentNullException.ThrowIfNull(study);
        var proposed = study.Proposed;
        return new HoldingsLossStudyView(
            study.Summary,
            DescribeCoverage(study),
            study.Current is not null,
            proposed is not null,
            study.ProposalUnavailable ?? "",
            study.Checks,
            study.Current is { } current ? BuildMeasures(study, current, proposed) : [],
            study.Holdings
                .OrderByDescending(static row => row.ShortfallContribution ?? double.NegativeInfinity)
                .ThenBy(static row => row.Symbol, StringComparer.Ordinal)
                .Select(row => new HoldingsLossHoldingRow(
                    row.Symbol,
                    row.MarketValue is null ? "No current value"
                        : Amount((double)row.MarketValue, study.Currency)
                            + (row.ValuedAt == HoldingsLossStudyTokens.ValuedAtStoredClose ? $" (close of {Date(row.ValuedOn)})" : ""),
                    row.ProposedMarketValue is null ? "No current value" : Amount((double)row.ProposedMarketValue, study.Currency),
                    row.ShortfallContribution is { } part ? Amount(part, study.Currency) : "Not measured",
                    row.ProposedShortfallContribution is { } partAfter ? Amount(partAfter, study.Currency) : "Not measured",
                    row.Excluded is null ? $"{row.Source}, {DeclaredBasis(row.PriceBasis)}" : $"Left out: {row.Excluded}"))
                .ToArray(),
            study.WorstDays.Select(day => new HoldingsLossDayRow(
                Date(day.Date),
                Signed(day.Change, study.Currency),
                day.ProposedChange is { } after ? Signed(after, study.Currency) : "Not measured",
                string.Join(", ", day.Moves.Select(move => $"{move.Symbol} {Percent(move.Return)} ({Signed(move.Change, study.Currency)})")
                    .Concat(day.OtherChange != 0 ? [$"all others {Signed(day.OtherChange, study.Currency)}"] : [])))).ToArray(),
            study.SourceComparison is { Unavailable: null } comparison
                ? comparison.Sources.Select(source => new HoldingsLossProviderRow(
                    source.Source,
                    string.Join(", ", source.PriceBases.Select(DeclaredBasis)),
                    Loss(source.Measure.ExpectedShortfall, study.Currency),
                    Loss(source.Measure.ValueAtRisk, study.Currency),
                    $"{Loss(source.Measure.WorstLoss, study.Currency)} ({Date(source.Measure.WorstDate)})",
                    string.Equals(source.Source, chosenSource, StringComparison.OrdinalIgnoreCase) ? "In use" : "")).ToArray()
                : [],
            DescribeProviders(study),
            study.Holdings.Where(static row => row.StoredSources.Count > 1).SelectMany(static row => row.StoredSources)
                .Concat(string.IsNullOrWhiteSpace(chosenSource) ? [] : [chosenSource])
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            study.Series,
            study.Limitations,
            study.InputDigest ?? "")
        {
            DistributionNote = DistributionNote(study),
            DistributionRows = DistributionRows(study)
        };
    }

    private static HoldingsLossMeasureRow[] BuildMeasures(HoldingsLossStudyDto study, HoldingsLossMeasureDto current, HoldingsLossMeasureDto? proposed)
    {
        var tail = Percent(1 - (double)study.Confidence);
        HoldingsLossMeasureRow Row(string label, Func<HoldingsLossMeasureDto, double> read, string suffix = "") => new(
            label,
            Loss(read(current), study.Currency) + suffix,
            proposed is null ? "" : Loss(read(proposed), study.Currency),
            proposed is null ? "" : Signed(read(proposed) - read(current), study.Currency));
        return
        [
            Row($"Average loss on the worst {tail} of days (expected shortfall)", static m => m.ExpectedShortfall,
                current.ExpectedShortfallOfPortfolio is { } share ? $", {Percent(share)} of portfolio value" : ""),
            Row($"Smallest loss within that worst {tail} (value at risk)", static m => m.ValueAtRisk),
            Row("Largest one-day loss", static m => m.WorstLoss),
            Row("Typical yearly swing (annualized volatility)", static m => m.AnnualVolatility)
        ];
    }

    private static string DescribeCoverage(HoldingsLossStudyDto study)
    {
        if (study.Current is null)
        {
            return "";
        }

        var parts = new List<string>
        {
            string.Create(CultureInfo.InvariantCulture, $"{Date(study.From)} to {Date(study.To)}. The averages rest on {study.TailSessions:0.#} days.")
        };
        if (study.Reading == HoldingsLossStudyTokens.ReadingSmallSample)
        {
            parts.Add("That is few bad days to go on.");
        }

        var stored = study.Sessions + study.SkippedSessions;
        if (stored < study.RequestedSessions)
        {
            parts.Add($"You asked for {study.RequestedSessions} days; stored history covers {stored}.");
        }

        if (study.SkippedSessions > 0)
        {
            parts.Add($"{study.SkippedSessions} {(study.SkippedSessions == 1 ? "day" : "days")} skipped because a holding had no close.");
        }

        if (study.Currency is null)
        {
            parts.Add("The book does not state its currency.");
        }

        if (study.Status == HoldingsLossStudyTokens.StatusPartial)
        {
            if (study.CoveredGrossShare is { } share)
            {
                parts.Add($"The figures cover {Percent(share, "0.#")} of gross holdings by value.");
            }

            var left = study.Holdings.Where(static row => row.Excluded is not null && row.Quantity != 0m).Select(static row => row.Symbol);
            parts.Add($"They say nothing about {string.Join(", ", left)}, which could make the loss larger or smaller.");
        }

        return string.Join(" ", parts);
    }

    private static string DescribeProviders(HoldingsLossStudyDto study)
    {
        if (study.SourceComparison is not { } comparison)
        {
            return "";
        }

        if (comparison.Unavailable is { } unavailable)
        {
            return $"The data providers could not be compared. {unavailable}";
        }

        var text = $"{string.Join(", ", comparison.Symbols)} read from each provider in turn, over the {comparison.Sessions} days they all have. Meridian does not choose between them.";
        if (comparison.LeftOut.Count > 0)
        {
            text += $" Not compared: {string.Join(", ", comparison.LeftOut)}.";
        }

        if (comparison.Sources.Select(static row => string.Join(",", row.PriceBases)).Distinct().Count() > 1)
        {
            text += " These providers adjust prices differently, so they can differ on dividend days without either being wrong.";
        }

        return text + (comparison.WidestDate is null
            ? " The providers agree on every day compared."
            : $" They differ most on {Date(comparison.WidestDate)}, by {Amount(comparison.WidestDifference ?? 0, study.Currency)}, mainly on {comparison.WidestSymbol}: "
                + string.Join(", ", comparison.Sources.Zip(comparison.WidestReturns, static (row, move) => $"{row.Source} {Percent(move)}")) + ".");
    }

    internal static string DeclaredBasis(string? basis) => basis switch
    {
        null => "",
        "Unknown" => "adjustment not declared",
        "Raw" => "as traded",
        "SplitAdjusted" => "split-adjusted",
        "DividendAdjusted" => "dividend-adjusted",
        "FullyAdjusted" => "split- and dividend-adjusted",
        _ => basis
    };

    private static string Percent(double fraction, string format = "0.##") =>
        (fraction * 100).ToString(format, CultureInfo.InvariantCulture) + "%";

    internal static string Date(DateOnly? date) => date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";

    private static string Amount(double value, string? currency) =>
        value.ToString("#,0.00", CultureInfo.InvariantCulture) + (string.IsNullOrWhiteSpace(currency) ? "" : $" {currency.Trim()}");

    private static string Signed(double value, string? currency) => (value > 0 ? "+" : "") + Amount(value, currency);

    // A negative loss is a gain, and is worded as one rather than left to a minus sign.
    private static string Loss(double value, string? currency) =>
        value < 0 ? $"Gain of {Amount(-value, currency)}" : Amount(value, currency);

    internal static string? ReadReason(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var name in new[] { "detail", "error", "title" })
                {
                    if (document.RootElement.TryGetProperty(name, out var value)
                        && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text)
                    {
                        return text;
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Not a problem document, so there is no reason worth showing.
        }

        return null;
    }

    [GeneratedRegex(@"^(\S+)\s+([+-]?[0-9]+(?:\.[0-9]+)?)$", RegexOptions.CultureInvariant)]
    private static partial Regex TradePattern();
}
