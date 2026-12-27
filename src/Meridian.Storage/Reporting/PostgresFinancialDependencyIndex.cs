using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Reporting;
using Npgsql;
using NpgsqlTypes;

namespace Meridian.Storage.Reporting;

/// <summary>A bounded page read and a single atomic upsert per newly observed retained population.</summary>
public sealed class PostgresFinancialDependencyIndex : IFinancialDependencyIndex
{
    private readonly ReportingArtifactStoreOptions _options;
    private readonly string _table;

    public PostgresFinancialDependencyIndex(ReportingArtifactStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        PostgresIdentifier.Require(options.Schema, nameof(options.Schema));
        _options = options;
        _table = $"\"{options.Schema}\".\"reporting_financial_dependencies\"";
    }

    public async ValueTask<IReadOnlyDictionary<FinancialDependencyKey, FinancialDependencyMembership>> ReadAsync(
        IReadOnlyList<FinancialDependencyKey> keys, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var result = new Dictionary<FinancialDependencyKey, FinancialDependencyMembership>();
        if (keys.Count == 0)
            return result;
        var scope = keys[0];
        if (keys.Count > IReportingGovernanceTransaction.MaximumRunReadBatchSize || keys.Any(key =>
            key.TenantId != scope.TenantId || key.CompanyId != scope.CompanyId))
            throw new ArgumentException("Dependency reads require a bounded page from one tenant and company.");
        var identities = keys.Distinct().ToDictionary(Digest);
        await using var connection = new NpgsqlConnection(_options.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await ReportingFinancialScope.BindAsync(connection, transaction, _options.Schema, scope.TenantId, scope.CompanyId, null, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            select membership_key, membership_payload, membership_hash, link_count
              from {_table}
             where tenant_id = @tenant and company_id = @company and membership_key = any (@keys)
            """;
        command.Parameters.AddWithValue("tenant", scope.TenantId);
        command.Parameters.AddWithValue("company", scope.CompanyId);
        command.Parameters.AddWithValue("keys", NpgsqlDbType.Array | NpgsqlDbType.Text, identities.Keys.ToArray());
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var key = identities[reader.GetString(0)];
            var bytes = reader.GetFieldValue<byte[]>(1);
            if (!Sha256Digest.FixedEquals(reader.GetString(2), Sha256Digest.Compute(bytes)))
                continue;
            try
            {
                var membership = JsonSerializer.Deserialize(bytes, FinancialDependencyJsonContext.Default.FinancialDependencyMembership);
                if (membership is null || membership.Key != key || membership.Gaps.IsDefault || membership.Links.IsDefault
                    || membership.Links.Length != reader.GetInt32(3)
                    || membership.Links.Any(link => link?.From is null || link.To is null || string.IsNullOrWhiteSpace(link.Relationship)))
                    continue;
                result.Add(key, membership);
            }
            catch (JsonException)
            {
                // A corrupt derived row is a miss. The read model will recover from the immutable report.
            }
        }
        await reader.CloseAsync().ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return result;
    }

    public async ValueTask StoreAsync(FinancialDependencyMembership membership, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(membership);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(membership, FinancialDependencyJsonContext.Default.FinancialDependencyMembership);
        await using var connection = new NpgsqlConnection(_options.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await ReportingFinancialScope.BindAsync(connection, transaction, _options.Schema, membership.Key.TenantId, membership.Key.CompanyId, null, ct)
            .ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            insert into {_table} as existing
                   (tenant_id, company_id, membership_key, membership_payload, membership_hash, link_count)
            values (@tenant, @company, @key, @payload, @hash, @count)
            on conflict (tenant_id, company_id, membership_key) do update
               set membership_payload = excluded.membership_payload, membership_hash = excluded.membership_hash,
                   link_count = excluded.link_count
             where existing.membership_hash <> excluded.membership_hash
                or existing.membership_payload <> excluded.membership_payload or existing.link_count <> excluded.link_count
            """;
        command.Parameters.AddWithValue("tenant", membership.Key.TenantId);
        command.Parameters.AddWithValue("company", membership.Key.CompanyId);
        command.Parameters.AddWithValue("key", Digest(membership.Key));
        command.Parameters.AddWithValue("payload", NpgsqlDbType.Bytea, bytes);
        command.Parameters.AddWithValue("hash", Sha256Digest.Compute(bytes));
        command.Parameters.AddWithValue("count", membership.Links.Length);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    private static string Digest(FinancialDependencyKey key) => Sha256Digest.Compute(
        JsonSerializer.SerializeToUtf8Bytes(key, FinancialDependencyJsonContext.Default.FinancialDependencyKey));
}
