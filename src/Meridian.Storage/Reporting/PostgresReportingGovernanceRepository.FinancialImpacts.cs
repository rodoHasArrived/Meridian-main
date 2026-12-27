using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Reporting;
using Npgsql;
using NpgsqlTypes;

namespace Meridian.Storage.Reporting;

public sealed partial class PostgresReportingGovernanceRepository
{
    private sealed partial class PostgresReportingGovernanceTransaction : IFinancialRestatementTransaction
    {
        public async ValueTask<IReadOnlyList<FinancialImpactRevisionDto>> ReadImpactsAsync(
            string tenantId, string seriesId, CancellationToken ct = default)
        {
            await ReportingFinancialScope.BindAsync(_connection, _transaction, _schema, tenantId, null, seriesId, ct).ConfigureAwait(false);
            await using var command = CreateCommand();
            command.CommandText = $"""
                select run_id, impact_id, version, previous_hash, revision_hash, payload
                  from {_impactTable}
                 where tenant_id = @tenant and series_id = @series
                 order by impact_id, version
                """;
            command.Parameters.AddWithValue("tenant", tenantId);
            command.Parameters.AddWithValue("series", seriesId);
            var history = new List<FinancialImpactRevisionDto>();
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                FinancialImpactRevisionDto? item;
                try
                {
                    item = JsonSerializer.Deserialize(reader.GetFieldValue<byte[]>(5),
                        FinancialRestatementJsonContext.Default.FinancialImpactRevisionDto);
                }
                catch (JsonException)
                {
                    throw new ReportingGovernanceException("A retained impact revision is invalid.");
                }
                var prior = history.Count > 0 && history[^1].ImpactId == reader.GetString(1) ? history[^1] : null;
                if (item?.Scope?.TenantId != tenantId || item.SeriesId != seriesId
                    || item.Publication?.RunId != reader.GetString(0) || item.ImpactId != reader.GetString(1)
                    || item.Version != reader.GetInt64(2) || item.Version != (prior?.Version ?? 0) + 1
                    || item.PreviousHash != (reader.IsDBNull(3) ? null : reader.GetString(3))
                    || item.PreviousHash != prior?.RevisionHash || item.RevisionHash != reader.GetString(4)
                    || !Sha256Digest.FixedEquals(item.RevisionHash, item.ComputeHash()))
                    throw new ReportingGovernanceException("The retained impact history failed integrity checks.");
                history.Add(item);
            }
            return history;
        }

        public async ValueTask AppendImpactAsync(FinancialImpactRevisionDto revision, CancellationToken ct = default)
        {
            if (!Sha256Digest.FixedEquals(revision.ComputeHash(), revision.RevisionHash))
                throw new ReportingGovernanceException("An impact revision must retain its canonical hash.");
            await ReportingFinancialScope.BindAsync(_connection, _transaction, _schema, revision.Scope.TenantId, null, revision.SeriesId, ct)
                .ConfigureAwait(false);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(revision, FinancialRestatementJsonContext.Default.FinancialImpactRevisionDto);
            await using var command = CreateCommand();
            command.CommandText = $"""
                insert into {_impactTable}
                  (tenant_id, series_id, run_id, impact_id, version, previous_hash, revision_hash, payload)
                values (@tenant, @series, @run, @id, @version, @previous, @hash, @bytes)
                """;
            command.Parameters.AddWithValue("tenant", revision.Scope.TenantId);
            command.Parameters.AddWithValue("series", revision.SeriesId);
            command.Parameters.AddWithValue("run", revision.Publication.RunId);
            command.Parameters.AddWithValue("id", revision.ImpactId);
            command.Parameters.AddWithValue("version", revision.Version);
            command.Parameters.AddWithValue("previous", NpgsqlDbType.Text, (object?)revision.PreviousHash ?? DBNull.Value);
            command.Parameters.AddWithValue("hash", revision.RevisionHash);
            command.Parameters.AddWithValue("bytes", NpgsqlDbType.Bytea, bytes);
            try
            {
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                throw new ReportingGovernanceConcurrencyException("Another reviewer updated the impact. Reload its history and retry.");
            }
        }
    }
}
