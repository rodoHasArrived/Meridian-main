using System.Globalization;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Live.Designer;
using Meridian.Strategies.Models;

namespace Meridian.Strategies.Services;

/// <summary>Reads what a backtest was run on and says where two runs differ, or cannot be shown to match.</summary>
public static class StrategyRunDataBasis
{
    /// <summary>
    /// The run's dates, instruments, starting capital and data identity. Null for paper and live runs,
    /// and for imported runs whose retained request is a placeholder.
    /// </summary>
    public static StrategyRunDataBasisDto? Read(StrategyRunEntry run)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (run.RunType != RunType.Backtest || !StrategyRunReadService.IsMeridianNative(run) || run.Metrics is not { Request: { } request } result)
            return null;

        IEnumerable<string> symbols = request.Symbols is { Count: > 0 } requested ? requested : result.Universe ?? (IEnumerable<string>)[];
        var snapshot = DesignerStrategyVersion.HasRetainedProvenance(run)
            ? run.ParameterSet?.GetValueOrDefault(DesignerStrategyVersion.DataSnapshotKey) : null;
        return new StrategyRunDataBasisDto(
            request.From,
            request.To,
            [.. symbols.Where(static symbol => !string.IsNullOrWhiteSpace(symbol)).Select(static symbol => symbol.Trim().ToUpperInvariant())
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
            result.Metrics is { InitialCapital: > 0m } metrics ? metrics.InitialCapital : null,
            run.DatasetIdentity ?? snapshot)
        {
            DatasetIdentityKind = run.DatasetIdentity is not null ? StrategyRunDatasetIdentityKinds.SealedWorkingSet
                : snapshot is not null ? StrategyRunDatasetIdentityKinds.DesignerSnapshot : null
        };
    }

    /// <summary>Every part of the basis that differs or is not recorded for both runs. Empty means all of it matches.</summary>
    public static IReadOnlyList<StrategyRunBasisIssue> Compare(StrategyRunDataBasisDto? baseline, StrategyRunDataBasisDto? target)
    {
        var issues = new List<StrategyRunBasisIssue>(4);
        Check("window", "Date window", Window(baseline), Window(target));
        Check("universe", "Instruments", Universe(baseline), Universe(target));
        Check("initialCapital", "Starting capital", Capital(baseline), Capital(target));
        Check("dataset", "Dataset", baseline?.DatasetIdentity, target?.DatasetIdentity,
            comparable: string.Equals(baseline?.DatasetIdentityKind, target?.DatasetIdentityKind, StringComparison.Ordinal));
        return issues;

        void Check(string key, string label, string? left, string? right, bool comparable = true)
        {
            if (!comparable || string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
                issues.Add(new(key, label, Blank(left), Blank(right), Established: false));
            else if (!string.Equals(left, right, StringComparison.OrdinalIgnoreCase))
                issues.Add(new(key, label, left, right, Established: true));
        }
    }

    /// <summary>The issues as sentences for a warning list.</summary>
    public static IReadOnlyList<string> Describe(IReadOnlyList<StrategyRunBasisIssue> issues)
    {
        ArgumentNullException.ThrowIfNull(issues);
        var warnings = new List<string>(3);
        var different = issues.Where(static issue => issue.Established).ToArray();
        if (different.Length > 0)
        {
            warnings.Add("The runs were not run on the same basis: " + string.Join("; ", different.Select(static issue =>
                $"{issue.Label.ToLowerInvariant()} {Short(issue, issue.BaseValue!)} against {Short(issue, issue.TargetValue!)}")) +
                ". Part of any difference in results comes from that.");
        }

        var unknown = issues.Where(static issue => !issue.Established && (issue.BaseValue is null || issue.TargetValue is null)).Select(static issue => issue.Label.ToLowerInvariant()).ToArray();
        if (unknown.Length > 0)
            warnings.Add($"Whether the runs used the same {string.Join(", ", unknown)} is not established, because at least one run did not record it.");
        // Both runs recorded a value, but the two values are of different kinds.
        if (issues.Any(static issue => issue is { Established: false, BaseValue: not null, TargetValue: not null }))
            warnings.Add("Whether the runs used the same dataset is not established, because they recorded it in two ways that cannot be compared: a sealed working set and the bars a Strategy Designer backtest captured.");
        return warnings;
    }

    /// <summary>The same sentences for a list of runs, each compared with the first.</summary>
    public static IReadOnlyList<string> DescribeAll(IReadOnlyList<StrategyRunDataBasisDto?> runs)
    {
        ArgumentNullException.ThrowIfNull(runs);
        // For each part a known difference says more than a missing value.
        return Describe([.. runs.Skip(1).SelectMany(run => Compare(runs[0], run))
            .GroupBy(static issue => issue.Key, StringComparer.Ordinal)
            .Select(static group => group.FirstOrDefault(static issue => issue.Established) ?? group.First())]);
    }

    private static string Short(StrategyRunBasisIssue issue, string value) =>
        issue.Key == "dataset" && value.Length > 12 ? value[..12] : value;

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static string? Window(StrategyRunDataBasisDto? basis) => basis is null ? null
        : string.Create(CultureInfo.InvariantCulture, $"{basis.From:yyyy-MM-dd} to {basis.To:yyyy-MM-dd}");

    private static string? Universe(StrategyRunDataBasisDto? basis) => basis is { Symbols.Count: > 0 } ? string.Join(", ", basis.Symbols) : null;

    private static string? Capital(StrategyRunDataBasisDto? basis) => basis?.InitialCapital?.ToString("0.############", CultureInfo.InvariantCulture);
}
