using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Meridian.Storage.Archival;

public static partial class AtomicFileWriter
{
    /// <summary>
    /// Writes sensitive text with restricted access from the first byte, including the temporary file.
    /// Uses owner read/write on Unix. On Windows, retains a protected destination DACL or grants
    /// only the current user access. Failure to establish the access rules aborts publication.
    /// </summary>
    public static Task WriteRestrictedTextAsync(string destinationPath, string content, CancellationToken ct = default)
        => OperatingSystem.IsWindows()
            ? WriteRestrictedWindowsAsync(destinationPath, content, ct)
            : WriteAsync(destinationPath, content, UnixFileMode.UserRead | UnixFileMode.UserWrite, ct);

    [SupportedOSPlatform("windows")]
    private static async Task WriteRestrictedWindowsAsync(string destinationPath, string content, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var directory = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var security = RestrictedAccessRules(destinationPath);
        var tempPath = GetTempPath(destinationPath);
        var created = false;
        try
        {
            await using (var file = new FileInfo(tempPath).Create(FileMode.CreateNew, FileSystemRights.Write,
                FileShare.None, 65536, FileOptions.Asynchronous, security))
            {
                created = true;
                await file.WriteAsync(Utf8NoBom.GetBytes(content), ct).ConfigureAwait(false);
                file.Flush(flushToDisk: true);
            }

            // Persist the original protection flags too, as in ReplaceWindowsAsync.
            ApplyWindowsAccessRules(tempPath, security);
            ct.ThrowIfCancellationRequested();
            await MoveIntoPlaceAsync(tempPath, destinationPath).ConfigureAwait(false);
            await SyncCommittedDirectoryAsync(directory!).ConfigureAwait(false);
        }
        catch
        {
            if (created)
                TryDeleteFile(tempPath);
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    private static FileSecurity RestrictedAccessRules(string path)
    {
        if (File.Exists(path))
        {
            var existing = new FileInfo(path).GetAccessControl(AccessControlSections.Access);
            if (existing.AreAccessRulesProtected)
                return existing;
        }

        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new UnauthorizedAccessException("Cannot identify the current Windows user.");
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
        return security;
    }
}
