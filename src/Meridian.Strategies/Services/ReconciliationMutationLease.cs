namespace Meridian.Strategies.Services;

/// <summary>
/// The cross-process mutation lease of the file-backed reconciliation stores: an exclusive handle
/// on a lock file, held until disposed.
/// </summary>
internal static class ReconciliationMutationLease
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(25);

    /// <summary>
    /// Waits until no other writer holds <paramref name="lockPath"/>, retrying every 25 ms. There
    /// is no time limit; only cancellation ends the wait. The lock file is created when missing
    /// and is never deleted. This is not the promotion store's authority lock, which times out.
    /// </summary>
    internal static async Task<FileStream> AcquireAsync(string lockPath, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(
                    lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.Asynchronous);
            }
            catch (IOException)
            {
                await Task.Delay(RetryDelay, ct).ConfigureAwait(false);
            }
        }
    }
}
