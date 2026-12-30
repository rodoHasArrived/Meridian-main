using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace Meridian.Storage.Archival;

/// <summary>
/// Constant-space evidence for the unconfirmed part of an append stream.
/// Used only in memory under the writer gate and source append lease. File
/// identity and length alone cannot detect a rewrite on the same inode.
/// </summary>
internal sealed class JsonlPendingRange : IDisposable
{
    private readonly IncrementalHash _digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private long _start;
    private long _end;

    public void Extend(SafeFileHandle file, long start, long end)
    {
        if (end < start || end < _end)
            throw new IOException("The unconfirmed JSONL range has been shortened.");

        if (start < _start)
        {
            // Recovery can discover previously stored records before our
            // first append. Validate our existing evidence before expanding.
            Verify(file);
            _digest.GetHashAndReset();
            _end = 0;
        }

        if (_end == 0)
            _start = _end = start;

        // A cooperating writer may have appended between our batches.
        // Include those bytes when extending the contiguous range.
        ReadInto(_digest, file, _end, end);
        _end = end;
    }

    public void Verify(SafeFileHandle file)
    {
        using var current = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        ReadInto(current, file, _start, _end);
        Span<byte> expected = stackalloc byte[SHA256.HashSizeInBytes];
        Span<byte> observed = stackalloc byte[SHA256.HashSizeInBytes];
        _digest.GetCurrentHash(expected);
        current.GetHashAndReset(observed);
        if (!observed.SequenceEqual(expected))
            throw new IOException("The published JSONL file no longer contains the unconfirmed write.");
    }

    private static void ReadInto(IncrementalHash digest, SafeFileHandle file, long offset, long end)
    {
        if (offset == end)
            return;

        Span<byte> buffer = stackalloc byte[(int)Math.Min(end - offset, 16 * 1024)];
        while (offset < end)
        {
            var count = RandomAccess.Read(file, buffer[..(int)Math.Min(buffer.Length, end - offset)], offset);
            if (count == 0)
                throw new EndOfStreamException("An unconfirmed JSONL range is incomplete.");
            digest.AppendData(buffer[..count]);
            offset += count;
        }
    }

    public void Dispose() => _digest.Dispose();
}
