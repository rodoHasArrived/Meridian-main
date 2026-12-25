using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Workstation;
using Meridian.Storage.Lifecycle;
using Meridian.Strategies.Models;
using Meridian.Strategies.Services;

namespace Meridian.Backtesting.PriceChanges;

/// <summary>
/// One retained backtest or study whose recorded data scope covers a price. Whether the price
/// changes its result is not known until it is run again.
/// </summary>
/// <param name="From">First day whose prices were read, including any warm-up before the studied window.</param>
/// <param name="SymbolRecorded">False when the research did not record its symbols, so it may have read this one.</param>
/// <param name="CanRunAgain">A retained Strategy Builder backtest can be run again for comparison; other studies cannot.</param>
public sealed record ResearchUsingPrice(
    string Id,
    string Kind,
    string Name,
    DateTimeOffset RecordedAtUtc,
    DateOnly? From,
    DateOnly? To,
    bool SymbolRecorded,
    bool Finished,
    string? RunId = null,
    string? DefinitionId = null,
    string? EvidenceId = null,
    bool CanRunAgain = false);

/// <summary>Research covering a price. When <see cref="IsComplete"/> is false, an empty list proves nothing.</summary>
public sealed record ResearchUsingPriceReport(
    string Symbol,
    IReadOnlyList<DateOnly> Dates,
    bool IsComplete,
    IReadOnlyList<string> Problems,
    IReadOnlyList<ResearchUsingPrice> Research);

/// <summary>
/// Finds the retained research that read a stored price, from the same dependency sources retention
/// uses. Those scan every tenant, so each match is confirmed against the caller's own records before
/// it is named. It reads only; it runs nothing.
/// </summary>
public sealed class ResearchUsingPriceService(
    IEnumerable<IMarketDataDependencySource> sources,
    StrategyBuilderEvidenceStore evidence,
    StrategyRunReadService? runs)
{
    public const int MaximumDates = 4;
    private const string BacktestProblem = "Backtest history could not be fully read.";
    private const string StudyProblem = "Strategy Builder research could not be fully read.";
    private const string RunPrefix = "strategy-run:";
    private const string StudyPrefix = "strategy-builder-research:";

    private readonly IMarketDataDependencySource[] _sources = [.. sources];

    public async Task<ResearchUsingPriceReport> FindAsync(
        string tenantId, string companyId, string symbol, IReadOnlyList<DateOnly> dates, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(companyId);
        ArgumentNullException.ThrowIfNull(dates);
        if (string.IsNullOrWhiteSpace(symbol))
            throw new ArgumentException("Name the instrument.");
        if (dates.Count is 0 or > MaximumDates)
            throw new ArgumentException($"Give between 1 and {MaximumDates} price dates.");

        var wanted = symbol.Trim().ToUpperInvariant();
        var problems = new List<string>();
        var matched = new List<ResearchUsingPrice>();

        var backtests = await MatchesAsync(MarketDataDependencyCoverage.StrategyRunHistory, BacktestProblem, wanted, dates, problems, ct).ConfigureAwait(false);
        if (runs is null)
            problems.Add("Backtest history is not available on this host.");
        else if (backtests.Count > 0)
            await AddAsync(BacktestProblem, () => OwnBacktestsAsync(runs, tenantId, companyId, backtests, ct)).ConfigureAwait(false);

        var studies = await MatchesAsync(MarketDataDependencyCoverage.StrategyBuilderResearch, StudyProblem, wanted, dates, problems, ct).ConfigureAwait(false);
        await AddAsync(StudyProblem, () => OwnStudiesAsync(tenantId, companyId, studies, ct)).ConfigureAwait(false);

        return new ResearchUsingPriceReport(wanted, dates, problems.Count == 0, [.. problems.Distinct(StringComparer.Ordinal)],
            [.. matched.OrderByDescending(static item => item.RecordedAtUtc).ThenBy(static item => item.Id, StringComparer.Ordinal)]);

        async Task AddAsync(string problem, Func<Task<IReadOnlyList<ResearchUsingPrice>>> read)
        {
            try
            {
                matched.AddRange(await read().ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
            {
                problems.Add(problem);
            }
        }
    }

    private async Task<IReadOnlyList<MarketDataDependency>> MatchesAsync(
        string sourceName, string problem, string symbol, IReadOnlyList<DateOnly> dates, List<string> problems, CancellationToken ct)
    {
        var source = _sources.FirstOrDefault(candidate => string.Equals(candidate.Name, sourceName, StringComparison.Ordinal));
        if (source is null)
        {
            problems.Add(problem);
            return [];
        }

        // The scan's own detail can describe other tenants' records, so only the fixed text is reported.
        var scan = await source.ScanAsync(ct).ConfigureAwait(false);
        if (scan.Status != MarketDataDependencyCoverageStatus.Complete)
            problems.Add(problem);
        return [.. scan.Dependencies.Where(dependency =>
            dates.Any(date => dependency.Covers(new MarketDataPartitionScope(symbol, null, date, date))))];
    }

    private static async Task<IReadOnlyList<ResearchUsingPrice>> OwnBacktestsAsync(
        StrategyRunReadService runs, string tenantId, string companyId, IReadOnlyList<MarketDataDependency> matches, CancellationToken ct)
    {
        var own = (await runs.GetRunsAsync(null, RunType.Backtest, new StrategyRunReadScope(tenantId, companyId), ct).ConfigureAwait(false))
            .ToDictionary(static run => run.RunId, StringComparer.Ordinal);
        return [.. matches
            .Where(static match => match.DependencyId.StartsWith(RunPrefix, StringComparison.Ordinal))
            .Select(match => (Match: match, Run: own.GetValueOrDefault(match.DependencyId[RunPrefix.Length..])))
            .Where(static pair => pair.Run is not null)
            .Select(static pair => new ResearchUsingPrice(
                pair.Match.DependencyId, "Backtest", pair.Run!.StrategyName, pair.Run.StartedAt, pair.Match.From, pair.Match.To,
                pair.Match.Symbols is { Count: > 0 },
                // An unfinished run has not kept its dates; a finished one always has.
                pair.Match.From is not null, RunId: pair.Run.RunId))];
    }

    private async Task<IReadOnlyList<ResearchUsingPrice>> OwnStudiesAsync(
        string tenantId, string companyId, IReadOnlyList<MarketDataDependency> matches, CancellationToken ct)
    {
        var found = new List<ResearchUsingPrice>();
        var keyed = matches
            .Where(static match => match.DependencyId.StartsWith(StudyPrefix, StringComparison.Ordinal))
            .Select(static match => (Match: match, Key: match.DependencyId[StudyPrefix.Length..].Split('/')))
            .Where(static pair => pair.Key.Length == 2);
        foreach (var definition in keyed.GroupBy(static pair => pair.Key[0], StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            var own = (await evidence.ReadAsync(tenantId, companyId, definition.Key, ct).ConfigureAwait(false)).Evidence
                .ToDictionary(static record => record.EvidenceId, StringComparer.Ordinal);
            foreach (var (match, key) in definition)
            {
                if (!own.TryGetValue(key[1], out var record))
                    continue;
                found.Add(new ResearchUsingPrice(
                    match.DependencyId, record.Kind.ToString(), record.Definition?.Name ?? record.DefinitionId, record.RecordedAt,
                    match.From, match.To, match.Symbols is { Count: > 0 }, Finished: true,
                    DefinitionId: record.DefinitionId, EvidenceId: record.EvidenceId,
                    CanRunAgain: record.Kind == StrategyBuilderEvidenceKind.Backtest));
            }
        }

        return found;
    }
}

/// <summary>Wire format of the research-using-a-price API.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(ResearchUsingPriceReport))]
public sealed partial class ResearchUsingPriceJsonContext : JsonSerializerContext;
