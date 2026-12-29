namespace Meridian.Storage.Archival;

/// <summary>
/// Exclusive use of one plain JSONL file for a single append, against every other appender in this
/// process or another. Appenders keep their own file position, so two of them writing at once would
/// overwrite each other. Held for one write, not while a stream stays open.
/// </summary>
internal sealed class JsonlSourceAppendLease : IAsyncDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);
    private readonly IDisposable _process;
    private readonly FileStream _machine;

    private JsonlSourceAppendLease(IDisposable process, FileStream machine) => (_process, _machine) = (process, machine);

    public static async ValueTask<JsonlSourceAppendLease> EnterAsync(string path, CancellationToken ct)
    {
        // The in-process gate queues; only a second process ever has to poll for the lock file.
        var process = await JsonlWriteFence.EnterArchiveAppendAsync(path, ct).ConfigureAwait(false);
        try
        {
            return new JsonlSourceAppendLease(process, await ArchiveAppendLock.AcquireAsync(path, Timeout, ct).ConfigureAwait(false));
        }
        catch
        {
            process.Dispose();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _machine.DisposeAsync().ConfigureAwait(false);
        _process.Dispose();
    }
}
