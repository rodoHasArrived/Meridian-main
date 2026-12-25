using System.IO.Compression;
using Meridian.Contracts.Integrity;
using Meridian.Storage.Replay;
using Microsoft.Extensions.Logging;

namespace Meridian.Storage.Archival;

/// <summary>
/// Late writes to a partition that maintenance has compressed. Compression publishes
/// <c>x.jsonl.gz</c> and deletes <c>x.jsonl</c>; every later writer must extend that archive with a
/// gzip member rather than recreate <c>x.jsonl</c> beside it, which replay rejects as two
/// conflicting representations of one archive.
/// </summary>
internal static class PublishedJsonlArchive
{
    /// <summary>
    /// Bounded by the copy of one archive plus a competing appender's; a holder wedged longer than
    /// this is a storage fault to surface, not contention to wait out.
    /// </summary>
    internal static readonly TimeSpan AppendLockTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Appends to the archive published for <paramref name="plainPath"/>. The caller holds that path's
    /// write fence and shared writer lock. Returns false when no archive applies and the plain file
    /// is the place to write. Copy-on-write costs O(archive size) per call; that is acceptable only
    /// because compression selects closed partition periods, so this serves rare late writes.
    /// </summary>
    internal static async Task<bool> TryAppendAsync(string plainPath, Func<Stream, Task> writePlain,
        ILogger? logger, Action? checksumFault, CancellationToken ct)
    {
        var archive = plainPath + ".gz";
        if (!File.Exists(archive))
            return false;

        // Another writer, in this process or another sharing the data root, may be appending to the
        // same archive; serialize the whole read-copy-replace (the in-process fence, then the OS
        // lock) and re-check, since that appender may have changed the state.
        using var appendLease = await JsonlWriteFence.EnterArchiveAppendAsync(archive, ct).ConfigureAwait(false);
        await using var processLease = await ArchiveAppendLock.AcquireAsync(archive, AppendLockTimeout, ct).ConfigureAwait(false);
        if (!File.Exists(archive))
            return false;
        // A crash between gzip publication and source deletion leaves both complete, equal
        // representations. Appending to the plain one would make the pair unequal and block
        // replay, so finish that interrupted cleanup first and extend the archive instead.
        if (File.Exists(plainPath) && !await JsonlArchiveFiles.TryRetireEqualSourceAsync(plainPath, ct).ConfigureAwait(false))
            return false;

        RequireReadableGzip(archive);
        // Retire the archive's checksum before changing its bytes and publish a fresh one
        // after: a crash in between loses coverage rather than reporting false corruption.
        var sidecar = archive + ".sha256";
        await RequireRetainedChecksumAsync(archive, sidecar, ct).ConfigureAwait(false);
        if (File.Exists(sidecar))
            File.Delete(sidecar);
        await AtomicFileWriter.AppendAsync(archive, async stream =>
        {
            await using var gzip = new GZipStream(stream, CompressionLevel.Fastest, leaveOpen: true);
            await writePlain(gzip).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        // The member is committed: from here nothing may report failure, or the caller would
        // retry (or the WAL would replay) and append the same events again. The checksum is
        // published whether or not one existed before: an archive whose compression was
        // interrupted before its sidecar was written must not stay uncovered on every append.
        await RepublishChecksumAsync(archive, sidecar, logger, checksumFault).ConfigureAwait(false);
        return true;
    }

    internal static void RequireReadableGzip(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        var buffer = new byte[64 * 1024];
        while (gzip.Read(buffer, 0, buffer.Length) > 0)
        {
        }
    }

    /// <summary>
    /// Caller holds the archive lock. An archive that lost a complete trailing gzip member still
    /// decompresses, so readability alone cannot prove it holds every committed event; its retained
    /// checksum can. Retiring a mismatched sidecar and republishing one over the shortened archive
    /// would conceal that loss for good, so the append is refused and the evidence left in place.
    /// </summary>
    internal static async Task RequireRetainedChecksumAsync(string archive, string sidecar, CancellationToken ct)
    {
        if (!File.Exists(sidecar))
            return;
        // Sidecars are written in sha256sum format ("{checksum}  {filename}").
        var expected = (await File.ReadAllTextAsync(sidecar, ct).ConfigureAwait(false)).Split(' ', 2)[0].Trim();
        string actual;
        await using (var archiveStream = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            actual = await Sha256Digest.ComputeAsync(archiveStream, ct).ConfigureAwait(false);
        if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                $"Refusing to append to {archive}: it no longer matches its retained checksum and may have lost committed events.");
    }

    /// <summary>
    /// Best effort and uncancellable. On failure the sidecar stays retired, so health checks report
    /// <c>IssueType.MissingChecksum</c> for the archive rather than corruption of committed bytes.
    /// </summary>
    internal static async Task RepublishChecksumAsync(string archive, string sidecar, ILogger? logger, Action? checksumFault)
    {
        try
        {
            checksumFault?.Invoke();
            await using var archiveStream = File.OpenRead(archive);
            var checksum = await Sha256Digest.ComputeAsync(archiveStream, CancellationToken.None).ConfigureAwait(false);
            await AtomicFileWriter.WriteAsync(sidecar, $"{checksum}  {Path.GetFileName(archive)}", CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex,
                "Appended to compressed archive {ArchivePath} but could not republish its checksum; it is left without a checksum sidecar",
                archive);
        }
    }
}
