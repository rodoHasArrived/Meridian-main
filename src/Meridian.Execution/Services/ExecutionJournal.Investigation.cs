namespace Meridian.Execution.Services;

/// <summary>Published by the existing writer on initialization. Reading this handle cannot create or repair a WAL.</summary>
public sealed class ExecutionJournalView
{
    private ExecutionJournal? _owner;
    internal void Publish(ExecutionJournal journal) => Volatile.Write(ref _owner, journal);

    public Task<ExecutionAttemptSnapshot?> ReadAsync(Guid account, DateTimeOffset? cut, CancellationToken ct) =>
        Volatile.Read(ref _owner)?.SnapshotAsync(account, cut, ct) ?? Task.FromResult<ExecutionAttemptSnapshot?>(null);
}

public sealed record ExecutionAttemptSnapshot(IReadOnlyList<JournalOrder> Attempts, Guid Instance, int Revision);

public sealed partial class ExecutionJournal
{
    public ExecutionJournalView? InvestigationView { private get; init; }
    private readonly Guid _instance = Guid.NewGuid();
    private readonly Dictionary<Guid, List<int>> _accountPositions = [];

    internal async Task<ExecutionAttemptSnapshot?> SnapshotAsync(Guid account, DateTimeOffset? cut, CancellationToken ct)
    {
        if (account == Guid.Empty)
            return null;
        List<ExecutionJournalEntry> retained = [];
        int revision = 0;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_initialized)
                return null;
            if (_accountPositions.TryGetValue(account, out var positions))
            {
                if (positions.Count > 150_000)
                    return null;
                foreach (var index in positions)
                {
                    ct.ThrowIfCancellationRequested();
                    if (index >= _durableCount)
                        break;
                    revision++;
                    var entry = _entries[index];
                    if (entry.ActivityFill is null && (cut is null || entry.RecordedAt <= cut))
                        retained.Add(entry);
                }
            }
        }
        finally { _gate.Release(); }

        List<JournalOrder> attempts = [];
        foreach (var attempt in GroupAttempts(retained, null))
        {
            ct.ThrowIfCancellationRequested();
            attempts.Add(ProjectOrder(account, attempt));
        }
        return new(attempts, _instance, revision);
    }
}
