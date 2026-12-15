using Meridian.Ledger;
using Npgsql;

namespace Meridian.Storage.Ledger;

public sealed partial class PostgresLedgerJournalStore : ILedgerEntityPostingHoldStore
{
    /// <summary>
    /// Holds the entity's posting lock exclusively on a dedicated session until the returned hold is
    /// disposed. It waits for journal appends already in flight for the entity to commit or roll back;
    /// appends that start while it is held or queued are refused instead of waiting, so a hold never
    /// waits on a transaction that is itself waiting on the holder's close.
    /// </summary>
    public async Task<IAsyncDisposable> HoldEntityPostingsAsync(
        string? fundProfileId,
        Guid? fundStructureNodeId,
        CancellationToken ct = default)
    {
        var key = EntityPostingLockKey(fundProfileId, fundStructureNodeId);
        if (string.IsNullOrWhiteSpace(_options.ConnectionString))
            throw new InvalidOperationException("LedgerJournalStoreOptions.ConnectionString is not configured.");

        // The hold lives on its own unpooled physical session: it must not take a slot the close's own
        // reads and save need from the journal pool, and closing that session always releases the lock.
        var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(_options.ConnectionString)
        {
            Pooling = false,
            Multiplexing = false
        }.ConnectionString);
        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            await using var command = new NpgsqlCommand("select pg_advisory_lock(hashtextextended(@key, 0))", connection);
            command.Parameters.AddWithValue("key", key);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return new EntityPostingHold(connection, key);
    }

    /// <summary>
    /// Takes the entity's posting lock in shared mode for the append transaction, refusing the append
    /// when a period close of the same entity holds or is waiting for it.
    /// </summary>
    private static async Task EnterEntityPostingAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        LedgerBookRecord book,
        CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "select pg_try_advisory_xact_lock_shared(hashtextextended(@key, 0))", connection, transaction);
        command.Parameters.AddWithValue("key", EntityPostingLockKey(book.FundProfileId, book.FundStructureNodeId));
        if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is not true)
        {
            throw new LedgerValidationException(
                $"{LedgerEntityPostingHold.CloseInProgressCode}: a period close is checking the postings of ledger book " +
                $"'{book.DisplayName}''s entity. Retry the posting once the close completes.");
        }
    }

    private static string EntityPostingLockKey(string? fundProfileId, Guid? fundStructureNodeId)
        => $"ledger-entity-posting:{fundProfileId?.Trim()}:{fundStructureNodeId?.ToString("D") ?? string.Empty}";

    private sealed class EntityPostingHold(NpgsqlConnection connection, string key) : IAsyncDisposable
    {
        private int _disposed;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            try
            {
                await using var command = new NpgsqlCommand("select pg_advisory_unlock(hashtextextended(@key, 0))", connection);
                command.Parameters.AddWithValue("key", key);
                await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is NpgsqlException or InvalidOperationException)
            {
                // Closing the unpooled session below releases the lock regardless.
            }
            finally
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
