using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Meridian.Contracts.AssetOperations;
using Npgsql;
using Meridian.Contracts.Integrity;

namespace Meridian.Storage.AssetOperations;

public sealed partial class PostgresAssetOperationsProjectionStore
{
    private async Task AcquireSecurityBookEntitlementLocksAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid securityId, IEnumerable<BookPositionDto> incoming, CancellationToken ct)
    {
        var books = incoming.Select(position => position.BookContext.LedgerBookId).ToHashSet();
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = $"select distinct ledger_book_id from {Qualified("book_position_projections")} where security_id=@security";
            command.Parameters.AddWithValue("security", securityId);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                books.Add(reader.GetGuid(0));
        }
        foreach (var bookId in books.Order())
            await Meridian.Storage.Ledger.CashDividendEntitlementLock.AcquireAsync(connection, transaction, bookId, false, ct).ConfigureAwait(false);
    }

    private async Task AcquirePositionScopeLockAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        BookPositionDto position,
        CancellationToken ct)
    {
        await Meridian.Storage.Ledger.CashDividendEntitlementLock.AcquireAsync(connection, transaction,
            position.BookContext.LedgerBookId, false, ct).ConfigureAwait(false);
        if (!InstrumentPositionProjectionRules.ParticipatesInActiveOverlap(position.Status))
        {
            return;
        }

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "select pg_advisory_xact_lock(@lock_key);";
        command.Parameters.AddWithValue("lock_key", ComputeScopeLockKey(position));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task AcquireProjectionRunLockAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid projectionRunId,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "select pg_advisory_xact_lock(@lock_key);";
        command.Parameters.AddWithValue("lock_key", ComputeProjectionRunLockKey(projectionRunId));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task ValidateProjectionLineageAppendAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        ProjectionLineageDto lineage,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"""
            select (payload -> 'projectionLineage')::text
            from {Qualified("book_position_projections")}
            where projection_run_id = @projection_run_id
            union all
            select (payload -> 'projectionLineage')::text
            from {Qualified("position_economic_state_projections")}
            where projection_run_id = @projection_run_id
            union all
            select payload::text
            from {Qualified("position_projection_lineages")}
            where projection_run_id = @projection_run_id;
            """;
        command.Parameters.AddWithValue("projection_run_id", lineage.ProjectionRunId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (reader.IsDBNull(0))
            {
                continue;
            }

            var persisted = JsonSerializer.Deserialize<ProjectionLineageDto>(reader.GetString(0), JsonOptions);
            if (persisted is not null && !PayloadEquals(persisted, lineage))
            {
                throw new InvalidOperationException(
                    $"Projection run '{lineage.ProjectionRunId:D}' cannot be reused with conflicting lineage.");
            }
        }
    }

    private static long ComputeScopeLockKey(BookPositionDto position)
    {
        var scope = string.Join(
            '|',
            position.SecurityId.ToString("D"),
            position.RoleId.ToString("D"),
            position.BookContext.LedgerBookId.ToString("D"),
            position.BookContext.FundProfileId.Trim().ToUpperInvariant(),
            position.BookContext.FundStructureNodeKind,
            position.PositionSide.Trim().ToUpperInvariant());
        var hash = Sha256Digest.ComputeBytesUtf8($"position-scope|{scope}");
        return BinaryPrimitives.ReadInt64LittleEndian(hash);
    }

    private static long ComputeProjectionRunLockKey(Guid projectionRunId)
    {
        var hash = Sha256Digest.ComputeBytesUtf8($"projection-run|{projectionRunId:D}");
        return BinaryPrimitives.ReadInt64LittleEndian(hash);
    }
}
