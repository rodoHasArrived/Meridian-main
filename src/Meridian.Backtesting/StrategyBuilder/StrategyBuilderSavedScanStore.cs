using System.Text.Json;
using Meridian.Storage.Archival;

namespace Meridian.Backtesting.StrategyBuilder;

/// <summary>Asks for a signal scan to be kept so it can be rerun.</summary>
/// <param name="Name">What to call it.</param>
/// <param name="Scan">The scan. Its date is not kept: each run chooses its own.</param>
public sealed record StrategyBuilderSaveScanRequest(string? Name, StrategyBuilderSignalScanRequest? Scan);

/// <summary>One rule signalling on one candidate.</summary>
/// <param name="Label">Candidate name.</param>
/// <param name="Rule">Rule name.</param>
/// <param name="State">Entered or blocked.</param>
/// <param name="Reason">Why a signal was blocked.</param>
/// <param name="Symbols">The candidate's symbol per instrument alias, which is what identifies it; the label is only its name.</param>
public sealed record StrategyBuilderScanSignal(
    string Label,
    string Rule,
    StrategyBuilderSignalState State,
    string? Reason = null,
    IReadOnlyDictionary<string, string>? Symbols = null);

/// <summary>What a saved scan found the last time it ran.</summary>
/// <param name="RanAt">When it ran.</param>
/// <param name="AsOf">Date it evaluated.</param>
/// <param name="Signals">Rules whose entry condition held on a candidate's latest bar.</param>
public sealed record StrategyBuilderScanRunRecord(DateTimeOffset RanAt, DateOnly AsOf, IReadOnlyList<StrategyBuilderScanSignal> Signals);

/// <summary>A signal scan kept for rerunning.</summary>
/// <param name="ScanId">Identifier.</param>
/// <param name="Name">Name.</param>
/// <param name="SavedAt">When it was saved.</param>
/// <param name="SavedBy">Who saved it.</param>
/// <param name="Scan">The scan as saved.</param>
/// <param name="LastRun">What it found the last time it ran; null until it has.</param>
public sealed record StrategyBuilderSavedScan(
    string ScanId,
    string Name,
    DateTimeOffset SavedAt,
    string SavedBy,
    StrategyBuilderSignalScanRequest Scan,
    StrategyBuilderScanRunRecord? LastRun = null);

/// <summary>A saved scan's latest run, against the one before it.</summary>
/// <param name="Saved">The saved scan, with this run recorded as its last.</param>
/// <param name="Result">The scan result.</param>
/// <param name="NewSignals">Signals present now that the previous run did not have.</param>
/// <param name="EndedSignals">Signals the previous run had that are gone.</param>
/// <param name="HadPreviousRun">False on the first run, when everything is new.</param>
/// <param name="CarriedForward">
/// Signals kept from the previous run because their candidate could not be evaluated this time.
/// They are neither new nor ended: nothing is known about them until the candidate runs again.
/// </param>
public sealed record StrategyBuilderSavedScanRun(
    StrategyBuilderSavedScan Saved,
    StrategyBuilderSignalScanResponse Result,
    IReadOnlyList<StrategyBuilderScanSignal> NewSignals,
    IReadOnlyList<StrategyBuilderScanSignal> EndedSignals,
    bool HadPreviousRun,
    IReadOnlyList<StrategyBuilderScanSignal>? CarriedForward = null);

/// <summary>
/// Keeps signal scans a user wants to rerun, one JSON file per scan, partitioned by tenant and
/// company, with what each found the last time it ran so the next run can say what changed.
/// </summary>
public sealed class StrategyBuilderSavedScanStore
{
    /// <summary>Most scans one tenant and company may keep.</summary>
    public const int MaxScans = 100;

    private readonly string _root;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TimeProvider _clock;

    /// <summary>Creates a store under <paramref name="dataRoot"/>.</summary>
    public StrategyBuilderSavedScanStore(string dataRoot, TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        _root = Path.Combine(Path.GetFullPath(dataRoot), "strategies", "builder", "scans");
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Saves a scan. Null when the scope already keeps <see cref="MaxScans"/>.</summary>
    public async Task<StrategyBuilderSavedScan?> SaveAsync(
        string tenantId, string companyId, string actor, string? name, StrategyBuilderSignalScanRequest scan, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scan);
        var directory = ScopeDirectory(tenantId, companyId);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Directory.Exists(directory) && Directory.EnumerateFiles(directory, "*.json").Count() >= MaxScans)
                return null;

            var trimmed = (name ?? "").Trim();
            var saved = new StrategyBuilderSavedScan(
                Guid.NewGuid().ToString("N")[..16],
                trimmed.Length == 0 ? $"{scan.Definition?.Name} scan" : trimmed[..Math.Min(trimmed.Length, 120)],
                _clock.GetUtcNow(),
                string.IsNullOrWhiteSpace(actor) ? "unknown" : actor,
                scan with { AsOf = null });
            await WriteAsync(directory, saved, ct).ConfigureAwait(false);
            return saved;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Saved scans of the scope, by name.</summary>
    public async Task<IReadOnlyList<StrategyBuilderSavedScan>> ListAsync(string tenantId, string companyId, CancellationToken ct = default)
    {
        var directory = ScopeDirectory(tenantId, companyId);
        if (!Directory.Exists(directory))
            return [];

        var scans = new List<StrategyBuilderSavedScan>();
        foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            if (await ReadAsync(file, ct).ConfigureAwait(false) is { } scan)
                scans.Add(scan);
        }

        return [.. scans.OrderBy(scan => scan.Name, StringComparer.OrdinalIgnoreCase).ThenBy(scan => scan.ScanId, StringComparer.Ordinal)];
    }

    /// <summary>One saved scan, or null when the scope has none with that identifier.</summary>
    public Task<StrategyBuilderSavedScan?> GetAsync(string tenantId, string companyId, string scanId, CancellationToken ct = default) =>
        IsValidId(scanId)
            ? ReadAsync(Path.Combine(ScopeDirectory(tenantId, companyId), $"{scanId}.json"), ct)
            : Task.FromResult<StrategyBuilderSavedScan?>(null);

    /// <summary>
    /// Records what a saved scan just found and reports what changed since its previous run.
    /// Null when the scan no longer exists.
    /// </summary>
    public async Task<StrategyBuilderSavedScanRun?> RecordRunAsync(
        string tenantId, string companyId, string scanId, StrategyBuilderSignalScanResponse result, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (!IsValidId(scanId))
            return null;

        var directory = ScopeDirectory(tenantId, companyId);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (await ReadAsync(Path.Combine(directory, $"{scanId}.json"), ct).ConfigureAwait(false) is not { } saved)
                return null;

            // A candidate is the symbols assigned to the definition's instruments, whatever it is
            // labelled: two candidates may share a label, and a label may be edited.
            static string Candidate(string label, IReadOnlyDictionary<string, string>? symbols) => symbols is { Count: > 0 }
                ? string.Join("|", symbols.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(pair => $"{pair.Key.ToUpperInvariant()}={pair.Value.ToUpperInvariant()}"))
                : $"label:{label}";
            static (string, string) Key(StrategyBuilderScanSignal signal) => (Candidate(signal.Label, signal.Symbols), signal.Rule);

            var rows = result.Rows ?? [];
            var previous = saved.LastRun?.Signals ?? [];

            // A candidate that could not be evaluated says nothing about its signals. They are
            // carried over as they were, so a data outage neither ends them now nor makes them
            // look new when the candidate next runs.
            var failed = rows.Where(row => row.Rules is null).Select(row => Candidate(row.Label, row.Symbols)).ToHashSet(StringComparer.Ordinal);
            StrategyBuilderScanSignal[] carried = [.. previous.Where(signal => failed.Contains(Candidate(signal.Label, signal.Symbols)))];
            StrategyBuilderScanSignal[] evaluated =
            [
                .. rows.SelectMany(row => (row.Rules ?? [])
                    .Where(rule => rule.State is StrategyBuilderSignalState.Entered or StrategyBuilderSignalState.Blocked)
                    .Select(rule => new StrategyBuilderScanSignal(row.Label, rule.Rule, rule.State, rule.Reason, row.Symbols)))
            ];
            StrategyBuilderScanSignal[] signals = [.. evaluated, .. carried];
            var before = previous.Select(Key).ToHashSet();
            var now = signals.Select(Key).ToHashSet();
            var updated = saved with
            {
                LastRun = new StrategyBuilderScanRunRecord(_clock.GetUtcNow(), result.AsOf ?? DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime), signals)
            };
            await WriteAsync(directory, updated, ct).ConfigureAwait(false);
            return new StrategyBuilderSavedScanRun(
                updated, result,
                [.. evaluated.Where(signal => !before.Contains(Key(signal)))],
                [.. previous.Where(signal => !now.Contains(Key(signal)))],
                saved.LastRun is not null,
                carried.Length > 0 ? carried : null);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Deletes a saved scan. False when there was none.</summary>
    public async Task<bool> DeleteAsync(string tenantId, string companyId, string scanId, CancellationToken ct = default)
    {
        if (!IsValidId(scanId))
            return false;

        var path = Path.Combine(ScopeDirectory(tenantId, companyId), $"{scanId}.json");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!File.Exists(path))
                return false;
            File.Delete(path);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static bool IsValidId(string? id) =>
        id is { Length: >= 1 and <= 32 } && id.All(c => c is (>= 'a' and <= 'f') or (>= '0' and <= '9'));

    private string ScopeDirectory(string tenantId, string companyId) =>
        Path.Combine(_root, StrategyDefinitionStore.ScopeKey(tenantId, companyId));

    private static async Task WriteAsync(string directory, StrategyBuilderSavedScan scan, CancellationToken ct)
    {
        Directory.CreateDirectory(directory);
        await AtomicFileWriter.WriteAsync(
            Path.Combine(directory, $"{scan.ScanId}.json"),
            JsonSerializer.Serialize(scan, StrategyBuilderJsonContext.Default.StrategyBuilderSavedScan),
            ct).ConfigureAwait(false);
    }

    private static async Task<StrategyBuilderSavedScan?> ReadAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path))
            return null;

        try
        {
            return JsonSerializer.Deserialize(
                await File.ReadAllTextAsync(path, ct).ConfigureAwait(false),
                StrategyBuilderJsonContext.Default.StrategyBuilderSavedScan);
        }
        catch (JsonException)
        {
            // A file this store cannot read is not a scan it can vouch for.
            return null;
        }
    }
}
