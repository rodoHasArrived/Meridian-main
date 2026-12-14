using System.Text;
using System.Text.Json;
using Meridian.Storage.Archival;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Serialization;

namespace Meridian.Strategies.Storage;

/// <summary>
/// Append-only JSONL store of run reviews under <c>strategies/run-reviews</c>. Appends are
/// serialized across store instances and processes by a lock file beside the history.
/// Concurrency posture: every read of an existing history and every read-then-append holds an
/// exclusive lock file (opened without sharing, as the promotion history is), so a second writer in
/// this or another process waits; lines are appended by copy and rename and are never rewritten.
/// </summary>
public sealed class JsonlStrategyRunReviewStore : IStrategyRunReviewStore
{
    private readonly string _historyPath;
    private readonly string _lockPath;

    public JsonlStrategyRunReviewStore(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        var directory = Path.Combine(dataRoot, "strategies", "run-reviews");
        _historyPath = Path.Combine(directory, "run-reviews.jsonl");
        _lockPath = Path.Combine(directory, "run-reviews.lock");
    }

    /// <inheritdoc />
    public async Task<StrategyRunReviewLoad> LoadAsync(CancellationToken ct = default)
    {
        // Nothing has been recorded: there is nothing to lock, and a read creates no directory.
        if (HistoryIsAbsent())
            return new StrategyRunReviewLoad([], 0);

        await using var authorityLock = await JsonlPromotionRecordStore
            .AcquireAuthorityLockAsync(_lockPath, ct).ConfigureAwait(false);
        return await LoadCoreAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<StoredStrategyRunReview?> AppendAsync(
        string runId,
        Func<IReadOnlyList<StoredStrategyRunReview>, StoredStrategyRunReview?> create,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentNullException.ThrowIfNull(create);

        await using var authorityLock = await JsonlPromotionRecordStore
            .AcquireAuthorityLockAsync(_lockPath, ct).ConfigureAwait(false);
        var existing = (await LoadCoreAsync(ct).ConfigureAwait(false)).Reviews
            .Where(stored => string.Equals(stored.Review.RunId, runId, StringComparison.Ordinal))
            .ToArray();
        var created = create(existing);
        if (created is null)
            return null;
        if (!string.Equals(created.Review.RunId, runId, StringComparison.Ordinal))
            throw new InvalidOperationException("A review can only be appended for the run it was read for.");

        var json = JsonSerializer.Serialize(created, StrategyRunReviewJsonContext.Default.StoredStrategyRunReview);
        await AtomicFileWriter.AppendLinesAsync(_historyPath, [json], ct).ConfigureAwait(false);
        return created;
    }

    /// <summary>
    /// Opens the history, or returns null when it does not exist. Only a missing file or directory
    /// is an empty store. A history that exists and cannot be opened might hold the review that
    /// holds a run, so that failure is thrown to the caller and never read as "no reviews".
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

    private async Task<StrategyRunReviewLoad> LoadCoreAsync(CancellationToken ct)
    {
        if (OpenHistory() is not { } opened)
            return new StrategyRunReviewLoad([], 0);

        var reviews = new List<StoredStrategyRunReview>();
        var unreadable = 0;
        await using var stream = opened;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            try
            {
                var stored = JsonSerializer.Deserialize(line, StrategyRunReviewJsonContext.Default.StoredStrategyRunReview);
                if (stored?.Review is { ReviewId.Length: > 0, RunId.Length: > 0 })
                    reviews.Add(stored);
                else
                    unreadable++;
            }
            catch (JsonException)
            {
                unreadable++;
            }
        }

        return new StrategyRunReviewLoad(reviews, unreadable);
    }
}
