using Meridian.Storage.Archival;

namespace Meridian.Storage.Replay;

/// <summary>
/// One JSONL capture opened for a strict read. A closed capture is leased exclusively, so nothing can
/// change it while it is read, and an unknown writer is refused. The live sink keeps the current day's
/// file open, so a file it holds is read as it stood when opened, up to its last complete line.
/// <see cref="OpenSharedAsync"/> serves ordinary queries, which never refuse a writer.
/// </summary>
internal sealed class JsonlCapture : IAsyncDisposable
{
    private readonly FileStream _file;

    private JsonlCapture(FileStream file, long? length)
    {
        _file = file;
        Content = CompressedJsonlStream.Decompress(length is { } end ? new Prefix(file, end) : file, file.Name);
    }

    public string Name => _file.Name;

    public Stream Content { get; }

    /// <param name="sealedLength">
    /// The verified size of a sealed partition. A file the sink holds must still have exactly that size.
    /// </param>
    /// <exception cref="IOException">A writer other than a Meridian sink has the capture open.</exception>
    public static async Task<JsonlCapture> OpenAsync(string path, CancellationToken ct, long? sealedLength = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return new JsonlCapture(await JsonlArchiveFiles.OpenReadAsync(path, ct, FileShare.None).ConfigureAwait(false), null);
            }
            catch (IOException exception) when (ArchiveAppendLock.IsContention(exception))
            {
                if (await TryOpenHeldBySinkAsync(path, sealedLength, ct).ConfigureAwait(false) is { } live)
                    return live;
                // The sink may have closed the file between the two attempts.
                if (attempt == 2)
                    throw;
            }
        }
    }

    /// <summary>
    /// Opens a capture beside any writer. The line the live sink is writing at that moment is left out,
    /// since it is unfinished rather than damaged. A torn tail that no sink is writing is still returned.
    /// </summary>
    public static async Task<JsonlCapture> OpenSharedAsync(string path, CancellationToken ct)
    {
        var file = await JsonlArchiveFiles.OpenReadAsync(path, ct).ConfigureAwait(false);
        try
        {
            if (!file.Name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
                return new JsonlCapture(file, null);

            var length = file.Length;
            var complete = await CompleteLengthAsync(file, length, ct).ConfigureAwait(false);
            if (complete < length)
            {
                // The sink may have finished the line and let go of the file since, so read the length again.
                var writing = await FindHolderAsync(file.Name, ct).ConfigureAwait(false) == JsonlSourceHolder.Writer;
                length = writing ? complete : file.Length;
            }

            file.Position = 0;
            return new JsonlCapture(file, length);
        }
        catch
        {
            await file.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private const int HolderAttempts = 5;
    private static readonly TimeSpan HolderRetryDelay = TimeSpan.FromMilliseconds(5);
    private static readonly object HolderTestGate = new();

    // Every sink holds the source's writer lock while its stream is open. The only test for that is to take
    // the lock exclusively for a moment, which looks like a holder to anyone else testing. Tests in this
    // process therefore take turns, and one that fails is repeated: another process's test is over within
    // microseconds, while a sink keeps the lock for as long as its stream is open.
    private static async Task<JsonlSourceHolder> FindHolderAsync(string source, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            if (JsonlWriteFence.HolderOf(source) is var known && known != JsonlSourceHolder.None)
                return known;
            lock (HolderTestGate)
            {
                if (JsonlWriterLock.TryAcquireExclusive(source, out var unheld, createIfMissing: false))
                {
                    unheld?.Dispose();
                    return JsonlSourceHolder.None;
                }
            }

            if (attempt == HolderAttempts)
                return JsonlSourceHolder.Writer;
            await Task.Delay(HolderRetryDelay, ct).ConfigureAwait(false);
        }
    }

    private static async Task<JsonlCapture?> TryOpenHeldBySinkAsync(string path, long? sealedLength, CancellationToken ct)
    {
        var source = JsonlArchiveFiles.LogicalPath(path);
        var holder = await FindHolderAsync(source, ct).ConfigureAwait(false);
        if (holder == JsonlSourceHolder.None)
            return null;

        var file = await JsonlArchiveFiles.OpenReadAsync(path, ct).ConfigureAwait(false);
        try
        {
            // An archive is replaced whole and never extended in place, so only the plain file has a tail.
            if (!file.Name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
            {
                await file.DisposeAsync().ConfigureAwait(false);
                return null;
            }

            // Maintenance keeps writers out, so a last line without a newline is damage the reader must see.
            var length = file.Length;
            if (holder == JsonlSourceHolder.Writer)
            {
                // Between appends: a failed append is undone before the lease is released, so every complete
                // line seen here stays.
                await using (await JsonlSourceAppendLease.EnterAsync(source, ct).ConfigureAwait(false))
                    length = await CompleteLengthAsync(file, file.Length, ct).ConfigureAwait(false);
            }

            if (sealedLength is { } expected && expected != length)
                throw new InvalidDataException("A verified research partition changed before replay.");
            file.Position = 0;
            return new JsonlCapture(file, length);
        }
        catch
        {
            await file.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<long> CompleteLengthAsync(FileStream file, long end, CancellationToken ct)
    {
        var buffer = new byte[4096];
        while (end > 0)
        {
            var count = (int)Math.Min(buffer.Length, end);
            file.Position = end - count;
            await file.ReadExactlyAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
            var newline = buffer.AsSpan(0, count).LastIndexOf((byte)'\n');
            if (newline >= 0)
                return end - count + newline + 1;
            end -= count;
        }

        return 0;
    }

    public async ValueTask DisposeAsync()
    {
        await Content.DisposeAsync().ConfigureAwait(false);
        await _file.DisposeAsync().ConfigureAwait(false);
    }

    private sealed class Prefix(FileStream inner, long length) : Stream
    {
        private long _remaining = length;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var read = inner.Read(buffer[..(int)Math.Min(buffer.Length, _remaining)]);
            _remaining -= read;
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var read = await inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _remaining)], ct).ConfigureAwait(false);
            _remaining -= read;
            return read;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
