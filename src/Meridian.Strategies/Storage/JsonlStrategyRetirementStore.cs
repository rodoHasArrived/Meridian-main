using System.Text;
using System.Text.Json;
using Meridian.Storage.Archival;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Serialization;

namespace Meridian.Strategies.Storage;

/// <summary>
/// Append-only JSONL store of retirement post-mortems under <c>strategies/retirements</c>.
/// Concurrency posture: every read of an existing history and every read-then-append holds an
/// exclusive lock file (opened without sharing, as the promotion history is), so a second writer in
/// this or another process waits; lines are appended by copy and rename and are never rewritten.
/// </summary>
public sealed class JsonlStrategyRetirementStore : IStrategyRetirementStore
{
    private readonly string _historyPath;
    private readonly string _lockPath;

    public JsonlStrategyRetirementStore(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        var directory = Path.Combine(dataRoot, "strategies", "retirements");
        _historyPath = Path.Combine(directory, "retirements.jsonl");
        _lockPath = Path.Combine(directory, "retirements.lock");
    }

    /// <inheritdoc />
    public async Task<StrategyRunPostMortemLoad> LoadAsync(CancellationToken ct = default)
    {
        // Nothing has been recorded: there is nothing to lock, and a read creates no directory.
        if (JsonlHistoryFile.IsAbsent(_historyPath))
            return new StrategyRunPostMortemLoad([], 0);

        await using var authorityLock = await JsonlPromotionRecordStore
            .AcquireAuthorityLockAsync(_lockPath, ct).ConfigureAwait(false);
        return await LoadCoreAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<StrategyRunPostMortem?> AppendAsync(
        string runId,
        Func<IReadOnlyList<StrategyRunPostMortem>, StrategyRunPostMortem?> create,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentNullException.ThrowIfNull(create);

        await using var authorityLock = await JsonlPromotionRecordStore
            .AcquireAuthorityLockAsync(_lockPath, ct).ConfigureAwait(false);
        var existing = (await LoadCoreAsync(ct).ConfigureAwait(false)).PostMortems
            .Where(stored => string.Equals(stored.RunId, runId, StringComparison.Ordinal))
            .ToArray();
        var created = create(existing);
        if (created is null)
            return null;
        if (!string.Equals(created.RunId, runId, StringComparison.Ordinal))
            throw new InvalidOperationException("A post-mortem can only be appended for the run it was read for.");

        var json = JsonSerializer.Serialize(created, StrategyRetirementJsonContext.Default.StrategyRunPostMortem);
        await AtomicFileWriter.AppendLinesAsync(_historyPath, [json], ct).ConfigureAwait(false);
        return created;
    }

    private async Task<StrategyRunPostMortemLoad> LoadCoreAsync(CancellationToken ct)
    {
        if (JsonlHistoryFile.OpenOrNull(_historyPath) is not { } opened)
            return new StrategyRunPostMortemLoad([], 0);

        var postMortems = new List<StrategyRunPostMortem>();
        var unreadable = 0;
        await using var stream = opened;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            try
            {
                var stored = JsonSerializer.Deserialize(line, StrategyRetirementJsonContext.Default.StrategyRunPostMortem);
                if (stored is { PostMortemId.Length: > 0, RunId.Length: > 0, ReasonCode.Length: > 0, ReasonText.Length: > 0, RetiredBy.Length: > 0 } &&
                    stored.Realized is not null)
                    postMortems.Add(stored);
                else
                    unreadable++;
            }
            catch (JsonException)
            {
                unreadable++;
            }
        }

        return new StrategyRunPostMortemLoad(postMortems, unreadable);
    }
}
