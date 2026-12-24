using System.Buffers;
using System.Buffers.Binary;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Meridian.Storage.Interfaces;
using Microsoft.Extensions.Logging;

namespace Meridian.Storage.Sinks;

// Replay after a crash. The owner may have acknowledged events in its write-ahead log less often
// than this sink wrote them, so a replayed event can already be in its day file. While a replay is
// open, events are only buffered; each flush then compares a path's events with the lines at the end
// of its file and writes those the file does not hold. Files are never truncated or rewritten.
public sealed partial class JsonlStorageSink
{
    // Room for lines another writer appended after the interrupted window.
    private const int ReplayLookbackSlackBytes = 64 * 1024;

    private bool _replaying;
    private long _replayEventsSuppressed;

    private bool IsReplaying => Volatile.Read(ref _replaying);

    /// <summary>Replayed events skipped because their file already held them.</summary>
    public long ReplayEventsSuppressed => Interlocked.Read(ref _replayEventsSuppressed);

    /// <inheritdoc />
    /// <remarks>
    /// Needs batching, so a chunk can be compared whole, and plain append-only files: a compressed
    /// member cannot be read from its end.
    /// </remarks>
    public bool CanSuppressStoredReplay =>
        _batchOptions.Enabled && _batchOptions.WriteMode == JsonlWriteMode.AppendStream && !_options.Compress;

    /// <inheritdoc />
    public void BeginReplay()
    {
        if (!CanSuppressStoredReplay)
            throw new InvalidOperationException("This JSONL sink is not configured to recognise stored events on replay.");

        Volatile.Write(ref _replaying, true);
    }

    /// <inheritdoc />
    public void EndReplay(bool completed)
    {
        if (!completed)
        {
            foreach (var buffer in _buffers.Values)
                Interlocked.Add(ref _eventsBuffered, -buffer.DrainAll().Count);
        }

        Volatile.Write(ref _replaying, false);
        if (ReplayEventsSuppressed > 0)
            _logger.LogInformation("Replay skipped {Count} events the JSONL files already held", ReplayEventsSuppressed);
    }

    private async Task WriteReplayedBatchAsync(string path, IReadOnlyList<MarketEvent> events, CancellationToken ct)
    {
        await using var lease = await _seals.EnterWriteAsync(ct).ConfigureAwait(false);
        var target = await _seals.WritablePathAsync(path, ct).ConfigureAwait(false);
        var missing = await SelectMissingAsync(target, events, ct).ConfigureAwait(false);
        var writer = _writers.GetOrAdd(target, _writerFactory).Value;

        if (missing.Count > 0)
            await writer.WriteBatchAsync(missing, ct).ConfigureAwait(false);
        else
            await writer.RequireSyncAsync(ct).ConfigureAwait(false);

        Interlocked.Add(ref _replayEventsSuppressed, events.Count - missing.Count);
    }

    // Lines are matched on their whole content and counted, so two identical events in the log are
    // both kept unless the file already holds both.
    private static async Task<IReadOnlyList<MarketEvent>> SelectMissingAsync(
        string path, IReadOnlyList<MarketEvent> events, CancellationToken ct)
    {
        if (!File.Exists(path))
            return events;

        var fingerprints = new UInt128[events.Count];
        long replayedBytes = 0;
        var line = new ArrayBufferWriter<byte>(1024);
        using (var writer = new Utf8JsonWriter(line, WriterState.JsonWriterOptions))
        {
            for (var i = 0; i < events.Count; i++)
            {
                line.ResetWrittenCount();
                writer.Reset(line);
                HighPerformanceJson.WriteTo(writer, events[i]);
                writer.Flush();
                fingerprints[i] = Fingerprint(line.WrittenSpan);
                replayedBytes += line.WrittenCount + 1;
            }
        }

        var stored = await ReadTailFingerprintsAsync(path, replayedBytes + ReplayLookbackSlackBytes, ct).ConfigureAwait(false);
        if (stored.Count == 0)
            return events;

        var missing = new List<MarketEvent>();
        for (var i = 0; i < events.Count; i++)
        {
            if (stored.TryGetValue(fingerprints[i], out var remaining) && remaining > 0)
                stored[fingerprints[i]] = remaining - 1;
            else
                missing.Add(events[i]);
        }

        return missing;
    }

    private static async Task<Dictionary<UInt128, int>> ReadTailFingerprintsAsync(string path, long lookback, CancellationToken ct)
    {
        var stored = new Dictionary<UInt128, int>();
        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1, FileOptions.Asynchronous);
        var start = Math.Max(0, stream.Length - Math.Min(lookback, Array.MaxLength));
        var length = (int)(stream.Length - start);
        var bytes = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            stream.Position = start;
            length = await stream.ReadAtLeastAsync(bytes.AsMemory(0, length), length, throwOnEndOfStream: false, ct).ConfigureAwait(false);
            CountCompleteLines(bytes.AsSpan(0, length), startsAtLine: start == 0, stored);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes);
        }

        return stored;
    }

    // An unterminated last line is a torn write: the writer truncates it before appending, so the
    // event must be written again.
    private static void CountCompleteLines(ReadOnlySpan<byte> tail, bool startsAtLine, Dictionary<UInt128, int> stored)
    {
        if (!startsAtLine)
            tail = tail[(tail.IndexOf((byte)'\n') + 1)..];

        for (var end = tail.IndexOf((byte)'\n'); end >= 0; end = tail.IndexOf((byte)'\n'))
        {
            var fingerprint = Fingerprint(tail[..end]);
            stored[fingerprint] = stored.GetValueOrDefault(fingerprint) + 1;
            tail = tail[(end + 1)..];
        }
    }

    private static UInt128 Fingerprint(ReadOnlySpan<byte> line)
    {
        Span<byte> digest = stackalloc byte[32];
        Sha256Digest.ComputeBytes(line, digest);
        return BinaryPrimitives.ReadUInt128LittleEndian(digest);
    }
}
