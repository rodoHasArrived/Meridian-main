using System.Text.Json.Serialization;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>Why a scheduled holdout contributes to the review amount or cannot be measured.</summary>
public enum StrategyBuilderWindowStatus
{
    Measured,
    NoSelection,
    TestFailed,
    NoTradingDays,
    MissingBaseline
}

/// <summary>
/// The selected overrides and following test, without the training grid, full simulation or fills.
/// Result is in simulated account units. WithoutWindow holds the other selections fixed.
/// </summary>
public sealed record StrategyBuilderWindowEvidence(
    [property: JsonRequired] int Index,
    [property: JsonRequired] DateOnly TrainFrom,
    [property: JsonRequired] DateOnly TrainTo,
    [property: JsonRequired] DateOnly TestFrom,
    [property: JsonRequired] DateOnly TestTo,
    [property: JsonRequired] IReadOnlyDictionary<string, double>? SelectedParameters,
    [property: JsonRequired] int TrainRunsFailed,
    [property: JsonRequired] double? TrainObjective,
    [property: JsonRequired] double? TestObjective,
    [property: JsonRequired] int? TradingDays,
    [property: JsonRequired] decimal? NetPnl,
    [property: JsonRequired] decimal? RuleContribution,
    [property: JsonRequired] StrategyBuilderWindowStatus Status,
    [property: JsonRequired] decimal? Result,
    [property: JsonRequired] decimal? WithoutWindow);

/// <summary>
/// Sensitivity of the sum of cold-start test results to omitting a single period.
/// The amount assessed can differ from the objective used to choose parameters.
/// </summary>
public sealed record StrategyBuilderWalkForwardDiagnostics(
    [property: JsonRequired] StrategyBuilderObjective Basis,
    [property: JsonRequired] string? DatasetIdentity,
    [property: JsonRequired] IReadOnlyList<StrategyBuilderWindowEvidence> Windows)
{
    public int MeasuredWindows => Windows.Count(row => row.Status == StrategyBuilderWindowStatus.Measured);
    public int PositiveWindows => Windows.Count(row => row.Result > 0m);
    public int PairedObjectives => Windows.Count(HasPair);
    public bool Complete => Windows.Count > 0 && MeasuredWindows == Windows.Count;
    public decimal? Total => Complete ? Windows.Sum(row => row.Result!.Value) : null;

    // Windows are in test order. MaxBy keeps the earliest in a tie.
    private StrategyBuilderWindowEvidence? Strongest =>
        Complete && Windows.Count > 1 ? Windows.MaxBy(row => row.Result) : null;

    public int? StrongestIndex => Strongest?.Index;
    public decimal? WithoutStrongest => Strongest?.WithoutWindow;
    public bool DependsOnStrongest => Total > 0m && WithoutStrongest <= 0m;

    internal (double? Train, double? Test) PairedMeans()
    {
        var paired = Windows.Where(HasPair).ToArray();
        return paired.Length == 0
            ? (null, null)
            : (paired.Average(row => row.TrainObjective!.Value), paired.Average(row => row.TestObjective!.Value));
    }

    private static bool HasPair(StrategyBuilderWindowEvidence row) =>
        row.TradingDays > 0 && row.TrainObjective is not null && row.TestObjective is not null;

    // A legacy study has no window receipts. For new studies reject damaged evidence instead
    // of rendering a partial list as the complete sample or silently trusting a stored subtotal.
    internal bool IsConsistent(StrategyBuilderWalkForwardEvidence study, bool hasRules, StrategyBuilderBacktestRequest assumptions)
    {
        if (Basis != (hasRules ? StrategyBuilderObjective.RuleContribution : StrategyBuilderObjective.NetPnl)
            || string.IsNullOrWhiteSpace(assumptions.WorkingSetId) != string.IsNullOrWhiteSpace(DatasetIdentity)
            || study.Parameters is null || study.TrainingDays < 1 || study.TestDays < 1 || study.StepDays < 0 || study.EmbargoDays < 0
            || Windows is not { Count: > 0 } || Windows.Count != study.Windows)
            return false;

        for (var i = 0; i < Windows.Count; i++)
        {
            var row = Windows[i];
            var offset = (long)i * (study.StepDays == 0 ? study.TestDays : study.StepDays);
            var start = assumptions.From.DayNumber + offset;
            var testStart = start + study.TrainingDays + study.EmbargoDays;
            if (row is null || row.Index != i || row.TestFrom > row.TestTo
                || row.TrainFrom.DayNumber != (study.AnchoredTraining ? assumptions.From.DayNumber : start)
                || row.TestFrom.DayNumber != testStart
                || row.TestTo.DayNumber != Math.Min(testStart + study.TestDays - 1, assumptions.To.DayNumber)
                || (row.SelectedParameters is null) != (row.TrainObjective is null)
                || (row.SelectedParameters is { } selected && (selected.Count != study.Parameters.Count
                    || study.Parameters.Any(range => range?.Name is null || range.Values is null
                        || !selected.TryGetValue(range.Name, out var value) || !range.Values.Contains(value))))
                || row.TestFrom.DayNumber != row.TrainTo.DayNumber + 1 + study.EmbargoDays
                || (i > 0 && row.TestFrom <= Windows[i - 1].TestTo)
                || row.Status != StatusOf(row.SelectedParameters, row.TradingDays, hasRules, row.RuleContribution)
                || (row.TradingDays > 0) != row.NetPnl.HasValue
                || (row.TradingDays is not null && row.SelectedParameters is null)
                || (row.RuleContribution.HasValue && (!hasRules || row.NetPnl is null))
                || row.Result != (hasRules ? row.RuleContribution : row.NetPnl))
                return false;
        }

        try
        {
            var total = Windows.Count > 1 ? Total : null;
            return PairedMeans() == (study.MeanTrainObjective, study.MeanTestObjective)
                && Windows.All(row => row.WithoutWindow == total - row.Result)
                && Windows.Count(row => row.TradingDays > 0) == study.WindowsScored
                && Windows.Sum(row => row.NetPnl) == study.OutOfSampleNetPnl
                && (Windows.Any(row => row.RuleContribution.HasValue) ? Windows.Sum(row => row.RuleContribution) : null)
                    == study.OutOfSampleRuleContribution;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private static StrategyBuilderWindowStatus StatusOf(
        IReadOnlyDictionary<string, double>? parameters, int? days, bool hasRules, decimal? contribution) =>
        parameters is null ? StrategyBuilderWindowStatus.NoSelection
        : days is null ? StrategyBuilderWindowStatus.TestFailed
        : days <= 0 ? StrategyBuilderWindowStatus.NoTradingDays
        : hasRules && contribution is null ? StrategyBuilderWindowStatus.MissingBaseline
        : StrategyBuilderWindowStatus.Measured;

    internal static StrategyBuilderWalkForwardDiagnostics Measure(
        IReadOnlyList<StrategyBuilderWalkForwardWindow> windows, bool hasRules, string? datasetIdentity)
    {
        var rows = new StrategyBuilderWindowEvidence[windows.Count];
        for (var i = 0; i < windows.Count; i++)
        {
            var window = windows[i];
            var test = window.Test;
            var days = test?.Summary?.TradingDays;
            var net = days > 0 ? test!.Summary!.NetPnl : (decimal?)null;
            var contribution = days > 0 ? test!.RuleContribution : null;
            rows[i] = new(window.Index, window.TrainFrom, window.TrainTo, window.TestFrom, window.TestTo,
                window.SelectedParameters, window.TrainRunsFailed, window.TrainObjective, days > 0 ? test!.Objective : null,
                days, net, contribution, StatusOf(window.SelectedParameters, days, hasRules, contribution),
                hasRules ? contribution : net, null);
        }

        var diagnostics = new StrategyBuilderWalkForwardDiagnostics(
            hasRules ? StrategyBuilderObjective.RuleContribution : StrategyBuilderObjective.NetPnl, datasetIdentity, rows);
        if (rows.Length > 1 && diagnostics.Total is { } total)
        {
            for (var i = 0; i < rows.Length; i++)
                rows[i] = rows[i] with { WithoutWindow = total - rows[i].Result };
        }

        return diagnostics;
    }
}
