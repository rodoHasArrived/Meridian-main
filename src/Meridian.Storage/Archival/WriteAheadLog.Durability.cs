using System.Text.Json;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;

namespace Meridian.Storage.Archival;

// When a record counts as being on disk, and the append that leaves that step to a later flush.
public sealed partial class WriteAheadLog
{
    // The active segment is only ever written through the handle opened with these options.
    private const FileOptions ActiveSegmentOptions = FileOptions.WriteThrough | FileOptions.Asynchronous;

    /// <summary>
    /// Whether a write to a file opened with <paramref name="options"/> can return before its data
    /// is on disk, so that an explicit fsync has to follow it.
    /// </summary>
    /// <remarks>
    /// On Linux, .NET opens a <see cref="FileOptions.WriteThrough"/> file with <c>O_SYNC</c>, and
    /// open(2) defines each write on such a handle as completing "as though followed by a call to
    /// fsync": data and the metadata needed to read it back. A second fsync then costs another
    /// device flush and protects nothing. This holds only for bytes written through that handle,
    /// which is why segment creation, rotation, fault recovery and dispose still fsync. Windows and
    /// macOS keep the fsync everywhere: write-through there does not promise that the drive's own
    /// cache was emptied.
    /// </remarks>
    internal static bool NeedsFsyncAfterWrite(FileOptions options, bool isLinux) =>
        !isLinux || (options & FileOptions.WriteThrough) == 0;

    /// <summary>
    /// Appends a record without flushing it, whatever the sync mode. The record is not durable
    /// when this returns: the next flush of this log makes it so, together with every record before it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// In <see cref="WalSyncMode.EveryWrite"/> mode a later <see cref="AppendAsync{T}"/> is such a
    /// flush. In <see cref="WalSyncMode.BatchedSync"/> mode it is one only when it reaches the batch
    /// size or the flush delay, so call <see cref="FlushAsync"/> or <see cref="CommitAsync"/> instead.
    /// In <see cref="WalSyncMode.NoSync"/> mode no flush forces data to disk, so nothing is durable.
    /// </para>
    /// <para>
    /// Records reach disk in append order, so a durable record implies that every earlier one is
    /// durable too. The caller must flush before anything that relies on the record happens. If
    /// that flush fails the record is kept and rewritten by the next write to this log.
    /// </para>
    /// </remarks>
    public Task<WalRecord> AppendDeferredAsync<T>(T data, string recordType, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recordType);
        ct.ThrowIfCancellationRequested();
        return AppendSerializedPayloadAsync(SerializePayload(data), recordType, deferFlush: true, ct);
    }

    private static string SerializePayload<T>(T data) => data is MarketEvent marketEvent
        ? JsonSerializer.Serialize(marketEvent, MarketDataJsonContext.Default.MarketEvent)
        : JsonSerializer.Serialize(data, MarketDataJsonContext.HighPerformanceOptions);
}
