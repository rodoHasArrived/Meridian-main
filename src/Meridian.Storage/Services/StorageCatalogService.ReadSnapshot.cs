namespace Meridian.Storage.Services;

public sealed partial class StorageCatalogService
{
    private static FileStream OpenCatalogRead(string path) => new(path, FileMode.Open, FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static void EnsureReadSnapshotUnchanged(string path, long length, DateTime modified)
    {
        var current = new FileInfo(path);
        if (!current.Exists || current.Length != length || current.LastWriteTimeUtc != modified)
            throw new IOException($"Catalog input changed while scanning '{path}'; the previous catalog was retained.");
    }
}
