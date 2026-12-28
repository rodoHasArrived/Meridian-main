using Meridian.Domain.Events;

namespace Meridian.Storage.Interfaces;

/// <summary>
/// A sink that can say, after a crash, whether it already holds an event it accepted since its last
/// checkpoint. That lets the pipeline flush and commit many batches at once: the write-ahead log keeps
/// every event of the open window, and recovery replays only those the sink does not hold.
/// </summary>
public interface ICheckpointedStorageSink : IRecoveredEventSink
{
    /// <summary>
    /// Captures where each file ends, for <see cref="SaveCheckpointAsync"/>. Call it only when every
    /// event the sink has accepted belongs to the checkpoint being taken.
    /// </summary>
    SinkCheckpoint CaptureCheckpoint();

    /// <summary>
    /// Records <paramref name="checkpoint"/> once everything up to it is flushed and its write-ahead log
    /// records are committed. The record only shortens the recovery scan: a missing, stale or damaged
    /// one makes recovery read more of a file and never changes its answer.
    /// </summary>
    Task SaveCheckpointAsync(SinkCheckpoint checkpoint, CancellationToken ct = default);
}

/// <summary>A sink that can tell startup recovery which events it already stored before a crash.</summary>
public interface IRecoveredEventSink : IStorageSink
{
    /// <summary>
    /// Whether the file that <paramref name="evt"/> belongs to already holds an event with the same
    /// <paramref name="identity"/> after the last checkpoint. When it does, the file is flushed to disk
    /// by the next <see cref="IStorageSink.FlushAsync"/>. Startup recovery only.
    /// When it does not, append the same event instance: a sink that fans out then writes it only to
    /// the children that lack it.
    /// </summary>
    ValueTask<bool> HoldsSinceCheckpointAsync(
        MarketEvent evt, Func<MarketEvent, string?> identity, CancellationToken ct = default);

    /// <summary>Releases what <see cref="HoldsSinceCheckpointAsync"/> read.</summary>
    void EndRecovery();
}

/// <summary>Length in bytes of each file at a checkpoint, by full path.</summary>
public sealed record SinkCheckpoint(IReadOnlyDictionary<string, long> FileLengths);

/// <summary>Optional fan-out checkpoint support. Sequence numbers belong to the WAL, never the feed.</summary>
public interface IWalCheckpointSink : ICheckpointedStorageSink
{
    bool SupportsCheckpoints { get; }
    Task InitializeWindowAsync(Archival.WriteAheadLog wal, CancellationToken ct);
    void TrackSequence(MarketEvent evt, long sequence);
}
