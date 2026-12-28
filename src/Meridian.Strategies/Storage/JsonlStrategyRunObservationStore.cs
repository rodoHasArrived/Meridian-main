using System.Text;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Storage.Archival;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Serialization;

namespace Meridian.Strategies.Storage;

/// <summary>
/// Append-only JSONL store of run observations under <c>strategies/run-observations</c>, one file
/// per run, so reading one run does not read the others. A file is named by a digest of its run
/// identifier.
/// Concurrency posture: every read of an existing history and every read-then-append holds one
/// exclusive lock file for the directory (opened without sharing, as the run review history is), so
/// a second writer in this or another process waits; lines are appended by copy and rename and are
/// never rewritten.
/// </summary>
public sealed class JsonlStrategyRunObservationStore : IStrategyRunObservationStore
{
    private readonly string _directory;
    private readonly string _lockPath;

    public JsonlStrategyRunObservationStore(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        _directory = Path.Combine(dataRoot, "strategies", "run-observations");
        _lockPath = Path.Combine(_directory, "run-observations.lock");
    }

    /// <inheritdoc />
    public async Task AppendAsync(StrategyRunObservationDto observation, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(observation);
        ArgumentException.ThrowIfNullOrWhiteSpace(observation.RunId);
        ArgumentException.ThrowIfNullOrWhiteSpace(observation.ObservationId);

        var path = HistoryPath(observation.RunId);
        await using var authorityLock = await JsonlPromotionRecordStore
            .AcquireAuthorityLockAsync(_lockPath, ct).ConfigureAwait(false);
        var existing = await LoadCoreAsync(path, observation.RunId, ct).ConfigureAwait(false);
        if (existing.Observations.Any(retained =>
                string.Equals(retained.ObservationId, observation.ObservationId, StringComparison.Ordinal)))
        {
            return;
        }

        var json = JsonSerializer.Serialize(observation, StrategyRunObservationJsonContext.Default.StrategyRunObservationDto);
        await AtomicFileWriter.AppendLinesAsync(path, [json], ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<StrategyRunObservationLoad> LoadAsync(string runId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        var path = HistoryPath(runId);
        // Nothing has been observed: there is nothing to lock, and a read creates no directory.
        if (JsonlHistoryFile.IsAbsent(path))
            return new StrategyRunObservationLoad([], 0);

        await using var authorityLock = await JsonlPromotionRecordStore
            .AcquireAuthorityLockAsync(_lockPath, ct).ConfigureAwait(false);
        return await LoadCoreAsync(path, runId, ct).ConfigureAwait(false);
    }

    /// <summary>Read one immutable file version without taking or creating the writer lock.</summary>
    public Task<StrategyRunObservationLoad> ReadSnapshotAsync(string runId, CancellationToken ct) =>
        LoadCoreAsync(HistoryPath(runId), runId, ct);

    private string HistoryPath(string runId) => Path.Combine(_directory, $"{Sha256Digest.ComputeUtf8(runId)}.jsonl");

    private static async Task<StrategyRunObservationLoad> LoadCoreAsync(string path, string runId, CancellationToken ct)
    {
        if (JsonlHistoryFile.OpenOrNull(path) is not { } opened)
            return new StrategyRunObservationLoad([], 0);

        var observations = new List<StrategyRunObservationDto>();
        var unreadable = 0;
        await using var stream = opened;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            try
            {
                var observation = JsonSerializer.Deserialize(line, StrategyRunObservationJsonContext.Default.StrategyRunObservationDto);
                // A line of another run cannot be this run's, whatever file it is in.
                if (observation is { ObservationId.Length: > 0, ActivationId.Length: > 0 } &&
                    string.Equals(observation.RunId, runId, StringComparison.Ordinal))
                    observations.Add(observation);
                else
                    unreadable++;
            }
            catch (JsonException)
            {
                unreadable++;
            }
        }

        return new StrategyRunObservationLoad(observations, unreadable);
    }
}
