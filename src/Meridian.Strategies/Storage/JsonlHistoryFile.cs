namespace Meridian.Strategies.Storage;

/// <summary>
/// How the append-only strategy review and deployment-draft histories are opened for reading.
/// </summary>
internal static class JsonlHistoryFile
{
    /// <summary>
    /// Opens the history, or returns null when it does not exist. Only a missing file or directory
    /// is an empty store. A history that exists and cannot be opened might hold a record another
    /// decision depends on, so that failure is thrown to the caller and never read as "no records".
    /// </summary>
    internal static FileStream? OpenOrNull(string historyPath)
    {
        try
        {
            return new FileStream(
                historyPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, FileOptions.Asynchronous);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Whether the history does not exist. An unreadable history throws.</summary>
    internal static bool IsAbsent(string historyPath)
    {
        using var stream = OpenOrNull(historyPath);
        return stream is null;
    }
}
