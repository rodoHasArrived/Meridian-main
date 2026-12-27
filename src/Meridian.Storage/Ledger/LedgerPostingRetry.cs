using Npgsql;

namespace Meridian.Storage.Ledger;

/// <summary>
/// Repeats a posting that PostgreSQL rolled back only because of a concurrent one. Every posting
/// extends one audit chain in a serializable transaction, so two unrelated books posting at the same
/// time conflict on its head and one of them is refused.
/// </summary>
/// <remarks>
/// The operation must open and own its transaction: PostgreSQL has undone all of it when it reports
/// one of these errors, and the next attempt reads every fact again, a committed replay of the same
/// posting included. A transaction that belongs to a caller cannot be repeated here.
/// </remarks>
internal static class LedgerPostingRetry
{
    internal const int MaximumAttempts = 8;

    private const int FirstDelayMilliseconds = 5;
    private const int LongestDelayMilliseconds = 200;

    /// <summary>Runs <paramref name="post"/>; the last conflict reaches the caller unchanged.</summary>
    public static async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> post, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await post(ct).ConfigureAwait(false);
            }
            catch (PostgresException exception) when (IsTransientConflict(exception) && attempt < MaximumAttempts)
            {
                // Random, so that postings refused together do not come back together.
                var longest = Math.Min(LongestDelayMilliseconds, FirstDelayMilliseconds << attempt);
                await Task.Delay(Random.Shared.Next(1, longest + 1), ct).ConfigureAwait(false);
            }
        }
    }

    internal static bool IsTransientConflict(PostgresException exception)
        => exception.SqlState is PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected;
}
