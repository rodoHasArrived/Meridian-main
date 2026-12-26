using System.Buffers.Binary;
using System.Text;
using Meridian.Contracts.Integrity;
using Meridian.Core.IO;
using Meridian.Storage.Archival;

namespace Meridian.Storage.Reconciliation;

/// <summary>
/// The account journal holds small batch metadata. Both stores compare the current
/// revision at publication and keep immutable source, parse and selection bytes apart.
/// Orphaned content after a failed compare-and-swap cannot admit a financial event.
/// </summary>
public interface IFinancialImportStore
{
    Task<FinancialImportHead?> ReadAsync(string key, CancellationToken ct);
    Task<bool> PublishAsync(string key, long expected, byte[] journal, CancellationToken ct);
    Task<string> RetainAsync(string key, byte[] bytes, CancellationToken ct);
    Task<byte[]> EvidenceAsync(string key, string digest, CancellationToken ct);
}

public sealed record FinancialImportHead(long Revision, byte[] Journal)
{
    internal static byte[] Verify(string digest, byte[] bytes)
    {
        if (!Sha256Digest.FixedEquals(digest, Sha256Digest.Compute(bytes)))
            throw new InvalidDataException("Financial import evidence changed.");
        return bytes;
    }

    internal static string Identifier(string key) => Sha256Digest.IsCanonical(key)
        ? key : throw new ArgumentException("Expected a financial import digest.", nameof(key));
}

/// <summary>
/// Stores one versioned import journal per account on the workstation filesystem.
/// Concurrency posture: <see cref="ExclusiveFileLock"/> serializes journal publishers across
/// processes sharing the same root. A writer checks the revision under the account lease
/// before atomically replacing the journal. Readers verify the digest. Concurrent evidence
/// writes for the same digest publish identical bytes under a separate content address.
/// </summary>
public sealed class FileFinancialImportStore(string dataRoot) : IFinancialImportStore
{
    private const int HeaderBytes = sizeof(long) + 64;
    private readonly RootedPathGuard _guard = new(dataRoot);

    private string PathFor(string key, string name) =>
        _guard.ResolvePath("reconciliation", "financial-imports", FinancialImportHead.Identifier(key), name);

    public async Task<FinancialImportHead?> ReadAsync(string key, CancellationToken ct)
    {
        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(PathFor(key, "journal"), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }

        if (bytes.Length <= HeaderBytes || BinaryPrimitives.ReadInt64LittleEndian(bytes) <= 0)
            throw new InvalidDataException("Invalid financial import journal.");

        return new(BinaryPrimitives.ReadInt64LittleEndian(bytes),
            FinancialImportHead.Verify(Encoding.ASCII.GetString(bytes, sizeof(long), 64), bytes[HeaderBytes..]));
    }

    public async Task<bool> PublishAsync(string key, long expected, byte[] journal, CancellationToken ct)
    {
        await using var lease = await ExclusiveFileLock.AcquireAsync(PathFor(key, "write.lock"), TimeSpan.FromSeconds(30), ct)
            .ConfigureAwait(false);
        var current = await ReadAsync(key, ct).ConfigureAwait(false);
        if ((current?.Revision ?? 0) != expected)
            return false;
        var payload = new byte[HeaderBytes + journal.Length];
        BinaryPrimitives.WriteInt64LittleEndian(payload, checked(expected + 1));
        Encoding.ASCII.GetBytes(Sha256Digest.Compute(journal), payload.AsSpan(sizeof(long), 64));
        journal.CopyTo(payload, HeaderBytes);
        await AtomicFileWriter.WriteAsync(PathFor(key, "journal"), payload, ct).ConfigureAwait(false);
        return true;
    }

    public async Task<string> RetainAsync(string key, byte[] bytes, CancellationToken ct)
    {
        var digest = Sha256Digest.Compute(bytes);
        var path = PathFor(key, FinancialImportHead.Identifier(digest));
        if (!File.Exists(path))
            await AtomicFileWriter.WriteAsync(path, bytes, ct).ConfigureAwait(false);
        else
            await EvidenceAsync(key, digest, ct).ConfigureAwait(false);
        return digest;
    }

    public async Task<byte[]> EvidenceAsync(string key, string digest, CancellationToken ct) =>
        FinancialImportHead.Verify(digest, await File.ReadAllBytesAsync(
            PathFor(key, FinancialImportHead.Identifier(digest)), ct).ConfigureAwait(false));
}
