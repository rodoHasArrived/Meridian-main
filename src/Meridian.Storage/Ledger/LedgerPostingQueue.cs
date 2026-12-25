using System.Data;
using Npgsql;

namespace Meridian.Storage.Ledger;

/// <summary>
/// Lines up postings before their Serializable transaction starts. The audit head admits one of them
/// at a time in any case, but a posting that waits there has already fixed its snapshot, so it is
/// refused whenever the one ahead commits. Waiting here instead lets it start from current facts.
/// </summary>
/// <remarks>
/// The lock only improves the odds; correctness rests on the transaction and
/// <see cref="LedgerPostingRetry"/>. The wait is bounded because a caller may hold rows on another
/// connection that the posting ahead needs: PostgreSQL cannot see that cycle. After the wait the
/// posting goes ahead without a place.
/// </remarks>
internal static class LedgerPostingQueue
{
    internal static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Waits for this schema's turn on an open connection that has no transaction yet. Dispose the
    /// result after the posting transaction and before the connection.
    /// </summary>
    public static async Task<IAsyncDisposable> EnterAsync(
        NpgsqlConnection connection, string schemaName, TimeSpan longestWait, CancellationToken ct)
    {
        var place = new Place(connection, $"{schemaName}:ledger-posting-queue");
        try
        {
            // A session lock outlives this transaction, which only confines the timeout.
            await using var transaction = await connection
                .BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "select set_config('lock_timeout', @timeout, true)";
            command.Parameters.AddWithValue("timeout", $"{(long)longestWait.TotalMilliseconds}ms");
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            command.CommandText = "select pg_advisory_lock(hashtextextended(@key, 0))";
            command.Parameters.Clear();
            command.Parameters.AddWithValue("key", place.Key);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return place;
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            return NoPlace.Instance;
        }
        catch
        {
            // Cancellation can race the grant; do not return a held lock to the pool.
            await place.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private sealed class Place(NpgsqlConnection connection, string key) : IAsyncDisposable
    {
        private int _disposed;

        public string Key => key;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0 || connection.State != ConnectionState.Open)
                return;

            try
            {
                await using var command = connection.CreateCommand();
                command.CommandTimeout = 5;
                command.CommandText = "select pg_advisory_unlock(hashtextextended(@key, 0))";
                command.Parameters.AddWithValue("key", key);
                await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is NpgsqlException or InvalidOperationException or TimeoutException)
            {
                // The posting may already be committed, so do not report it as failed. Closing the
                // physical connection releases the lock.
                NpgsqlConnection.ClearPool(connection);
                await connection.CloseAsync().ConfigureAwait(false);
            }
        }
    }

    private sealed class NoPlace : IAsyncDisposable
    {
        public static readonly NoPlace Instance = new();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
