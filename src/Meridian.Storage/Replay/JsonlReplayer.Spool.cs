using System.Buffers;
using System.Globalization;
using System.Text.Json;
using Meridian.Core.Serialization;
using Meridian.Domain.Events;
using Microsoft.Win32.SafeHandles;

namespace Meridian.Storage.Replay;

/// <summary>
/// The private spool behind <see cref="JsonlReplayer"/>: sorted chunks are appended to one file as
/// ordered segments, too many segments are reduced by materialized merge passes, and the remaining
/// ones are merged while pages are read.
/// </summary>
public sealed partial class JsonlReplayer
{
    // The page merge keeps a read buffer per segment between pages (never a handle). Each such
    // replay reserves one budget; when all reservations are taken, a replay collapses to a single
    // segment instead, which retains nothing between pages. Worst case: 64 * 1 MiB.
    internal const int MaxRetainedPageMerges = 64;
    private const int RetainedPageMergeBytes = 1024 * 1024;
    // Segments per page merge, relative to the materialized fan-in: 4 * 16 = 64 buffers of 16 KiB.
    private const int PageMergeFanInFactor = 4;

    private static int _retainedPageMerges;

    private static string NewSpoolPath(string spoolDirectory, string kind) =>
        Path.Combine(spoolDirectory, $"{kind}-{Guid.NewGuid():N}.jsonl");

    private static async ValueTask FlushChunkAsync(SortChunk chunk, SpoolRunWriter writer, CancellationToken ct)
    {
        foreach (var record in chunk.InReplayOrder())
        {
            ct.ThrowIfCancellationRequested();
            await writer.WriteRecordAsync(record.Key, record.Event, ct).ConfigureAwait(false);
        }
        chunk.Clear();
    }

    /// <summary>
    /// Reduces the spool to few enough segments to merge while paging, or to one segment when a
    /// line does not fit its share of the retained budget or no budget is left.
    /// </summary>
    private async Task<SpoolPageReader> PreparePagesAsync(SpoolFile spool, string spoolDirectory, CancellationToken ct)
    {
        while (spool.Segments.Count > _maxMergeReaders * PageMergeFanInFactor)
            spool = await MergePassAsync(spool, spoolDirectory, ct).ConfigureAwait(false);

        if (spool.Segments.Count > 1)
        {
            // Rounded down to a power of two, because that is what the array pool hands out.
            var buffer = Math.Min(SpoolBufferSize,
                (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)(RetainedPageMergeBytes / spool.Segments.Count) + 1) / 2);
            if (spool.LongestLine < buffer && TryReservePageMerge())
                return new SpoolPageReader(spool, buffer, retainBuffers: true);
        }

        while (spool.Segments.Count > 1)
            spool = await MergePassAsync(spool, spoolDirectory, ct).ConfigureAwait(false);
        return new SpoolPageReader(spool, SpoolBufferSize, retainBuffers: false);
    }

    private static bool TryReservePageMerge()
    {
        if (Interlocked.Increment(ref _retainedPageMerges) <= MaxRetainedPageMerges)
            return true;
        Interlocked.Decrement(ref _retainedPageMerges);
        return false;
    }

    /// <summary>Merges each group of up to the fan-in limit into one segment of a new spool file.</summary>
    private async Task<SpoolFile> MergePassAsync(SpoolFile input, string spoolDirectory, CancellationToken ct)
    {
        await using var writer = new SpoolRunWriter(NewSpoolPath(spoolDirectory, "merge"));
        using (var handle = OpenSpool(input.Path))
        {
            for (var offset = 0; offset < input.Segments.Count; offset += _maxMergeReaders)
            {
                ct.ThrowIfCancellationRequested();
                // Merge passes order by the spooled sort key and copy each line's bytes verbatim. The
                // event JSON was produced once when it was spooled and is parsed again only on read-back.
                using var merge = new SegmentMerge(input.Path,
                    input.Segments.Skip(offset).Take(_maxMergeReaders), SpoolBufferSize);
                await merge.StartAsync(handle, ct).ConfigureAwait(false);
                while (merge.Current is { } line)
                {
                    ct.ThrowIfCancellationRequested();
                    await writer.WriteLineAsync(line.Key, line.Line, ct).ConfigureAwait(false);
                    if (!merge.TryAdvance())
                        await merge.AdvanceAsync(handle, ct).ConfigureAwait(false);
                }
            }
        }

        var output = await writer.CompleteAsync(ct).ConfigureAwait(false);
        File.Delete(input.Path);
        return output;
    }

    private static SafeFileHandle OpenSpool(string path) =>
        File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.Asynchronous);

    private static SpoolKey ParseSpoolKey(ReadOnlySpan<byte> line, string path, out int jsonStart)
    {
        // Eight tab-separated key fields in the temporary run, followed by the event JSON.
        Span<Range> fields = stackalloc Range[8];
        var position = 0;
        for (var field = 0; field < fields.Length; field++)
        {
            var tab = line[position..].IndexOf((byte)'\t');
            if (tab < 0)
                throw new InvalidDataException($"Malformed replay spool record in '{path}'.");
            fields[field] = new Range(position, position + tab);
            position += tab + 1;
        }

        if (!long.TryParse(line[fields[0]], NumberStyles.None, CultureInfo.InvariantCulture, out var utcTicks) ||
            !byte.TryParse(line[fields[1]], NumberStyles.None, CultureInfo.InvariantCulture, out var remainder) || remainder > 99 ||
            !int.TryParse(line[fields[2]], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var rank) ||
            !long.TryParse(line[fields[3]], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var sequence) ||
            !long.TryParse(line[fields[4]], NumberStyles.None, CultureInfo.InvariantCulture, out var receiptTicks) ||
            !long.TryParse(line[fields[5]], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var monotonic) ||
            !int.TryParse(line[fields[6]], NumberStyles.None, CultureInfo.InvariantCulture, out var fileIndex) ||
            !long.TryParse(line[fields[7]], NumberStyles.None, CultureInfo.InvariantCulture, out var lineNumber) ||
            fileIndex < 0 ||
            lineNumber <= 0)
        {
            throw new InvalidDataException($"Malformed replay spool position in '{path}'.");
        }

        jsonStart = position;
        return new SpoolKey(utcTicks, remainder, rank, (sequence, receiptTicks, monotonic), fileIndex, lineNumber);
    }

    private static MarketEvent ParseSpoolEvent(ReadOnlySpan<byte> json, string path)
    {
        MarketEvent? evt;
        try
        {
            evt = JsonSerializer.Deserialize<MarketEvent>(json, MarketDataJsonContext.HighPerformanceOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Malformed replay spool event in '{path}'.", ex);
        }

        return evt ?? throw new InvalidDataException($"Null replay spool event in '{path}'.");
    }

    private readonly record struct ReplayRecord(SpoolKey Key, MarketEvent Event);

    /// <summary>One ordered byte range of a spool file. Every line in it, the last included, ends in LF.</summary>
    private readonly record struct SpoolSegment(long Start, long End);

    private sealed record SpoolFile(string Path, IReadOnlyList<SpoolSegment> Segments, int LongestLine);

    /// <summary>Execution ties can span sort runs. Retain their full ordering through every merge pass.</summary>
    private readonly record struct SpoolKey(long UtcTicks, byte NanosecondRemainder, int SymbolRank,
        (long Sequence, long ReceiptTicks, long Monotonic) Order, int FileIndex, long LineNumber)
        : IComparable<SpoolKey>
    {
        public int CompareTo(SpoolKey other)
        {
            var comparison = UtcTicks.CompareTo(other.UtcTicks);
            if (comparison != 0)
                return comparison;
            comparison = NanosecondRemainder.CompareTo(other.NanosecondRemainder);
            if (comparison != 0)
                return comparison;
            comparison = SymbolRank.CompareTo(other.SymbolRank);
            if (comparison != 0)
                return comparison;
            comparison = Order.CompareTo(other.Order);
            if (comparison != 0)
                return comparison;
            comparison = FileIndex.CompareTo(other.FileIndex);
            return comparison != 0 ? comparison : LineNumber.CompareTo(other.LineNumber);
        }
    }

    /// <summary>Bounded in-memory records that are sorted only if they arrived out of replay order.</summary>
    private sealed class SortChunk(int capacity)
    {
        private readonly List<ReplayRecord> _records = new(capacity);
        private SpoolKey _highest;
        private int _lastFileIndex;
        private bool _ordered = true;

        public int Count => _records.Count;

        public bool StartsNewFileOutOfOrder(SpoolKey next) =>
            next.FileIndex != _lastFileIndex && next.CompareTo(_highest) < 0;

        public void Add(ReplayRecord record)
        {
            if (_records.Count == 0 || record.Key.CompareTo(_highest) > 0)
                _highest = record.Key;
            else
                _ordered = false;
            _lastFileIndex = record.Key.FileIndex;
            _records.Add(record);
        }

        public List<ReplayRecord> InReplayOrder()
        {
            if (!_ordered)
                _records.Sort(static (left, right) => left.Key.CompareTo(right.Key));
            return _records;
        }

        public void Clear()
        {
            _records.Clear();
            _ordered = true;
        }
    }

    /// <summary>
    /// Appends spool lines as UTF-8 through a pooled buffer, handing the file whole 64 KiB batches,
    /// and starts a new segment whenever a key does not follow the previous one. The event JSON is
    /// serialized straight to UTF-8 with the same options, so no UTF-16 copy of the line is built.
    /// </summary>
    private sealed class SpoolRunWriter : IBufferWriter<byte>, IAsyncDisposable
    {
        private static readonly JsonWriterOptions JsonOptions = new()
        {
            // HighPerformanceOptions is compact and uses the default encoder. A spool line must
            // never contain a raw newline, so indentation is fixed off here.
            Encoder = MarketDataJsonContext.HighPerformanceOptions.Encoder,
            Indented = false,
            SkipValidation = true
        };

        private readonly string _path;
        private readonly FileStream _stream;
        private readonly Utf8JsonWriter _json;
        private readonly List<SpoolSegment> _segments = [];
        private byte[] _buffer = ArrayPool<byte>.Shared.Rent(SpoolBufferSize * 2);
        private int _written;
        private long _flushed;
        private long _segmentStart;
        private SpoolKey _lastKey;
        private int _longestLine;
        private bool _disposed;

        public SpoolRunWriter(string path)
        {
            _path = path;
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                // Whole lines are batched into the pooled buffer.
                BufferSize = 0,
                Options = FileOptions.Asynchronous
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            _stream = new FileStream(path, options);
            _json = new Utf8JsonWriter(this, JsonOptions);
        }

        private long Position => _flushed + _written;

        // Keep the complete sort key ahead of the JSON so merges never deserialize the event.
        public ValueTask WriteRecordAsync(SpoolKey key, MarketEvent evt, CancellationToken ct)
        {
            var start = BeginLine(key);
            WriteKeyField(key.UtcTicks);
            WriteKeyField(key.NanosecondRemainder);
            WriteKeyField(key.SymbolRank);
            WriteKeyField(key.Order.Sequence);
            WriteKeyField(key.Order.ReceiptTicks);
            WriteKeyField(key.Order.Monotonic);
            WriteKeyField(key.FileIndex);
            WriteKeyField(key.LineNumber);
            StoredMarketEventWriter.WriteTo(_json, evt, MarketDataJsonContext.HighPerformanceOptions);
            _json.Flush();
            _json.Reset();
            return EndLineAsync(start, ct);
        }

        public ValueTask WriteLineAsync(SpoolKey key, ReadOnlyMemory<byte> line, CancellationToken ct)
        {
            var start = BeginLine(key);
            line.Span.CopyTo(GetSpan(line.Length));
            Advance(line.Length);
            return EndLineAsync(start, ct);
        }

        /// <summary>Flushes and closes the file, then describes its ordered segments.</summary>
        public async ValueTask<SpoolFile> CompleteAsync(CancellationToken ct)
        {
            if (_written > 0)
                await FlushAsync(ct).ConfigureAwait(false);
            if (Position > _segmentStart)
                _segments.Add(new SpoolSegment(_segmentStart, Position));
            await DisposeAsync().ConfigureAwait(false);
            return new SpoolFile(_path, _segments, _longestLine);
        }

        public void Advance(int count) => _written += count;

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            Ensure(sizeHint);
            return _buffer.AsMemory(_written);
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            Ensure(sizeHint);
            return _buffer.AsSpan(_written);
        }

        /// <summary>Closes the file without flushing: a spool that was not completed is never read.</summary>
        public async ValueTask DisposeAsync()
        {
            if (_disposed)
                return;
            _disposed = true;
            _json.Dispose();
            var buffer = _buffer;
            _buffer = [];
            ArrayPool<byte>.Shared.Return(buffer);
            await _stream.DisposeAsync().ConfigureAwait(false);
        }

        private long BeginLine(SpoolKey key)
        {
            var start = Position;
            if (start > _segmentStart && key.CompareTo(_lastKey) < 0)
            {
                _segments.Add(new SpoolSegment(_segmentStart, start));
                _segmentStart = start;
            }
            _lastKey = key;
            return start;
        }

        private ValueTask EndLineAsync(long start, CancellationToken ct)
        {
            WriteByte((byte)'\n');
            _longestLine = Math.Max(_longestLine, checked((int)(Position - start)));
            return _written >= SpoolBufferSize ? FlushAsync(ct) : ValueTask.CompletedTask;
        }

        private async ValueTask FlushAsync(CancellationToken ct)
        {
            await _stream.WriteAsync(_buffer.AsMemory(0, _written), ct).ConfigureAwait(false);
            _flushed += _written;
            _written = 0;
        }

        private void WriteKeyField(long value)
        {
            if (!value.TryFormat(GetSpan(20), out var count, default, CultureInfo.InvariantCulture))
                throw new InvalidOperationException("Replay spool key field did not fit its buffer.");
            Advance(count);
            WriteByte((byte)'\t');
        }

        private void WriteByte(byte value)
        {
            GetSpan(1)[0] = value;
            Advance(1);
        }

        private void Ensure(int sizeHint)
        {
            var required = _written + Math.Max(sizeHint, 1);
            if (required <= _buffer.Length)
                return;
            var larger = ArrayPool<byte>.Shared.Rent(Math.Max(required, _buffer.Length * 2));
            _buffer.AsSpan(0, _written).CopyTo(larger);
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = larger;
        }
    }

    /// <summary>
    /// Reads the final spool in replay order, one bounded page at a time. The file is open only
    /// inside <see cref="ReadPageAsync"/>, under the replay I/O admission.
    /// </summary>
    private sealed class SpoolPageReader(SpoolFile spool, int bufferSize, bool retainBuffers) : IDisposable
    {
        private SegmentMerge _merge = new(spool.Path, spool.Segments, bufferSize);
        private bool _started;
        private bool _disposed;

        // The same bounded reader and reservation are reused after the
        // adjusted-series check. The source files are never opened twice.
        public void Rewind()
        {
            _merge.Dispose();
            _merge = new SegmentMerge(spool.Path, spool.Segments, bufferSize);
            _started = false;
        }

        public async Task<IReadOnlyList<MarketEvent>> ReadPageAsync(CancellationToken ct)
        {
            await ReplayIoAdmissions.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                using var handle = OpenSpool(spool.Path);
                if (!_started)
                {
                    await _merge.StartAsync(handle, ct).ConfigureAwait(false);
                    _started = true;
                }

                var records = new List<MarketEvent>(ReplayPageRecordLimit);
                while (records.Count < ReplayPageRecordLimit && _merge.Current is { } line)
                {
                    records.Add(ParseSpoolEvent(line.Json.Span, spool.Path));
                    if (!_merge.TryAdvance())
                        await _merge.AdvanceAsync(handle, ct).ConfigureAwait(false);
                }

                if (!retainBuffers)
                {
                    _merge.ReleaseBuffers();
                    _started = false;
                }
                return records;
            }
            finally
            {
                ReplayIoAdmissions.Release();
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _merge.Dispose();
            if (retainBuffers)
                Interlocked.Decrement(ref _retainedPageMerges);
        }
    }

    /// <summary>K-way merge of ordered segments of one spool file through a caller-owned handle.</summary>
    private sealed class SegmentMerge : IDisposable
    {
        private readonly SegmentCursor[] _cursors;
        private readonly PriorityQueue<SegmentCursor, SpoolKey> _heap;

        public SegmentMerge(string path, IEnumerable<SpoolSegment> segments, int bufferSize)
        {
            _cursors = segments.Select(segment => new SegmentCursor(path, segment, bufferSize)).ToArray();
            _heap = new PriorityQueue<SegmentCursor, SpoolKey>(_cursors.Length);
        }

        /// <summary>The next line in replay order, valid until the merge advances; null at the end.</summary>
        public SegmentCursor? Current => _heap.TryPeek(out var cursor, out _) ? cursor : null;

        public async ValueTask StartAsync(SafeFileHandle handle, CancellationToken ct)
        {
            _heap.Clear();
            foreach (var cursor in _cursors)
            {
                if (await cursor.MoveNextAsync(handle, ct).ConfigureAwait(false))
                    _heap.Enqueue(cursor, cursor.Key);
            }
        }

        /// <summary>Advances without I/O, or returns false when the current segment needs a refill.</summary>
        public bool TryAdvance()
        {
            var cursor = _heap.Peek();
            if (!cursor.TryMoveNext())
                return false;
            _heap.DequeueEnqueue(cursor, cursor.Key);
            return true;
        }

        public async ValueTask AdvanceAsync(SafeFileHandle handle, CancellationToken ct)
        {
            var cursor = _heap.Peek();
            if (await cursor.MoveNextAsync(handle, ct).ConfigureAwait(false))
                _heap.DequeueEnqueue(cursor, cursor.Key);
            else
                _heap.Dequeue();
        }

        /// <summary>Returns every buffer. Each segment resumes at its current line on the next start.</summary>
        public void ReleaseBuffers()
        {
            _heap.Clear();
            foreach (var cursor in _cursors)
                cursor.ReleaseBuffer();
        }

        public void Dispose() => ReleaseBuffers();
    }

    /// <summary>
    /// Reads the LF-terminated lines of one segment as UTF-8 through a pooled buffer. Writers emit
    /// only digits, tabs and compact JSON, which escapes control characters, so LF is the only line
    /// terminator that can occur. <see cref="Line"/> is valid until the cursor moves.
    /// </summary>
    private sealed class SegmentCursor(string path, SpoolSegment segment, int bufferSize)
    {
        private byte[] _buffer = [];
        private long _fileOffset = segment.Start;
        private int _lineStart;
        private int _next;
        private int _end;
        private int _jsonStart;

        public SpoolKey Key { get; private set; }

        public ReadOnlyMemory<byte> Line => _buffer.AsMemory(_lineStart, _next - 1 - _lineStart);

        public ReadOnlyMemory<byte> Json => Line[_jsonStart..];

        public bool TryMoveNext() => TryMoveNext(scanned: 0);

        public async ValueTask<bool> MoveNextAsync(SafeFileHandle handle, CancellationToken ct)
        {
            var scanned = 0;
            while (!TryMoveNext(scanned))
            {
                scanned = _end - _next;
                if (_fileOffset == segment.End)
                {
                    if (scanned > 0)
                        throw new InvalidDataException($"Unterminated replay spool record in '{path}'.");
                    // Nothing is left to resume, so the line is empty from here on.
                    _lineStart = _next;
                    return false;
                }

                if (_buffer.Length == 0)
                {
                    _buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
                }
                else if (_next > 0)
                {
                    // Keep the partial line and refill behind it.
                    _buffer.AsSpan(_next, scanned).CopyTo(_buffer);
                }
                else if (_end == _buffer.Length)
                {
                    var larger = ArrayPool<byte>.Shared.Rent(_buffer.Length * 2);
                    _buffer.AsSpan(0, _end).CopyTo(larger);
                    ArrayPool<byte>.Shared.Return(_buffer);
                    _buffer = larger;
                }
                _lineStart = 0;
                _next = 0;
                _end = scanned;

                var wanted = (int)Math.Min(_buffer.Length - _end, segment.End - _fileOffset);
                var read = await RandomAccess.ReadAsync(handle, _buffer.AsMemory(_end, wanted), _fileOffset, ct)
                    .ConfigureAwait(false);
                if (read == 0)
                    throw new InvalidDataException($"Replay spool '{path}' ended before its recorded length.");
                _fileOffset += read;
                _end += read;
            }

            return true;
        }

        /// <summary>Returns the buffer and rewinds to the current line, which the next move reads again.</summary>
        public void ReleaseBuffer()
        {
            if (_buffer.Length == 0)
                return;
            _fileOffset -= _end - _lineStart;
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = [];
            _lineStart = _next = _end = 0;
        }

        private bool TryMoveNext(int scanned)
        {
            var newline = _buffer.AsSpan(_next + scanned, _end - _next - scanned).IndexOf((byte)'\n');
            if (newline < 0)
                return false;
            _lineStart = _next;
            _next += scanned + newline + 1;
            Key = ParseSpoolKey(_buffer.AsSpan(_lineStart, _next - 1 - _lineStart), path, out _jsonStart);
            return true;
        }
    }
}
