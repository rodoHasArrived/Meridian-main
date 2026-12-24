namespace Meridian.Storage.Interfaces;

/// <summary>
/// A sink that can tell, while a write-ahead log is replayed after a crash, which events its files
/// already hold, and skip them.
/// </summary>
/// <remarks>
/// An owner that syncs this sink less often than it acknowledges its log can lose power or be
/// killed after some of a window's events reached the files. Replaying the window would store them
/// twice. Between <see cref="BeginReplay"/> and <see cref="EndReplay"/> the sink compares the events
/// it was given since the last flush with the end of each destination file. The owner must therefore
/// flush only after passing every event of the interrupted window.
/// </remarks>
public interface IReplaySuppressingSink : IStorageSink
{
    /// <summary>Whether the sink, as configured, can recognise events it already stored.</summary>
    bool CanSuppressStoredReplay { get; }

    /// <summary>Starts a replay. No live event may be appended until <see cref="EndReplay"/>.</summary>
    void BeginReplay();

    /// <summary>
    /// Ends the replay. When it did not complete, replayed events still buffered are discarded: the
    /// log keeps them, and a retried replay would otherwise buffer them a second time.
    /// </summary>
    void EndReplay(bool completed);
}
