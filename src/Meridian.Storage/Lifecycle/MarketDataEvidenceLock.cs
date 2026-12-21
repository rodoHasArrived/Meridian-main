using Meridian.Core.IO;
using Meridian.Storage.Archival;

namespace Meridian.Storage.Lifecycle;

/// <summary>
/// Coordinates reference publishers with the last disposal check on one data root.
/// Writers advance the generation before updating their own stores and retain the lease
/// through publication. Readers never take a store gate while holding the final lease.
/// </summary>
public static class MarketDataEvidenceLock
{
    /// <summary>
    /// Take before publishing a hold, research selection or strategy observation. Even an
    /// interrupted write invalidates an in-progress decision. Crashes release the OS handle.
    /// </summary>
    public static async Task<FileStream> AcquireAsync(string storageRoot, CancellationToken ct)
    {
        var file = await EnterAsync(storageRoot, ct).ConfigureAwait(false);
        try
        {
            file.Write(Guid.NewGuid().ToByteArray());
            file.SetLength(16);
            file.Flush(flushToDisk: true);
            return file;
        }
        catch
        {
            await file.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private const string ReadersFile = ".market-data-readers.lock";

    /// <summary>
    /// Pin host market data from the start of a research read until the host has retained its
    /// dependency. The supplied root must be the host's configured root. Never use request paths.
    /// Starting under the publication lock invalidates a disposal check already in progress.
    /// Other readers may join, and a crash releases the lease automatically.
    /// </summary>
    public static async Task<FileStream> AcquireReadLeaseAsync(string storageRoot, CancellationToken ct)
    {
        using var publication = await AcquireAsync(storageRoot, ct).ConfigureAwait(false);
        var path = new RootedPathGuard(storageRoot).ResolvePath(ReadersFile);
        return await ArchiveAppendLock.AcquireLockFileAsync(
            path, FileShare.ReadWrite, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
    }

    // A preview must never create a file. Failure to verify an existing lock is conservative.
    internal static bool HasActiveReaders(string storageRoot)
    {
        try
        {
            var path = new RootedPathGuard(storageRoot).ResolvePath(ReadersFile);
            using var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return false;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return true;
        }
    }

    internal static Task<FileStream> EnterAsync(string storageRoot, CancellationToken ct)
    {
        var guard = new RootedPathGuard(storageRoot);
        return ExclusiveFileLock.AcquireAsync(guard.ResolvePath(".market-data-evidence.lock"),
            TimeSpan.FromSeconds(15), ct);
    }

    internal static Guid Revision(FileStream lease)
    {
        if (lease.Length == 0)
            return Guid.Empty;
        if (lease.Length != 16)
            throw new InvalidDataException("The market-data evidence revision is incomplete.");
        Span<byte> bytes = stackalloc byte[16];
        lease.Position = 0;
        lease.ReadExactly(bytes);
        return new Guid(bytes);
    }
}
