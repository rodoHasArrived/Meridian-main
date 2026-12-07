using System.Globalization;
using System.Text.RegularExpressions;
using Meridian.Contracts.Workstation;

namespace Meridian.Strategies.Services;

/// <summary>A watch-condition request the host refuses; <see cref="Code"/> is stable for clients.</summary>
public sealed class PortfolioWatchConditionException(string code, string message, IReadOnlyList<string>? problems = null)
    : InvalidOperationException(message)
{
    public string Code { get; } = code;

    public IReadOnlyList<string> Problems { get; } = problems ?? [];
}

/// <summary>
/// The authorized cross-strategy exposure a watch condition is measured against. Built by the host from
/// the same fund-scoped contributions and cost-basis valuation as <c>/api/portfolio/exposure</c>, so a
/// condition never measures a different number from the one the operator reads.
/// </summary>
public sealed record PortfolioWatchSnapshot(
    decimal GrossExposure,
    decimal NetExposure,
    IReadOnlyList<(string Symbol, decimal Gross)> SymbolGross,
    decimal UnrealisedPnl,
    int PositionCount,
    DateTimeOffset AsOf);

/// <summary>What one condition reports against one snapshot.</summary>
public sealed record PortfolioWatchMeasurement(string State, decimal? ObservedValue, string Explanation);

/// <summary>
/// The closed catalog of watch metrics, the validation every definition passes before it is saved or
/// previewed, and the measurement of a definition against a snapshot. Pure: no I/O, no clock.
/// </summary>
public static partial class PortfolioWatchConditionEvaluator
{
    public const int MaxNameLength = 80;
    public const int MaxNoteLength = 500;
    private const decimal MaxMagnitude = 1_000_000_000_000_000m;

    public static IReadOnlyList<PortfolioWatchMetricDescriptorDto> Metrics { get; } =
    [
        new(PortfolioWatchMetrics.GrossExposure, "Gross exposure", PortfolioWatchUnits.Money,
            "Long plus short exposure across the accounts you can read, at cost basis.", 0m, null, AllowsSymbol: false),
        new(PortfolioWatchMetrics.NetExposure, "Net exposure", PortfolioWatchUnits.Money,
            "Long minus short exposure across the accounts you can read, at cost basis. Can be negative.", null, null, AllowsSymbol: false),
        new(PortfolioWatchMetrics.SymbolShareOfGross, "Share of gross exposure", PortfolioWatchUnits.Percent,
            "One symbol's share of gross exposure, from 0 to 100. Leave the symbol empty to watch the largest holding.",
            0m, 100m, AllowsSymbol: true),
        new(PortfolioWatchMetrics.UnrealisedLoss, "Unrealised loss", PortfolioWatchUnits.Money,
            "Total unrealised loss across the accounts you can read, as a positive amount; zero when there is a gain.",
            0m, null, AllowsSymbol: false),
        new(PortfolioWatchMetrics.PositionCount, "Open positions", PortfolioWatchUnits.Count,
            "Number of symbols with a non-zero net quantity across the accounts you can read.", 0m, null, AllowsSymbol: false)
    ];

    public static PortfolioWatchMetricDescriptorDto? FindMetric(string? metric) =>
        Metrics.FirstOrDefault(descriptor => string.Equals(descriptor.Metric, metric?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Returns the canonical form of <paramref name="definition"/> or throws. An action other than
    /// flagging for investigation is refused on its own code, before any other check, so a condition
    /// can never claim order or limit authority.
    /// </summary>
    public static PortfolioWatchConditionDefinitionDto Normalize(PortfolioWatchConditionDefinitionDto? definition)
    {
        if (definition is null)
            throw new PortfolioWatchConditionException("definition_required", "Describe the condition to watch.");

        var action = string.IsNullOrWhiteSpace(definition.Action)
            ? PortfolioWatchActions.FlagForInvestigation
            : definition.Action.Trim().ToLowerInvariant();
        if (action != PortfolioWatchActions.FlagForInvestigation)
            throw new PortfolioWatchConditionException("action_not_permitted",
                $"A watch condition can only flag the portfolio for investigation. '{definition.Action!.Trim()}' would act on orders or "
                + "risk limits, which stay with the governed risk controls.");

        var problems = new List<string>();
        var name = definition.Name?.Trim() ?? string.Empty;
        if (name.Length == 0)
            problems.Add("Give the condition a name.");
        else if (name.Length > MaxNameLength)
            problems.Add($"Keep the name to {MaxNameLength} characters.");

        var descriptor = FindMetric(definition.Metric);
        if (descriptor is null)
            problems.Add("Choose a metric this host can measure.");

        var comparator = definition.Comparator?.Trim().ToLowerInvariant();
        if (comparator is not (PortfolioWatchComparators.Above or PortfolioWatchComparators.Below))
            problems.Add("Choose whether to flag when the value is above or below the threshold.");

        string? symbol = null;
        if (!string.IsNullOrWhiteSpace(definition.Symbol))
        {
            symbol = definition.Symbol.Trim().ToUpperInvariant();
            if (descriptor is { AllowsSymbol: false })
                problems.Add($"{descriptor.Label} covers the whole portfolio; remove the symbol.");
            else if (!SymbolPattern().IsMatch(symbol))
                problems.Add("Enter a symbol of letters, digits, '.', '-' or '/', up to 32 characters.");
        }

        if (descriptor is not null)
            problems.AddRange(ThresholdProblems(descriptor, definition.Threshold));

        var note = string.IsNullOrWhiteSpace(definition.Note) ? null : definition.Note.Trim();
        if (note is { Length: > MaxNoteLength })
            problems.Add($"Keep the note to {MaxNoteLength} characters.");

        if (problems.Count > 0)
            throw new PortfolioWatchConditionException("invalid_definition", string.Join(" ", problems), problems);

        return new PortfolioWatchConditionDefinitionDto(
            name, descriptor!.Metric, comparator!, definition.Threshold, symbol, PortfolioWatchActions.FlagForInvestigation, note);
    }

    /// <summary>
    /// Reasons a stored definition can no longer be measured by this host (a retired metric, an unknown
    /// comparator or action). Empty when it is fully supported.
    /// </summary>
    public static IReadOnlyList<string> UnsupportedParts(PortfolioWatchConditionDefinitionDto definition)
    {
        var notes = new List<string>();
        if (FindMetric(definition.Metric) is null)
            notes.Add($"Metric '{definition.Metric}' is not measured by this host; the condition is kept but reports not-evaluable until it is revised.");
        if (definition.Comparator is not (PortfolioWatchComparators.Above or PortfolioWatchComparators.Below))
            notes.Add($"Comparator '{definition.Comparator}' is not supported; the condition reports not-evaluable until it is revised.");
        if (!string.IsNullOrWhiteSpace(definition.Action) && definition.Action != PortfolioWatchActions.FlagForInvestigation)
            notes.Add($"Action '{definition.Action}' is not permitted; the condition is never evaluated with it.");
        return notes;
    }

    /// <summary>Measures a stored or draft definition. Unsupported definitions report not-evaluable.</summary>
    public static PortfolioWatchMeasurement Measure(PortfolioWatchConditionDefinitionDto definition, PortfolioWatchSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(snapshot);

        var unsupported = UnsupportedParts(definition);
        if (unsupported.Count > 0)
            return new PortfolioWatchMeasurement(PortfolioWatchStates.NotEvaluable, null, unsupported[0]);

        var descriptor = FindMetric(definition.Metric)!;
        decimal observed;
        string subject;
        switch (descriptor.Metric)
        {
            case PortfolioWatchMetrics.GrossExposure:
                observed = snapshot.GrossExposure;
                subject = "Gross exposure";
                break;
            case PortfolioWatchMetrics.NetExposure:
                observed = snapshot.NetExposure;
                subject = "Net exposure";
                break;
            case PortfolioWatchMetrics.UnrealisedLoss:
                observed = snapshot.UnrealisedPnl < 0m ? -snapshot.UnrealisedPnl : 0m;
                subject = "Unrealised loss";
                break;
            case PortfolioWatchMetrics.PositionCount:
                observed = snapshot.PositionCount;
                subject = "Open positions";
                break;
            case PortfolioWatchMetrics.SymbolShareOfGross:
                if (snapshot.GrossExposure <= 0m)
                    return new PortfolioWatchMeasurement(PortfolioWatchStates.NotEvaluable, null,
                        "There is no gross exposure in the accounts you can read, so no share can be measured.");
                if (definition.Symbol is { } symbol)
                {
                    var held = snapshot.SymbolGross
                        .Where(entry => string.Equals(entry.Symbol, symbol, StringComparison.OrdinalIgnoreCase))
                        .Sum(static entry => entry.Gross);
                    observed = Math.Round(held / snapshot.GrossExposure * 100m, 4, MidpointRounding.ToEven);
                    subject = held == 0m ? $"{symbol} (not held in the accounts you can read)" : $"{symbol} share of gross";
                }
                else
                {
                    var largest = snapshot.SymbolGross
                        .OrderByDescending(static entry => entry.Gross)
                        .ThenBy(static entry => entry.Symbol, StringComparer.Ordinal)
                        .First();
                    observed = Math.Round(largest.Gross / snapshot.GrossExposure * 100m, 4, MidpointRounding.ToEven);
                    subject = $"Largest holding ({largest.Symbol}) share of gross";
                }

                break;
            default:
                return new PortfolioWatchMeasurement(PortfolioWatchStates.NotEvaluable, null,
                    $"Metric '{definition.Metric}' is not measured by this host.");
        }

        var flagged = definition.Comparator == PortfolioWatchComparators.Above
            ? observed > definition.Threshold
            : observed < definition.Threshold;
        var relation = flagged
            ? (definition.Comparator == PortfolioWatchComparators.Above ? "is above" : "is below")
            : (definition.Comparator == PortfolioWatchComparators.Above ? "is not above" : "is not below");
        return new PortfolioWatchMeasurement(
            flagged ? PortfolioWatchStates.Flagged : PortfolioWatchStates.Clear,
            observed,
            $"{subject} {Format(observed, descriptor.Unit)} {relation} the threshold {Format(definition.Threshold, descriptor.Unit)}.");
    }

    public static string Format(decimal value, string unit) => unit switch
    {
        PortfolioWatchUnits.Percent => value.ToString("0.##", CultureInfo.InvariantCulture) + "%",
        PortfolioWatchUnits.Count => value.ToString("0", CultureInfo.InvariantCulture),
        _ => value.ToString("#,0.##", CultureInfo.InvariantCulture)
    };

    private static IEnumerable<string> ThresholdProblems(PortfolioWatchMetricDescriptorDto descriptor, decimal threshold)
    {
        if (Math.Abs(threshold) > MaxMagnitude)
        {
            yield return "The threshold is too large to be meaningful.";
            yield break;
        }

        switch (descriptor.Unit)
        {
            case PortfolioWatchUnits.Percent when threshold is < 0m or > 100m:
                yield return "A percentage threshold must be between 0 and 100.";
                break;
            case PortfolioWatchUnits.Count when threshold < 0m || decimal.Truncate(threshold) != threshold:
                yield return "A position count threshold must be a whole number of zero or more.";
                break;
            case PortfolioWatchUnits.Money when descriptor.MinimumThreshold is { } minimum && threshold < minimum:
                yield return $"{descriptor.Label} cannot be negative; enter an amount of zero or more.";
                break;
        }
    }

    [GeneratedRegex("^[A-Z0-9][A-Z0-9./ -]{0,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex SymbolPattern();
}
