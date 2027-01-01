using Meridian.Contracts.Workstation;
using Meridian.Contracts.Operations;
using Meridian.Storage;
using Meridian.Storage.Operations;
using Meridian.Storage.Lifecycle;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Storage;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Reports retained backtest runs as dependents of the stored market data they read, from the
/// strategy-run history that owns them.
/// </summary>
/// <remarks>
/// A completed backtest's scope is its retained request: the requested symbols (or, when the request
/// named none, the universe it actually read) over its <c>From</c>..<c>To</c> dates, starting earlier
/// when it replayed a warm-up. A backtest that has not finished has no retained request yet, so it is
/// reported as depending on all stored data
/// until it ends. A backtest that ended without a retained result is not a dependent: nothing it
/// retained can be reproduced from the data. If the history cannot be read the scan is reported
/// unavailable, never empty.
/// </remarks>
public sealed class RetainedBacktestMarketDataDependencySource : IMarketDataDependencySource
{
    public const string SourceName = MarketDataDependencyCoverage.StrategyRunHistory;
    public const string DependencyKind = "RetainedBacktest";

    private readonly IStrategyRepository _runs;

    private readonly StorageOptions? _options;
    private readonly bool _wrongRoot;

    public RetainedBacktestMarketDataDependencySource(IStrategyRepository runs,
        StorageOptions? options = null, IOperationalCaseHistoryStore? history = null)
    {
        _options = options;
        _runs = runs ?? throw new ArgumentNullException(nameof(runs));
        // A host can attest only its actual journal, using the same root as the publication lease.
        _wrongRoot = options is not null && (runs is not StrategyRunStore store
            || history is not FileOperationalCaseHistoryStore file || !store.UsesHistory(file)
            || !string.Equals(Path.Combine(Path.GetFullPath(options.RootPath), "operations", "case-history.jsonl"),
                file.HistoryPath, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
    }

    public string Name => SourceName;

    public async Task<MarketDataDependencyScan> ScanAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (_wrongRoot)
            return MarketDataDependencyScan.Unavailable(SourceName,
                "This host cannot verify the strategy journal under its configured market-data root.");
        var dependencies = new List<MarketDataDependency>();
        var references = new RetainedWorkingSetReferences();
        var endedWithoutResult = 0;
        string? problem = null;
        try
        {
            await foreach (var run in _runs.GetAllRunsAsync(ct).WithCancellation(ct).ConfigureAwait(false))
            {
                if (run.RunType != RunType.Backtest)
                    continue;

                if (run.Metrics is { Request: null })
                {
                    problem = "A retained backtest result lacks the request needed to determine its market-data scope.";
                    continue;
                }

                var dependency = ToDependency(run);
                if (dependency is null)
                    endedWithoutResult++;
                else
                {
                    dependencies.Add(dependency);
                    if (run.Metrics?.Request is { } request)
                    {
                        var evidence = run.Metrics.ResearchWorkingSet;
                        var id = request.ResearchWorkingSetId ?? evidence?.WorkingSetId;
                        references.Add(id, run.DatasetIdentity);
                        if (evidence is not null)
                        {
                            if (id != evidence.WorkingSetId)
                                problem = "A retained backtest names different working sets in its request and result.";
                            references.Add(id, evidence.DatasetIdentity);
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return new MarketDataDependencyScan(SourceName, MarketDataDependencyCoverageStatus.Unavailable, dependencies,
                $"Strategy-run history could not be read: {ex.Message}");
        }

        // IStrategyRepository.GetAllRunsAsync has an empty compatibility default. Only the
        // host's StrategyRunStore is known to enumerate the entire history. Preserve known
        // dependencies from other adapters without certifying their coverage for disposal.
        if (_runs is not StrategyRunStore)
        {
            return new MarketDataDependencyScan(SourceName, MarketDataDependencyCoverageStatus.Unavailable, dependencies,
                "This repository cannot attest complete strategy-run history for market-data disposal.");
        }

        if (problem is not null)
            return new MarketDataDependencyScan(SourceName, MarketDataDependencyCoverageStatus.Unavailable, dependencies, problem);

        var detail = endedWithoutResult > 0
            ? $"{endedWithoutResult} backtest run(s) ended without a retained result and are not dependents."
            : null;
        var scan = new MarketDataDependencyScan(SourceName, MarketDataDependencyCoverageStatus.Complete, dependencies, detail);
        return await references.IncludeAsync(scan, _options, ct).ConfigureAwait(false);
    }

    /// <summary>The market data a backtest run depends on, or <c>null</c> when it retains nothing that does.</summary>
    public static MarketDataDependency? ToDependency(StrategyRunEntry run)
    {
        ArgumentNullException.ThrowIfNull(run);

        if (run.Metrics?.Request is { } request)
        {
            IReadOnlyList<string>? symbols = request.Symbols is { Count: > 0 } requested
                ? Normalize(requested)
                : run.Metrics.Universe is { Count: > 0 } universe
                    ? Normalize(universe)
                    : null;
            var from = request.WarmupFrom is { } warmup && warmup < request.From ? warmup : request.From;
            var scope = symbols is null ? "all stored symbols" : $"{symbols.Count} symbol(s)";
            return new MarketDataDependency(
                $"strategy-run:{run.RunId}",
                DependencyKind,
                $"Backtest '{run.StrategyName}' run {run.RunId} read {scope} from {from:yyyy-MM-dd} to {request.To:yyyy-MM-dd}.",
                symbols,
                from,
                request.To);
        }

        var inFlight = run.TerminalStatus is StrategyRunStatus.Pending or StrategyRunStatus.Running or StrategyRunStatus.Paused
            || (run.TerminalStatus is null && run.EndedAt is null);
        if (!inFlight)
            return null;

        return new MarketDataDependency(
            $"strategy-run:{run.RunId}",
            DependencyKind,
            $"Backtest '{run.StrategyName}' run {run.RunId} has not finished and has not retained its data scope; all stored data is treated as in use.",
            null,
            null,
            null);
    }

    private static string[] Normalize(IEnumerable<string> symbols) => symbols
        .Where(static symbol => !string.IsNullOrWhiteSpace(symbol))
        .Select(static symbol => symbol.Trim().ToUpperInvariant())
        .Distinct(StringComparer.Ordinal)
        .Order(StringComparer.Ordinal)
        .ToArray();
}
