using Meridian.Contracts.Tenancy;
using Npgsql;

namespace Meridian.Storage.Ledger;

public sealed partial class PostgresLedgerJournalStore
{
    private string? RequireWriteTenant()
    {
        var tenant = ResolveCallerTenant()?.Trim();
        if (_tenantScope.IsFailClosed && !TenantReadPredicate.IsResolvedTenant(tenant))
            throw new UnauthorizedAccessException("A tenant-scoped caller is required for ledger mutations.");
        return tenant;
    }

    /// <summary>
    /// The tenant that owns a ledger book, for a background worker bound to that book by the host's
    /// configuration. The book and its fund's ownership record must name the same tenant. Returns
    /// null where the deployment does not enforce tenants.
    /// </summary>
    /// <exception cref="UnauthorizedAccessException">The book has no confirmed owner.</exception>
    public async Task<string?> ResolveOwnerTenantAsync(Guid ledgerBookId, CancellationToken ct = default)
    {
        if (!_tenantScope.IsFailClosed)
            return null;
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            select trim(b.tenant_id) from {Qualified("ledger_books")} b
            join {Qualified("fund_profile_tenancy")} t on t.fund_profile_id = lower(trim(b.fund_profile_id))
            where b.ledger_book_id = @id and lower(trim(b.tenant_id)) = lower(trim(t.tenant_id))
            """;
        command.Parameters.AddWithValue("id", ledgerBookId);
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is string tenant && TenantReadPredicate.IsResolvedTenant(tenant)
            ? tenant
            : throw new UnauthorizedAccessException(
                $"Ledger book '{ledgerBookId:D}' and its fund do not name the same owning tenant, so nothing can be posted to it in the background.");
    }

    private async Task EnsureTenantRowAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        string table, string idColumn, Guid id, bool allowMissing, CancellationToken ct, bool retainLock = true)
    {
        if (!_tenantScope.IsFailClosed)
            return;
        var caller = RequireWriteTenant();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // Keep ownership in the projection. Filtering the row out would let
        // allowMissing treat an existing foreign record as a new identity.
        command.CommandText = $"select tenant_id, {RetainedBookOwnership("ledger_book_id")} from {Qualified(table)} where {idColumn} = @id"
            + (retainLock ? " for share" : "");
        command.Parameters.AddWithValue(TenantReadPredicate.ParameterName, caller!);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (allowMissing)
                return;
            throw new UnauthorizedAccessException("The retained ledger scope is unavailable to this tenant.");
        }
        RequireRetainedOwner(reader, caller!);
    }

    private static void RequireRetainedOwner(NpgsqlDataReader reader, string caller)
    {
        if (reader.IsDBNull(0) || !string.Equals(reader.GetString(0).Trim(), caller, StringComparison.OrdinalIgnoreCase)
            || reader.IsDBNull(1) || !reader.GetBoolean(1))
            throw new UnauthorizedAccessException("The retained ledger scope does not belong to this tenant.");
    }

    // A lookup can match different postings by journal id, command id or
    // aggregate identity. Authorize all periods in one statement snapshot.
    // Filtering a foreign collision out of the result would turn a conflict
    // into an apparent replay. Keep the same period share locks as before.
    private async Task EnsureCollisionPeriodsAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        IReadOnlyList<LedgerJournalEntryRecord> collisions, CancellationToken ct)
    {
        if (!_tenantScope.IsFailClosed || collisions.Count == 0)
            return;

        var caller = RequireWriteTenant();
        var periods = collisions.Select(entry => entry.PeriodId).Distinct().ToArray();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            select p.tenant_id, {RetainedBookOwnership("p.ledger_book_id")}
            from {Qualified("accounting_periods")} p
            where p.period_id = any(@periods)
            order by p.period_id for share of p
            """;
        command.Parameters.AddWithValue(TenantReadPredicate.ParameterName, caller!);
        command.Parameters.AddWithValue("periods", periods);
        var count = 0;
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            RequireRetainedOwner(reader, caller!);
            count++;
        }

        if (count != periods.Length)
            throw new UnauthorizedAccessException("The retained ledger scope is unavailable to this tenant.");
    }

    private async Task EnsureBookWriteAuthorityAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid? bookId, CancellationToken ct)
    {
        if (transaction is not null && bookId is { } retainedBookId)
            await CashDividendEntitlementLock.AcquireAsync(connection, transaction, retainedBookId, false, ct).ConfigureAwait(false);
        if (!_tenantScope.IsFailClosed)
            return;
        var caller = RequireWriteTenant();
        if (bookId is null)
            throw new UnauthorizedAccessException("A retained tenant-owned ledger book is required.");
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            select b.tenant_id, t.tenant_id from {Qualified("ledger_books")} b
            join {Qualified("fund_profile_tenancy")} t on t.fund_profile_id = lower(trim(b.fund_profile_id))
            where b.ledger_book_id = @id for share of b, t
            """;
        command.Parameters.AddWithValue("id", bookId.Value);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false) || reader.IsDBNull(0) || reader.IsDBNull(1) ||
            !string.Equals(reader.GetString(0).Trim(), caller, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(reader.GetString(1).Trim(), caller, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("The ledger book and retained fund authority must belong to the caller's tenant.");
    }

    private async Task EnsureFundWriteAuthorityAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string fundProfileId, CancellationToken ct)
    {
        if (!_tenantScope.IsFailClosed)
            return;
        var caller = RequireWriteTenant();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"select tenant_id from {Qualified("fund_profile_tenancy")} where fund_profile_id = lower(trim(@fund)) for share";
        command.Parameters.AddWithValue("fund", fundProfileId);
        var owner = await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        if (string.IsNullOrWhiteSpace(owner) || !string.Equals(owner.Trim(), caller, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("The requested fund does not belong to the caller's tenant.");
    }

    private async Task EnsureBookReferenceAuthorityAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string table, string idColumn, Guid id, Guid? expectedBookId, bool allowMissing, CancellationToken ct)
    {
        if (!_tenantScope.IsFailClosed)
            return;
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"select ledger_book_id from {Qualified(table)} where {idColumn} = @id for share";
        command.Parameters.AddWithValue("id", id);
        if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is not Guid bookId)
        {
            if (allowMissing)
                return;
            throw new UnauthorizedAccessException("The retained ledger reference is unavailable to this tenant.");
        }
        if (expectedBookId.HasValue && expectedBookId != bookId)
            throw new UnauthorizedAccessException("The retained ledger reference must belong to the requested book.");
        await EnsureBookWriteAuthorityAsync(connection, transaction, bookId, ct).ConfigureAwait(false);
    }
}
