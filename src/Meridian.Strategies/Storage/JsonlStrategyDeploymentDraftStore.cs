using System.Text;
using System.Text.Json;
using Meridian.Storage.Archival;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Serialization;

namespace Meridian.Strategies.Storage;

/// <summary>
/// Append-only JSONL store of deployment draft events under <c>strategies/deployment-drafts</c>.
/// Concurrency posture: every read of an existing history and every read-then-append holds an
/// exclusive lock file (opened without sharing, as the promotion history is), so a second writer in
/// this or another process waits; lines are appended by copy and rename and are never rewritten.
/// </summary>
public sealed class JsonlStrategyDeploymentDraftStore : IStrategyDeploymentDraftStore
{
    private readonly string _historyPath;
    private readonly string _lockPath;

    public JsonlStrategyDeploymentDraftStore(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        var directory = Path.Combine(dataRoot, "strategies", "deployment-drafts");
        _historyPath = Path.Combine(directory, "deployment-drafts.jsonl");
        _lockPath = Path.Combine(directory, "deployment-drafts.lock");
    }

    /// <inheritdoc />
    public async Task<StrategyDeploymentDraftLoad> LoadAsync(CancellationToken ct = default)
    {
        // Nothing has been recorded: there is nothing to lock, and a read creates no directory.
        if (HistoryIsAbsent())
            return new StrategyDeploymentDraftLoad([], 0);

        await using var authorityLock = await JsonlPromotionRecordStore
            .AcquireAuthorityLockAsync(_lockPath, ct).ConfigureAwait(false);
        return await LoadCoreAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<StoredStrategyDeploymentDraftEvent?> AppendAsync(
        string draftId,
        Func<IReadOnlyList<StoredStrategyDeploymentDraftEvent>, StoredStrategyDeploymentDraftEvent?> create,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(draftId);
        ArgumentNullException.ThrowIfNull(create);

        await using var authorityLock = await JsonlPromotionRecordStore
            .AcquireAuthorityLockAsync(_lockPath, ct).ConfigureAwait(false);
        var existing = (await LoadCoreAsync(ct).ConfigureAwait(false)).Events
            .Where(stored => string.Equals(stored.DraftId, draftId, StringComparison.Ordinal))
            .ToArray();
        var created = create(existing);
        if (created is null)
            return null;
        if (!string.Equals(created.DraftId, draftId, StringComparison.Ordinal))
            throw new InvalidOperationException("An event can only be appended for the draft it was read for.");

        var json = JsonSerializer.Serialize(created, StrategyDeploymentDraftJsonContext.Default.StoredStrategyDeploymentDraftEvent);
        await AtomicFileWriter.AppendLinesAsync(_historyPath, [json], ct).ConfigureAwait(false);
        return created;
    }

    /// <summary>
    /// Whether a parsed line carries the payload its kind requires. A line that parses but has
    /// lost its payload is counted as unreadable, because it might be the wording a promotion cited.
    /// </summary>
    private static bool IsComplete(StoredStrategyDeploymentDraftEvent stored) =>
        stored is { DraftId.Length: > 0, Kind.Length: > 0, Actor.Length: > 0 } && stored.Kind switch
        {
            StrategyDeploymentDraftEventKinds.Created =>
                stored.Source is { SourceRunId.Length: > 0, TargetMode.Length: > 0, StrategyId.Length: > 0 } && IsWording(stored.Revision),
            StrategyDeploymentDraftEventKinds.Revised => IsWording(stored.Revision),
            StrategyDeploymentDraftEventKinds.Withdrawn => true,
            _ => false
        };

    private static bool IsWording(Meridian.Contracts.Workstation.StrategyDeploymentDraftRevisionDto? revision) =>
        revision is { Revision: > 0, Name.Length: > 0, PlannedCapital: > 0m, ParameterOverrides: not null, SourceParameterDigest.Length: > 0 };

    /// <summary>
    /// Opens the history, or returns null when it does not exist. Only a missing file or directory
    /// is an empty store. A history that exists and cannot be opened might hold a cited wording, so
    /// that failure is thrown to the caller and never read as "no drafts".
    /// </summary>
    private FileStream? OpenHistory()
    {
        try
        {
            return new FileStream(
                _historyPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, FileOptions.Asynchronous);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private bool HistoryIsAbsent()
    {
        using var stream = OpenHistory();
        return stream is null;
    }

    private async Task<StrategyDeploymentDraftLoad> LoadCoreAsync(CancellationToken ct)
    {
        if (OpenHistory() is not { } opened)
            return new StrategyDeploymentDraftLoad([], 0);

        var events = new List<StoredStrategyDeploymentDraftEvent>();
        var unreadable = 0;
        await using var stream = opened;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            try
            {
                var stored = JsonSerializer.Deserialize(line, StrategyDeploymentDraftJsonContext.Default.StoredStrategyDeploymentDraftEvent);
                if (stored is not null && IsComplete(stored))
                    events.Add(stored);
                else
                    unreadable++;
            }
            catch (JsonException)
            {
                unreadable++;
            }
        }

        return new StrategyDeploymentDraftLoad(events, unreadable);
    }
}
