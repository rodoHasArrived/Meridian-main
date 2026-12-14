using System.Text;
using System.Text.Json;
using Meridian.Storage.Archival;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Serialization;

namespace Meridian.Strategies.Storage;

/// <summary>
/// Append-only JSONL store of thesis events under <c>strategies/theses</c>.
/// Concurrency posture: every read of an existing history and every read-then-append holds an
/// exclusive lock file (opened without sharing, as the promotion history is), so a second writer in
/// this or another process waits; lines are appended by copy and rename and are never rewritten.
/// </summary>
public sealed class JsonlInvestmentThesisStore : IInvestmentThesisStore
{
    private readonly string _historyPath;
    private readonly string _lockPath;

    public JsonlInvestmentThesisStore(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        var directory = Path.Combine(dataRoot, "strategies", "theses");
        _historyPath = Path.Combine(directory, "theses.jsonl");
        _lockPath = Path.Combine(directory, "theses.lock");
    }

    /// <inheritdoc />
    public async Task<InvestmentThesisLoad> LoadAsync(CancellationToken ct = default)
    {
        // Nothing has been recorded: there is nothing to lock, and a read creates no directory.
        if (!File.Exists(_historyPath))
            return new InvestmentThesisLoad([], 0);

        await using var authorityLock = await JsonlPromotionRecordStore
            .AcquireAuthorityLockAsync(_lockPath, ct).ConfigureAwait(false);
        return await LoadCoreAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StoredInvestmentThesisEvent>> AppendManyAsync(
        string thesisId,
        Func<IReadOnlyList<StoredInvestmentThesisEvent>, IReadOnlyList<StoredInvestmentThesisEvent>> create,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(thesisId);
        ArgumentNullException.ThrowIfNull(create);

        await using var authorityLock = await JsonlPromotionRecordStore
            .AcquireAuthorityLockAsync(_lockPath, ct).ConfigureAwait(false);
        var existing = (await LoadCoreAsync(ct).ConfigureAwait(false)).Events
            .Where(stored => string.Equals(stored.ThesisId, thesisId, StringComparison.Ordinal))
            .ToArray();
        var created = create(existing);
        if (created.Count == 0)
            return [];
        if (created.Any(item => !string.Equals(item.ThesisId, thesisId, StringComparison.Ordinal)))
            throw new InvalidOperationException("An event can only be appended for the thesis it was read for.");

        var lines = created
            .Select(static item => JsonSerializer.Serialize(item, InvestmentThesisJsonContext.Default.StoredInvestmentThesisEvent))
            .ToArray();
        await AtomicFileWriter.AppendLinesAsync(_historyPath, lines, ct).ConfigureAwait(false);
        return created;
    }

    private async Task<InvestmentThesisLoad> LoadCoreAsync(CancellationToken ct)
    {
        if (!File.Exists(_historyPath))
            return new InvestmentThesisLoad([], 0);

        var events = new List<StoredInvestmentThesisEvent>();
        var unreadable = 0;
        await using var stream = new FileStream(
            _historyPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, FileOptions.Asynchronous);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            try
            {
                var stored = JsonSerializer.Deserialize(line, InvestmentThesisJsonContext.Default.StoredInvestmentThesisEvent);
                // A wording without its criteria list is damaged, not a wording with none.
                if (stored is { ThesisId.Length: > 0, Kind.Length: > 0 } && stored.Revision is null or { Criteria: not null })
                    events.Add(stored);
                else
                    unreadable++;
            }
            catch (JsonException)
            {
                unreadable++;
            }
        }

        return new InvestmentThesisLoad(events, unreadable);
    }
}
