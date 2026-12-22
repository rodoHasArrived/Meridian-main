using System.Security.Cryptography;
using Meridian.Contracts.Operations;

namespace Meridian.Storage.Operations;

public sealed partial class FileOperationalCaseHistoryStore
{
    // The records of the last fully verified history, with the SHA-256 of the exact bytes they came
    // from. Every load hashes those bytes again and reuses the records only when they are identical,
    // so a changed, removed or reordered byte still forces a full verification that reports it.
    // Records are read-only to callers. Guarded by _gate.
    private VerifiedPrefix? _verified;

    private sealed record VerifiedPrefix(
        long Length, byte[] Hash, List<OperationalCaseHistoryRecord> Records, HashSet<string> EventIds);

    /// <summary>
    /// Leaves <paramref name="stream"/> just after the verified bytes when they are unchanged, and at
    /// the start of the file otherwise.
    /// </summary>
    private async Task<VerifiedPrefix?> MatchVerifiedPrefixAsync(HashingReadStream stream, CancellationToken ct)
    {
        var verified = _verified;
        // Nothing is retained while the tail is read and checked: a failure must leave no state behind.
        _verified = null;
        if (verified is null || stream.Length < verified.Length)
        {
            return null;
        }

        var buffer = new byte[65536];
        var remaining = verified.Length;
        while (remaining > 0)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), ct)
                .ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            remaining -= read;
        }

        if (remaining == 0 && CryptographicOperations.FixedTimeEquals(stream.CurrentHash(), verified.Hash))
        {
            return verified;
        }

        stream.Restart();
        return null;
    }

    private void RetainVerified(
        HashingReadStream stream, List<OperationalCaseHistoryRecord> records, HashSet<string> eventIds)
    {
        // Without a final line ending, later bytes could extend the last verified record.
        if (stream.EndsWithLineFeed)
        {
            _verified = new VerifiedPrefix(stream.BytesRead, stream.CurrentHash(), records, eventIds);
        }
    }

    /// <summary>Hashes a file as it is read from start to end.</summary>
    private sealed class HashingReadStream(FileStream inner) : Stream
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        public long BytesRead { get; private set; }

        public bool EndsWithLineFeed { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => inner.Length;

        public override long Position { get => BytesRead; set => throw new NotSupportedException(); }

        public byte[] CurrentHash() => _hash.GetCurrentHash();

        public void Restart()
        {
            inner.Seek(0, SeekOrigin.Begin);
            _ = _hash.GetHashAndReset();
            BytesRead = 0;
            EndsWithLineFeed = false;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count);
            Observe(buffer.AsSpan(offset, read));
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            Observe(buffer.Span[..read]);
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _hash.Dispose();
            }

            base.Dispose(disposing);
        }

        private void Observe(ReadOnlySpan<byte> bytes)
        {
            if (bytes.IsEmpty)
            {
                return;
            }

            _hash.AppendData(bytes);
            BytesRead += bytes.Length;
            EndsWithLineFeed = bytes[^1] == (byte)'\n';
        }
    }
}
