using Meridian.Backtesting.Sdk;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Storage;
using Tokens = Meridian.Contracts.Workstation.StrategyRunResearchComparisonTokens;

namespace Meridian.Strategies.Services;

/// <summary>
/// Compares how a paper or live run traded with the backtest it descends from: fills and traded
/// notional per weekday, fill size, commission per unit traded and drawdown.
/// </summary>
/// <remarks>
/// Read-only arithmetic over two retained results reached through the caller's scope. It retains
/// nothing, changes no run, and is not an input to promotion or to any risk control. The run diff
/// compares totals and the parity check requires identical inputs; this compares rates, so a
/// three-week paper run can be read beside a three-year backtest.
/// </remarks>
public sealed class StrategyRunResearchComparisonService(IStrategyRepository repository)
{
    /// <summary>Observed weekdays below which trading frequency and turnover are not read against a range.</summary>
    public const int MinimumWeekdays = 5;

    /// <summary>Observed fills below which fill size is not read against a range.</summary>
    public const int MinimumFills = 10;

    /// <summary>How many parents are followed to find the backtest a run descends from.</summary>
    public const int MaxLineageDepth = 8;

    public const decimal ActivityLowerMultiple = 0.5m;
    public const decimal ActivityUpperMultiple = 2m;
    public const decimal CostLowerMultiple = 0.5m;
    public const decimal CostUpperMultiple = 1.5m;

    public const string Method =
        "Each figure is taken from the result retained for the run and divided by the weekdays (Monday to " +
        "Friday, holidays not removed) between that result's first and last date. Traded notional is the sum of " +
        "|quantity| x fill price with no contract multiplier, as in the research cost report. Activity measures " +
        "are within range between 0.5x and 2x the research figure, and " +
        "drawdown up to the research maximum. Frequency and turnover are not read when either side covers fewer " +
        "than 5 weekdays; fill size is not read when either side has fewer than 10 fills. A " +
        "drawdown beyond the research maximum is read at any length; one inside it is not read below 5 weekdays. " +
        "Observed commission requires a reported amount and retained economic principal for every fill. Signed amounts include rebates. Fee currencies and research principal conventions are unverified, so rates are descriptive. Readings do not " +
        "identify a cause and are not a statistical test.";

    /// <summary>
    /// Compares <paramref name="runId"/> with <paramref name="researchRunId"/>, or with the nearest
    /// backtest among its parents when none is named. Returns null when a named run is not visible.
    /// </summary>
    public async Task<StrategyRunResearchComparisonDto?> GetAsync(
        string runId,
        string? researchRunId,
        StrategyRunReadScope scope,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentNullException.ThrowIfNull(scope);

        var run = await repository.GetVisibleRunAsync(runId, scope, ct).ConfigureAwait(false);
        if (run is null)
            return null;

        if (run.RunType == RunType.Backtest)
        {
            return Unavailable(run, null, Tokens.StatusNotDeployed,
                "This run is a backtest. Choose a paper or live run to compare with its research.");
        }

        StrategyRunEntry? research;
        if (!string.IsNullOrWhiteSpace(researchRunId))
        {
            research = await repository.GetVisibleRunAsync(researchRunId, scope, ct).ConfigureAwait(false);
            if (research is null)
                return null;
            if (research.RunType != RunType.Backtest)
            {
                return Unavailable(run, research, Tokens.StatusNoResearchRun,
                    "The run named for comparison is not a backtest.");
            }
        }
        else
        {
            research = await FindResearchParentAsync(run, scope, ct).ConfigureAwait(false);
            if (research is null)
            {
                return Unavailable(run, null, Tokens.StatusNoResearchRun,
                    "No backtest was found among this run's parents. Name a backtest to compare with.");
            }
        }

        var observedSide = ReadSide(run);
        if (observedSide is null)
        {
            return Unavailable(run, research, Tokens.StatusObservedUnavailable,
                run.EndedAt is null
                    ? "This run has not retained a result yet. A paper or live run retains its result when it ends."
                    : "This run retained no result, so its behaviour cannot be measured.");
        }

        var researchSide = ReadSide(research);
        if (researchSide is null)
        {
            return Unavailable(run, research, Tokens.StatusResearchUnavailable,
                "The backtest retained no result, so there is nothing to compare with.");
        }

        var measures = BuildMeasures(researchSide, observedSide);
        var notes = BuildNotes(run, research, researchSide, observedSide);
        return new StrategyRunResearchComparisonDto(
            run.RunId,
            run.RunType.ToString(),
            research.RunId,
            Tokens.StatusCompared,
            Summarize(measures),
            observedSide.ToWindow(),
            researchSide.ToWindow(),
            run.StrategyArtifactId,
            research.StrategyArtifactId,
            SameVersion(run, research),
            measures,
            notes,
            Method);
    }

    /// <summary>Monday-to-Friday dates from <paramref name="from"/> to <paramref name="to"/> inclusive, at least one.</summary>
    public static int CountWeekdays(DateOnly from, DateOnly to)
    {
        if (to < from)
            (from, to) = (to, from);

        var totalDays = to.DayNumber - from.DayNumber + 1;
        var weekdays = totalDays / 7 * 5;
        for (var offset = 0; offset < totalDays % 7; offset++)
        {
            if (from.AddDays(offset).DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                weekdays++;
        }

        return Math.Max(1, weekdays);
    }

    private static IReadOnlyList<StrategyRunBehaviourMeasureDto> BuildMeasures(Side research, Side observed)
    {
        // A rate from a handful of days or fills is noise on either side of the comparison.
        var fewDays = observed.Weekdays < MinimumWeekdays || research.Weekdays < MinimumWeekdays;
        var fewFills = observed.FillCount is null or < MinimumFills || research.FillCount is null or < MinimumFills;
        var daysDetail =
            $"The run covers {observed.Weekdays} weekday(s) and the backtest {research.Weekdays}; " +
            $"at least {MinimumWeekdays} on each side are needed to read this.";
        var fillsDetail =
            $"The run has {Count(observed.FillCount)} fill(s) and the backtest {Count(research.FillCount)}; " +
            $"at least {MinimumFills} on each side are needed to read this.";

        return
        [
            Measure("fills-per-day", "Fills per weekday", "per-day",
                Divide(research.FillCount, research.Weekdays), Divide(observed.FillCount, observed.Weekdays),
                ActivityLowerMultiple, ActivityUpperMultiple, fewDays, daysDetail,
                "The result does not retain a fill count."),
            Measure("turnover-per-day", "Traded notional per weekday, as a fraction of starting capital",
                "fraction-of-capital-per-day",
                Turnover(research), Turnover(observed),
                ActivityLowerMultiple, ActivityUpperMultiple, fewDays, daysDetail,
                "The result does not retain traded notional, or its starting capital is not positive."),
            Measure("average-fill-notional", "Average notional per fill", "currency",
                Divide(research.TradedNotional, research.FillCount), Divide(observed.TradedNotional, observed.FillCount),
                ActivityLowerMultiple, ActivityUpperMultiple, fewFills, fillsDetail,
                "No fills are retained, so there is no fill size."),
            CommissionMeasure(research, observed),
            // A drawdown beyond the research maximum is read at any length. One inside it says
            // little until the run has had time to fall, so a short window is not read as within.
            Measure("max-drawdown", "Largest fall from a peak, as a fraction of the peak", "fraction",
                research.MaxDrawdownFraction, observed.MaxDrawdownFraction,
                lowerMultiple: null, upperMultiple: 1m, smallSample: fewDays, daysDetail,
                "The result carries no measured drawdown for this run: it is an imported summary, or it describes a whole account.",
                readAboveOnSmallSample: true),
            ReturnMeasure(research, observed)
        ];
    }

    private static StrategyRunBehaviourMeasureDto ReturnMeasure(Side research, Side observed)
    {
        const string context =
            "Shown for context. An average daily return over a short window says little by itself, so no range is applied.";
        var withheld = (research.TotalReturn is null ? "Research" : null, observed.TotalReturn is null ? "Observed" : null) switch
        {
            (null, null) => null,
            (string r, null) => r,
            (null, string o) => o,
            (string r, string o) => $"{r} and observed",
        };
        return new StrategyRunBehaviourMeasureDto(
            "return-per-day", "Net return per weekday", "fraction",
            Round(Divide(research.TotalReturn, research.Weekdays)), Round(Divide(observed.TotalReturn, observed.Weekdays)),
            Ratio: null, LowerBound: null, UpperBound: null, Tokens.ReadingNotJudged,
            withheld is null
                ? context
                : $"{context} {withheld} return is withheld: the retained result describes a whole account or carries no reported return.");
    }

    private static StrategyRunBehaviourMeasureDto CommissionMeasure(Side research, Side observed)
    {
        var researchRate = Bps(research);
        var observedRate = observed.ObservedCommissionRate;
        var detail = observed.CoveredFills is { } count
            ? $"Observed commission and principal are evidenced for {count} of {Count(observed.FillCount)} fills."
            : "The retained result has no observed fill rows to assess commission coverage.";
        if (researchRate is null || observedRate is null)
        {
            return new("commission-bps", "Commission per unit traded", "bps", Round(researchRate), Round(observedRate),
                null, null, null, Tokens.ReadingUnavailable, detail + " A full-tape rate requires complete costs and positive principal.");
        }

        return new("commission-bps", "Commission per unit traded", "bps", Round(researchRate), Round(observedRate),
            null, null, null, Tokens.ReadingNotJudged, detail +
            " Observed principal uses execution sizing. Research uses its retained quote-unit notional. " +
            "The tapes do not establish comparable fee currencies and principal conventions.");
    }

    private static StrategyRunBehaviourMeasureDto Measure(
        string code,
        string label,
        string unit,
        decimal? research,
        decimal? observed,
        decimal? lowerMultiple,
        decimal? upperMultiple,
        bool smallSample,
        string smallSampleDetail,
        string unavailableDetail,
        bool readAboveOnSmallSample = false)
    {
        if (research is null || observed is null)
        {
            return new(code, label, unit, Round(research), Round(observed), null, null, null, Tokens.ReadingUnavailable,
                (research is null ? "Research: " : "Observed: ") + unavailableDetail);
        }

        if (research.Value < 0m)
        {
            // A negative research figure (a net commission rebate) has no meaningful multiple.
            return new(code, label, unit, Round(research), Round(observed), null, null, null, Tokens.ReadingNotJudged,
                "The research figure is negative, so no range applies.");
        }

        var lower = lowerMultiple is { } low ? research.Value * low : (decimal?)null;
        var upper = upperMultiple is { } high ? research.Value * high : (decimal?)null;
        var ratio = research.Value == 0m ? (decimal?)null : observed.Value / research.Value;
        string reading;
        string detail;
        var above = upper is { } limit && observed.Value > limit;
        if (smallSample && !(readAboveOnSmallSample && above))
        {
            reading = Tokens.ReadingSmallSample;
            detail = smallSampleDetail;
        }
        else if (above)
        {
            reading = Tokens.ReadingAbove;
            detail = research.Value == 0m
                ? "Research recorded none; the run recorded some."
                : $"Observed is {ratio:0.##}x research, above the {upperMultiple:0.##}x bound.";
        }
        else if (lower is { } floor && observed.Value < floor)
        {
            reading = Tokens.ReadingBelow;
            detail = $"Observed is {ratio:0.##}x research, below the {lowerMultiple:0.##}x bound.";
        }
        else
        {
            reading = Tokens.ReadingWithin;
            detail = ratio is null ? "Research and the run both recorded none." : $"Observed is {ratio:0.##}x research.";
        }

        return new(code, label, unit, Round(research), Round(observed), Round(ratio), Round(lower), Round(upper), reading, detail);
    }

    private static string Summarize(IReadOnlyList<StrategyRunBehaviourMeasureDto> measures)
    {
        var outside = measures
            .Where(static measure => measure.Reading is Tokens.ReadingAbove or Tokens.ReadingBelow)
            .Select(static measure => measure.Label)
            .ToArray();
        var read = measures.Count(static measure =>
            measure.Reading is Tokens.ReadingAbove or Tokens.ReadingBelow or Tokens.ReadingWithin);
        var unread = measures.Count(static measure =>
            measure.Reading is Tokens.ReadingSmallSample or Tokens.ReadingUnavailable);

        if (read == 0)
        {
            return "Nothing could be read against research yet: every measure is unavailable or rests on too small a sample.";
        }

        var lead = outside.Length == 0
            ? $"All {read} measure(s) that could be read are within the range set from research."
            : $"{outside.Length} of {read} measure(s) that could be read are outside the range set from research: {string.Join("; ", outside)}.";
        return unread == 0 ? lead : $"{lead} {unread} could not be read.";
    }

    private static List<string> BuildNotes(StrategyRunEntry run, StrategyRunEntry research, Side researchSide, Side observedSide)
    {
        var notes = new List<string>();
        var request = research.Metrics!.Request;
        var maximum = request.CommissionMaximum == decimal.MaxValue
            ? "uncapped"
            : FormattableString.Invariant($"maximum {request.CommissionMaximum:G29} per order");
        var model = request.CommissionKind switch
        {
            BacktestCommissionKind.Free => "free",
            BacktestCommissionKind.Percentage => FormattableString.Invariant($"{request.CommissionRate:G29} bp, minimum {request.CommissionMinimum:G29} per order"),
            BacktestCommissionKind.PerShare => FormattableString.Invariant($"{request.CommissionRate:G29} per share, minimum {request.CommissionMinimum:G29} per order, {maximum}"),
            BacktestCommissionKind.BrokerSchedule => $"broker fee schedule {request.CommissionScheduleId} version {request.CommissionScheduleVersion}",
            _ => request.CommissionKind.ToString()
        };
        notes.Add($"Research request commission setting: {model}. The research rate uses retained result amounts.");
        switch (SameVersion(run, research))
        {
            case false:
                notes.Add("The run and the backtest retained different strategy versions, so a difference in behaviour can come from the change in the strategy.");
                break;
            case null:
                notes.Add("At least one of the two runs retained no strategy version, so it is unknown whether they ran the same strategy.");
                break;
        }

        if (DateOnly.FromDateTime(run.StartedAt.UtcDateTime) < observedSide.From)
        {
            notes.Add($"The retained result starts on {observedSide.From:yyyy-MM-dd}, after the run began. Earlier sessions of the run are not in these figures.");
        }

        if (run.EndedAt is null)
        {
            notes.Add("The run is still open; the figures describe the result retained so far.");
        }

        if (observedSide.Weekdays < researchSide.Weekdays)
        {
            notes.Add($"The run covers {observedSide.Weekdays} weekday(s) and the backtest {researchSide.Weekdays}. Rates from a short window vary more than rates from a long one.");
        }

        if (observedSide.InitialCapital != researchSide.InitialCapital)
        {
            notes.Add("Starting capital differs between the two, so average fill size is expected to differ in proportion.");
        }

        return notes;
    }

    private static bool? SameVersion(StrategyRunEntry run, StrategyRunEntry research) =>
        run.StrategyArtifactId is null || research.StrategyArtifactId is null
            ? null
            : string.Equals(run.StrategyArtifactId, research.StrategyArtifactId, StringComparison.Ordinal);

    /// <summary>
    /// The figures a retained result carries under this service's rules for what is measured:
    /// a fill count is null when no fill evidence is retained, and a drawdown is null for an
    /// imported summary. Null when the run retained no result.
    /// </summary>
    internal static StrategyRunRetainedFigures? ReadRetainedFigures(StrategyRunEntry run)
    {
        ArgumentNullException.ThrowIfNull(run);
        return ReadSide(run) is { } side
            ? new StrategyRunRetainedFigures(side.From, side.To, side.FillCount, side.TotalReturn, side.MaxDrawdownFraction)
            : null;
    }

    /// <summary>The retained figures of one run, or null when it retained no result.</summary>
    private static Side? ReadSide(StrategyRunEntry run)
    {
        if (run.Metrics is not { Metrics: { } metrics, Request: { } request } result)
            return null;

        var rows = result.Fills;
        int? coveredFills = run.RunType != RunType.Backtest && rows is { Count: > 0 }
            ? rows.Count(static fill => fill.ObservedCosts is { CommissionReported: true, Principal: > 0m })
            : null;
        decimal? observedCommissionRate = null;
        int? fillCount;
        decimal? notional;
        decimal? commissions;
        if (result.Fills is { Count: > 0 } fills && fills.Count >= run.RetainedFillCount)
        {
            // Every fill row is retained: measure from the rows themselves.
            fillCount = fills.Count;
            notional = fills.Sum(static fill => Math.Abs(fill.FilledQuantity) * fill.FillPrice);
            // Signed, as the research cost report sums it, so a rebate reduces cost on both sides.
            commissions = fills.Sum(static fill => fill.Commission);
            if (coveredFills == fills.Count)
                observedCommissionRate = commissions / fills.Sum(static fill => fill.ObservedCosts!.Principal) * 10_000m;
        }
        else if (result.TcaReport?.CostSummary is { } cost)
        {
            // Research runs drop fill rows before retention; the cost report keeps the totals.
            fillCount = cost.TotalFills;
            notional = cost.TotalNotional;
            commissions = cost.TotalCommissions;
        }
        else if (run.RetainedFillCount == 0 && run.Metrics.Fills is not null &&
                 !run.OutputMetadata.ContainsKey(StrategyRunEntry.RetainedFillCountMetadataKey) &&
                 (run.RunType != RunType.Backtest || !run.HasSummaryOnlyResult))
        {
            // The rows are present and empty, and nothing says rows were dropped: a measured zero.
            // A summary-only backtest (an imported or external result) never had rows to keep,
            // so its empty list is unknown. A paper or live result is summary-only by kind but
            // the engine keeps every fill row it recorded.
            fillCount = 0;
            notional = 0m;
            commissions = 0m;
        }
        else
        {
            fillCount = run.ObservedFillCount ?? (run.RetainedFillCount > 0 ? run.RetainedFillCount : null);
            notional = null;
            commissions = null;
        }

        // Return and drawdown follow the run's performance read: an account-bound paper session
        // measures the whole account and a Lean import may carry placeholders, so neither is
        // shown as this run's figure here when the workspace withholds it.
        var decided = StrategyRunReadService.TryReadAccountOrImportedPerformance(run, out var performance);
        return new Side(
            request.From,
            request.To,
            CountWeekdays(request.From, request.To),
            metrics.InitialCapital,
            fillCount,
            notional,
            commissions,
            coveredFills,
            observedCommissionRate,
            decided ? performance.TotalReturn : metrics.TotalReturn,
            // An imported summary-only backtest carries a placeholder zero, not a measured
            // drawdown. A paper or live result is summary-only by kind but measures its own.
            (run.RunType == RunType.Backtest && run.HasSummaryOnlyResult) || (decided && performance.MaxDrawdown is null)
                ? null
                : metrics.MaxDrawdownPercent);
    }

    /// <summary>
    /// Reads a running run's interim figures against <paramref name="research"/> with the same
    /// measures and ranges as an ended run. Null when the backtest retained no result.
    /// </summary>
    internal static StrategyRunInterimComparison? CompareInterim(StrategyRunEntry research, StrategyRunInterimFigures figures)
    {
        ArgumentNullException.ThrowIfNull(research);
        ArgumentNullException.ThrowIfNull(figures);
        if (ReadSide(research) is not { } researchSide)
            return null;

        var observed = ToSide(figures);
        return new StrategyRunInterimComparison(researchSide.ToWindow(), BuildMeasures(researchSide, observed));
    }

    internal static StrategyRunBehaviourWindowDto InterimWindow(StrategyRunInterimFigures figures) => ToSide(figures).ToWindow();

    private static Side ToSide(StrategyRunInterimFigures figures) => new(
        figures.From,
        figures.To,
        figures.Weekdays,
        figures.StartingCapital,
        figures.FillCount,
        figures.TradedNotional,
        figures.Commissions,
        figures.FillsWithReportedCommission,
        // As for an ended run: a rate needs a reported commission and a principal for every fill.
        figures.FillCount > 0 && figures.FillsWithReportedCommission == figures.FillCount && figures.FillPrincipal > 0m
            ? figures.Commissions / figures.FillPrincipal * 10_000m
            : null,
        figures.TotalReturn,
        figures.MaxDrawdownFraction);

    internal async Task<StrategyRunEntry?> FindResearchParentAsync(
        StrategyRunEntry run,
        StrategyRunReadScope scope,
        CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { run.RunId };
        var parentId = run.ParentRunId;
        for (var depth = 0; depth < MaxLineageDepth && !string.IsNullOrWhiteSpace(parentId) && seen.Add(parentId); depth++)
        {
            var parent = await repository.GetVisibleRunAsync(parentId, scope, ct).ConfigureAwait(false);
            if (parent is null)
                return null;
            if (parent.RunType == RunType.Backtest)
                return parent;
            parentId = parent.ParentRunId;
        }

        return null;
    }

    private static StrategyRunResearchComparisonDto Unavailable(
        StrategyRunEntry run,
        StrategyRunEntry? research,
        string status,
        string summary) =>
        new(run.RunId, run.RunType.ToString(), research?.RunId, status, summary, null, null,
            run.StrategyArtifactId, research?.StrategyArtifactId,
            research is null ? null : SameVersion(run, research), [], [], Method);

    private static decimal? Divide(decimal? numerator, int? denominator) =>
        numerator is null || denominator is null or 0 ? null : numerator.Value / denominator.Value;

    private static decimal? Divide(int? numerator, int denominator) =>
        numerator is null ? null : (decimal)numerator.Value / denominator;

    private static decimal? Turnover(Side side) =>
        side.TradedNotional is null || side.InitialCapital <= 0m
            ? null
            : side.TradedNotional.Value / side.InitialCapital / side.Weekdays;

    private static decimal? Bps(Side side) =>
        side.TradedNotional is null or 0m || side.Commissions is null
            ? null
            : side.Commissions.Value / side.TradedNotional.Value * 10_000m;

    private static string Count(int? value) =>
        value?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "an unknown number of";

    private static decimal? Round(decimal? value) => value is null ? null : Math.Round(value.Value, 6);

    private sealed record Side(
        DateOnly From,
        DateOnly To,
        int Weekdays,
        decimal InitialCapital,
        int? FillCount,
        decimal? TradedNotional,
        decimal? Commissions,
        int? CoveredFills,
        decimal? ObservedCommissionRate,
        decimal? TotalReturn,
        decimal? MaxDrawdownFraction)
    {
        public StrategyRunBehaviourWindowDto ToWindow() =>
            new(From, To, Weekdays, InitialCapital, FillCount, TradedNotional);
    }
}

/// <summary>Figures read from one retained result. A null figure is not retained; it is not zero.</summary>
internal sealed record StrategyRunRetainedFigures(
    DateOnly From,
    DateOnly To,
    int? FillCount,
    decimal? TotalReturn,
    decimal? MaxDrawdownFraction);

/// <summary>
/// What a running run has done so far. A null return or drawdown is not measured for the run; it
/// is not zero.
/// </summary>
/// <param name="Weekdays">Weekdays on which the run was active, so days between activations do not lower a rate.</param>
internal sealed record StrategyRunInterimFigures(
    DateOnly From,
    DateOnly To,
    int Weekdays,
    decimal StartingCapital,
    int FillCount,
    decimal TradedNotional,
    decimal FillPrincipal,
    decimal Commissions,
    int FillsWithReportedCommission,
    decimal? TotalReturn,
    decimal? MaxDrawdownFraction);

internal sealed record StrategyRunInterimComparison(
    StrategyRunBehaviourWindowDto Research,
    IReadOnlyList<StrategyRunBehaviourMeasureDto> Measures);
