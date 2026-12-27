using System.Runtime.InteropServices;
using Meridian.Core.Logging;
using Serilog;

namespace Meridian.Core.IO;

/// <summary>Publishes finished files at paths where the first writer must win.</summary>
public static class ExclusiveFilePublisher
{
    private const int FileExistsErrno = 17; // EEXIST, the same on Linux and macOS.

    private static readonly Lock UnlinkablePublication = new();

    /// <summary>Test seam: a non-null errno makes the hard link fail as an unsupported filesystem would.</summary>
    internal static readonly AsyncLocal<int?> LinkFaultInjector = new();

    private static ILogger Log => LoggingSetup.ForContext(typeof(ExclusiveFilePublisher));

    /// <summary>
    /// Moves a finished file to a path that must not exist yet. Of several writers racing for the same
    /// path, in this process or another, exactly one succeeds; the others get an
    /// <see cref="IOException"/> and the first file is left untouched.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Use this instead of <c>File.Move(source, destination, overwrite: false)</c> when the first writer
    /// must win. On Linux and macOS that call checks for the destination and then renames, and a rename
    /// replaces whatever appeared in between, so two writers can both be told they succeeded. A hard
    /// link is created only if the name is free, in one step. Windows already refuses in one step.
    /// </para>
    /// <para>
    /// The caller flushes the file first and syncs the directory afterwards, as for a move.
    /// </para>
    /// </remarks>
    /// <exception cref="IOException">The destination already exists, or the file could not be published.</exception>
    public static void PublishNew(string sourcePath, string destinationPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        if (OperatingSystem.IsWindows())
        {
            File.Move(sourcePath, destinationPath, overwrite: false);
            return;
        }

        var errno = LinkFaultInjector.Value
            ?? (link(Path.GetFullPath(sourcePath), Path.GetFullPath(destinationPath)) == 0 ? 0 : Marshal.GetLastPInvokeError());
        if (errno == 0)
        {
            RemoveSourceName(sourcePath);
            return;
        }

        if (errno == FileExistsErrno)
        {
            throw new IOException("The destination already exists and was not replaced.");
        }

        // No hard links here (FAT, some network and FUSE mounts), or a different volume, or a real
        // failure that the move below reports in its usual form. Writers in this process still take
        // turns; another process could collide, so say that the stronger guarantee was unavailable.
        lock (UnlinkablePublication)
        {
            File.Move(sourcePath, destinationPath, overwrite: false);
        }

        Log.Warning(
            "Published a new file without a hard link (errno {Errno}); another process writing the same file at the same moment might not be refused",
            errno);
    }

    // The file is already published. A leftover second name must not turn that into a failure.
    private static void RemoveSourceName(string sourcePath)
    {
        try
        {
            File.Delete(sourcePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // No path: storage paths can carry account identities.
            Log.Warning("Published a new file but could not remove its earlier name ({FailureType})", ex.GetType().Name);
        }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int link(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string existingPath,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string newPath);
}
