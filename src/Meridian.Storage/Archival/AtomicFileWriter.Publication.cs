using System.Runtime.InteropServices;

namespace Meridian.Storage.Archival;

public static partial class AtomicFileWriter
{
    /// <summary>
    /// Publishes a complete, already durable file under a name that must not exist yet. Exactly
    /// one of any number of concurrent publishers to the same destination succeeds; every other
    /// publisher gets an <see cref="IOException"/> and the published bytes are left untouched.
    /// The source name is removed after a successful publication.
    /// </summary>
    /// <remarks>
    /// <see cref="File.Move(string, string, bool)"/> with <c>overwrite: false</c> is not
    /// sufficient on Unix: it checks for the destination and then calls rename(2), which
    /// replaces, so two racing publishers can both succeed and the later one silently replaces
    /// the earlier file. link(2) instead fails with EEXIST atomically. Windows MoveFileEx without
    /// MOVEFILE_REPLACE_EXISTING already refuses an existing destination atomically.
    /// </remarks>
    public static void PublishNew(string sourcePath, string destinationPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourcePath);
        ArgumentException.ThrowIfNullOrEmpty(destinationPath);
        if (OperatingSystem.IsWindows())
        {
            File.Move(sourcePath, destinationPath, overwrite: false);
            return;
        }

        if (PublicationInterop.link(sourcePath, destinationPath) != 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            if (errno == PublicationInterop.EEXIST)
                throw new IOException("The destination file already exists.");
            if (!PublicationInterop.IsHardLinkUnsupported(errno))
                throw new IOException($"Publishing the file failed (errno {errno}).");

            // A file system without hard links (for example some network or FAT mounts) keeps
            // the platform's check-then-rename behaviour; no atomic no-replace primitive exists there.
            File.Move(sourcePath, destinationPath, overwrite: false);
            return;
        }

        File.Delete(sourcePath);
    }

    private static partial class PublicationInterop
    {
        // Same values on Linux and macOS.
        internal const int EPERM = 1;
        internal const int EEXIST = 17;
        internal const int EXDEV = 18;
        internal const int EMLINK = 31;

        // Linux ENOTSUP/EOPNOTSUPP is 95; macOS ENOTSUP is 45 and EOPNOTSUPP 102.
        internal static bool IsHardLinkUnsupported(int errno)
            => errno is EPERM or EXDEV or EMLINK or 95 or 45 or 102;

        [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
        internal static partial int link(string oldPath, string newPath);
    }
}
