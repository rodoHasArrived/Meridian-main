using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Contracts.Integrity;
using Meridian.Core.IO;
using Meridian.Storage.Archival;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>
/// Counts the distinct variants that have been backtested against a saved strategy definition, so
/// the selection evidence of a later sweep can allow for them without the researcher keeping the
/// tally. One file per definition, replaced atomically; it holds hashes, times and the windows used, never results.
/// </summary>
/// <remarks>
/// A variant is the economic content of a definition (its rules and parameter values, not its
/// name, description or version label) together with the window, capital, costs and data
/// selection it was run with. Running the same variant again adds nothing. The count belongs to
/// the definition identifier and survives edits to the definition, because an edited rule tried on
/// the same idea is another look at the same data. It also survives deletion: an identifier used
/// again keeps the earlier count, which errs toward counting too many.
/// A file that cannot be read is reported as unreadable and left as it is. It is never treated as
/// an empty count and never overwritten.
/// </remarks>
public sealed partial class StrategyBuilderTrialLedger
{
    /// <summary>Most distinct variants remembered for one definition. Later ones are counted without being remembered.</summary>
    public const int MaxRememberedTrials = 20_000;

    private const int KeyLength = 32;
    private const int FileVersion = 1;

    private readonly RootedPathGuard _paths;
    private readonly string _root;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <param name="dataRoot">Data root under which the counts are kept.</param>
    /// <param name="clock">Clock for the times recorded; the system clock when omitted.</param>
    public StrategyBuilderTrialLedger(string dataRoot, TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        _paths = new RootedPathGuard(dataRoot);
        _root = Path.Combine(_paths.RootPath, "strategies", "builder-trials");
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>
    /// Identifies one variant: the same rules, parameter values, window, capital, costs and data
    /// selection give the same key whatever the definition is called and in whatever order its
    /// parameters were written.
    /// </summary>
    public static string TrialKey(StrategyBuilderBacktestRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Definition is not { } definition)
            throw new ArgumentException("A variant needs a strategy definition.", nameof(request));

        // Parameters serialize in insertion order, and a sweep rebuilds the dictionary for every
        // combination. Sorting makes the key depend on the values alone.
        var ordered = definition with
        {
            Parameters = new SortedDictionary<string, double>(
                definition.Parameters.ToDictionary(pair => pair.Key, pair => pair.Value), StringComparer.Ordinal)
        };
        // A benchmark measures the run without changing a fill or trade, so it is the same variant.
        var settings = JsonSerializer.Serialize(
            request with { Definition = null, IncludeDailySeries = false, BenchmarkSymbol = null },
            StrategyBuilderJsonContext.Default.StrategyBuilderBacktestRequest);
        return Sha256Digest.ComputeUtf8($"{StrategyDefinitionStore.ComputeEconomicFingerprint(ordered)}\n{settings}")[..KeyLength];
    }

    /// <summary>Reads what has been counted for a definition.</summary>
    public async Task<StrategyBuilderTrialSummary> ReadAsync(
        string tenantId, string companyId, string definitionId, CancellationToken ct = default)
    {
        var path = FilePath(tenantId, companyId, definitionId);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return Summarize(definitionId, await LoadAsync(path, definitionId, ct).ConfigureAwait(false));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// How many variants are on record for the definition other than the ones named, which a study
    /// about to run will count itself. Null when the record cannot be read.
    /// </summary>
    public async Task<int?> CountOtherTrialsAsync(
        string tenantId, string companyId, string definitionId, IReadOnlyCollection<string> excluding, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(excluding);
        var path = FilePath(tenantId, companyId, definitionId);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (file, readable) = await LoadAsync(path, definitionId, ct).ConfigureAwait(false);
            if (!readable)
                return null;
            if (file is null)
                return 0;

            var own = excluding as IReadOnlySet<string> ?? new HashSet<string>(excluding, StringComparer.Ordinal);
            return (int)Math.Min((long)file.Trials.Count(trial => !own.Contains(trial.Key)) + file.Unremembered, int.MaxValue);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Adds the variants that are not already on record. Returns false, and writes nothing, when
    /// the existing record cannot be read.
    /// </summary>
    public async Task<bool> RecordAsync(
        string tenantId,
        string companyId,
        string definitionId,
        StrategyBuilderTrialSource source,
        IReadOnlyCollection<string> keys,
        CancellationToken ct = default,
        StrategyBuilderTrialUse? use = null)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var path = FilePath(tenantId, companyId, definitionId);
        if (keys.Count == 0)
            return true;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (existing, readable) = await LoadAsync(path, definitionId, ct).ConfigureAwait(false);
            if (!readable)
                return false;

            var now = _clock.GetUtcNow();
            var trials = existing?.Trials.ToList() ?? [];
            var known = new HashSet<string>(trials.Select(trial => trial.Key), StringComparer.Ordinal);
            var unremembered = existing?.Unremembered ?? 0;
            var added = 0;
            foreach (var key in keys)
            {
                if (!known.Add(key))
                    continue;
                added++;
                if (trials.Count < MaxRememberedTrials)
                    trials.Add(new StrategyBuilderTrialEntry(key, now, source));
                else
                    unremembered = unremembered == int.MaxValue ? unremembered : unremembered + 1;
            }

            if (added == 0)
                return true;

            var directory = Path.GetDirectoryName(path)!;
            _paths.EnsurePath(directory);
            Directory.CreateDirectory(directory);
            _paths.EnsurePath(path);
            var file = new StrategyBuilderTrialLedgerFile(FileVersion, definitionId, trials, unremembered, now)
            {
                Uses = AddUse(existing?.Uses, use, added)
            };
            await AtomicFileWriter.WriteAsync(
                path, JsonSerializer.Serialize(file, StrategyBuilderJsonContext.Default.StrategyBuilderTrialLedgerFile), ct).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static StrategyBuilderTrialSummary Summarize(string definitionId, (StrategyBuilderTrialLedgerFile? File, bool Readable) loaded)
    {
        if (!loaded.Readable)
            return new StrategyBuilderTrialSummary(definitionId, false, null, 0, null, null, StrategyBuilderTrialSummary.CountingRules);
        if (loaded.File is not { } file)
            return new StrategyBuilderTrialSummary(definitionId, true, 0, 0, null, null, StrategyBuilderTrialSummary.CountingRules);

        return new StrategyBuilderTrialSummary(
            definitionId,
            true,
            (int)Math.Min((long)file.Trials.Count + file.Unremembered, int.MaxValue),
            file.Unremembered,
            file.Trials.Count == 0 ? null : file.Trials.Min(trial => trial.FirstTriedAt),
            file.UpdatedAt,
            StrategyBuilderTrialSummary.CountingRules);
    }

    private static async Task<(StrategyBuilderTrialLedgerFile? File, bool Readable)> LoadAsync(
        string path, string definitionId, CancellationToken ct)
    {
        if (!File.Exists(path))
            return (null, true);

        try
        {
            var file = JsonSerializer.Deserialize(
                await File.ReadAllTextAsync(path, ct).ConfigureAwait(false),
                StrategyBuilderJsonContext.Default.StrategyBuilderTrialLedgerFile);
            var usable = file is { Version: FileVersion, Trials: not null, Unremembered: >= 0 }
                && string.Equals(file.DefinitionId, definitionId, StringComparison.Ordinal)
                && file.Trials.All(static trial => trial is { Key.Length: KeyLength })
                && (file.Uses is null || file.Uses.All(static use => use is { Symbols: not null, Variants: >= 0 }));
            return usable ? (file, true) : (null, false);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // A count that cannot be read is unknown, not zero.
            return (null, false);
        }
    }

    private string FilePath(string tenantId, string companyId, string definitionId) =>
        StrategyDefinitionStore.IsValidId(definitionId)
            ? Path.Combine(_root, StrategyDefinitionStore.ScopeKey(tenantId, companyId), $"{definitionId}.json")
            : throw new ArgumentException("The definition identifier is not usable.", nameof(definitionId));
}

/// <summary>Kind of run that first tried a variant.</summary>
public enum StrategyBuilderTrialSource
{
    /// <summary>A single backtest.</summary>
    Backtest,

    /// <summary>One combination of a parameter sweep.</summary>
    Sweep
}

/// <summary>One variant on record.</summary>
/// <param name="Key">Hash that identifies the variant; see <see cref="StrategyBuilderTrialLedger.TrialKey"/>.</param>
/// <param name="FirstTriedAt">When it was first run to a result.</param>
/// <param name="Source">Kind of run that first tried it.</param>
public sealed record StrategyBuilderTrialEntry(string Key, DateTimeOffset FirstTriedAt, StrategyBuilderTrialSource Source);

/// <summary>Stored form of one definition's count.</summary>
/// <param name="Version">File format version.</param>
/// <param name="DefinitionId">The definition counted.</param>
/// <param name="Trials">Variants remembered, in the order first tried.</param>
/// <param name="Unremembered">Variants counted after the file was full; these cannot be told apart from repeats.</param>
/// <param name="UpdatedAt">When a variant was last added.</param>
public sealed record StrategyBuilderTrialLedgerFile(
    int Version,
    string DefinitionId,
    IReadOnlyList<StrategyBuilderTrialEntry> Trials,
    int Unremembered,
    DateTimeOffset UpdatedAt)
{
    /// <summary>Instruments and dates the variants were run over; null when none were noted. Variants counted before this was kept have no entry.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<StrategyBuilderTrialUse>? Uses { get; init; }
}

/// <summary>What has been counted for one saved definition.</summary>
/// <param name="DefinitionId">The definition.</param>
/// <param name="Readable">False when the record exists and could not be read; the count is then unknown.</param>
/// <param name="DistinctTrials">Distinct variants run to a result; null when unknown.</param>
/// <param name="Unremembered">Part of the count added after the record was full, where a repeat could not be recognized.</param>
/// <param name="FirstTriedAt">When the first variant was counted.</param>
/// <param name="LastTriedAt">When the latest variant was counted.</param>
/// <param name="Notes">What is and is not counted.</param>
public sealed record StrategyBuilderTrialSummary(
    string DefinitionId,
    bool Readable,
    int? DistinctTrials,
    int Unremembered,
    DateTimeOffset? FirstTriedAt,
    DateTimeOffset? LastTriedAt,
    IReadOnlyList<string> Notes)
{
    /// <summary>What is and is not counted, in the words shown to the researcher.</summary>
    public static IReadOnlyList<string> CountingRules { get; } =
    [
        "Counted: each distinct variant backtested or swept against this saved definition that produced a result. A variant is the rules and parameter values with the window, capital, costs and data selection used; running one again adds nothing.",
        "Edits to the definition are counted as further variants of the same idea, and the count is kept when the definition is deleted.",
        "Not counted: runs made before the definition was saved, walk-forward training runs, cost and source comparisons, variants of another saved definition, including one this was copied from or to, and anything tried outside Meridian. Declare those with the study.",
        "The count is a tally of what was tried. It is not evidence about any variant and grants no authority to trade."
    ];
}
