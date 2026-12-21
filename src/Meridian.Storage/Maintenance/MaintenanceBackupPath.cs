using Meridian.Core.IO;

namespace Meridian.Storage.Maintenance;

internal static class MaintenanceBackupPath
{
    // Retain the adjacent, create-only recovery copy when the caller omits BackupPath.
    public static string? Resolve(string dataRoot, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        try
        {
            var root = new RootedPathGuard(dataRoot).ResolvePath("backups");
            var guard = new RootedPathGuard(root);
            if (path.Split('/', '\\').Contains(".."))
                throw new ArgumentException("Parent segments are prohibited.");

            var relative = Path.IsPathFullyQualified(path) ? Path.GetRelativePath(root, path) : path;
            return relative == "." ? root : guard.ResolvePath(relative.Split('/', '\\'));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            throw new ArgumentException("BackupPath must be within the configured data root's backups directory and contain no links.", nameof(path), ex);
        }
    }
}
