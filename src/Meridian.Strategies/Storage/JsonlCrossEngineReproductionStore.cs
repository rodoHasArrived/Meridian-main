using System.Text;
using System.Text.Json;
using Meridian.Storage.Archival;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Serialization;

namespace Meridian.Strategies.Storage;

/// <summary>
/// Append-only JSONL store of cross-engine reproduction records under
/// <c>strategies/cross-engine</c>. Reads of an existing history and appends hold an exclusive lock
/// file, as the promotion history does; lines are appended by copy and rename and are
/// never rewritten.
/// <para>Concurrency posture: an exclusive cross-process lock serializes appends and reads of existing history.</para>
/// </summary>
public sealed class JsonlCrossEngineReproductionStore : ICrossEngineReproductionStore
{
    private readonly string _historyPath;
    private readonly string _lockPath;

    public JsonlCrossEngineReproductionStore(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        var directory = Path.Combine(dataRoot, "strategies", "cross-engine");
        _historyPath = Path.Combine(directory, "reproductions.jsonl");
        _lockPath = Path.Combine(directory, "reproductions.lock");
    }

    /// <inheritdoc />
    public async Task<CrossEngineReproductionLoad> LoadAsync(CancellationToken ct = default)
    {
        // Nothing has been recorded: there is nothing to lock, and a read creates no directory.
        if (JsonlHistoryFile.IsAbsent(_historyPath))
            return new CrossEngineReproductionLoad([], 0);

        await using var authorityLock = await JsonlPromotionRecordStore
            .AcquireAuthorityLockAsync(_lockPath, ct).ConfigureAwait(false);
        return await LoadCoreAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task AppendAsync(StrategyRunCrossEngineReproduction record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (!IsComplete(record))
            throw new ArgumentException("A reproduction record needs an id, a run id and both engines.", nameof(record));
        if (record.Differences.Count > StrategyRunCrossEngineReproduction.MaxRetainedDifferences)
            throw new ArgumentException(
                $"A reproduction record retains at most {StrategyRunCrossEngineReproduction.MaxRetainedDifferences} differences.", nameof(record));

        var json = JsonSerializer.Serialize(record, CrossEngineReproductionJsonContext.Default.StrategyRunCrossEngineReproduction);
        await using var authorityLock = await JsonlPromotionRecordStore
            .AcquireAuthorityLockAsync(_lockPath, ct).ConfigureAwait(false);
        await AtomicFileWriter.AppendLinesAsync(_historyPath, [json], ct).ConfigureAwait(false);
    }

    private static bool IsComplete(StrategyRunCrossEngineReproduction? record) =>
        record is { RecordId.Length: > 0, RunId.Length: > 0, BaselineEngine.Length: > 0, ComparedEngine.Length: > 0, ComparedEngineName.Length: > 0 }
        && record.Differences is not null
        && record.Differences.All(static difference => difference is { Category.Length: > 0, Subject.Length: > 0 });

    private async Task<CrossEngineReproductionLoad> LoadCoreAsync(CancellationToken ct)
    {
        if (JsonlHistoryFile.OpenOrNull(_historyPath) is not { } opened)
            return new CrossEngineReproductionLoad([], 0);

        var records = new List<StrategyRunCrossEngineReproduction>();
        var unreadable = 0;
        await using var stream = opened;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            try
            {
                var stored = JsonSerializer.Deserialize(line, CrossEngineReproductionJsonContext.Default.StrategyRunCrossEngineReproduction);
                if (IsComplete(stored))
                    records.Add(stored!);
                else
                    unreadable++;
            }
            catch (JsonException)
            {
                unreadable++;
            }
        }

        return new CrossEngineReproductionLoad(records, unreadable);
    }
}
