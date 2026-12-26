using Meridian.Contracts.Integrity;
using Meridian.Storage.Migrations;
using Npgsql;

namespace Meridian.Storage.Reconciliation;

/// <summary>
/// Shared PostgreSQL reconciliation authority. The first write races on the primary key,
/// later writes on the head revision. No financial lock spans network or provider calls.
/// </summary>
public sealed class PostgresFinancialImportStore : IFinancialImportStore
{
    private readonly string _connectionString;
    private readonly string _schema;
    private readonly PostgresMigrationRunner _migrations;
    private readonly SemaphoreSlim _migrationGate = new(1, 1);
    private volatile bool _migrated;

    public PostgresFinancialImportStore(string connectionString, string schema)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        PostgresIdentifier.Require(schema, nameof(schema));
        if (schema.Length > 63 || schema != schema.ToLowerInvariant())
            throw new ArgumentException("Use a lowercase reconciliation schema name up to 63 characters.", nameof(schema));
        _connectionString = connectionString;
        _schema = schema;
        _migrations = new PostgresMigrationRunner(new PostgresMigrationRunnerOptions
        {
            ConnectionString = connectionString,
            Schema = schema,
            ScriptsSubdirectory = Path.Combine("Reconciliation", "Migrations"),
            DisplayName = "Reconciliation casework",
            LockScopeName = "reconciliation_casework",
            ConnectionStringSettingName = "MERIDIAN_RECONCILIATION_CONNECTION_STRING",
            LedgerTableName = "reconciliation_casework_schema_migrations"
        });
    }

    public async Task<FinancialImportHead?> ReadAsync(string key, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT revision, digest, payload FROM {_schema}.financial_import_heads WHERE account_key = @key";
        cmd.Parameters.AddWithValue("key", FinancialImportHead.Identifier(key));
        await using var rows = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await rows.ReadAsync(ct).ConfigureAwait(false)
            ? new(rows.GetInt64(0), FinancialImportHead.Verify(rows.GetString(1), rows.GetFieldValue<byte[]>(2)))
            : null;
    }

    public async Task<bool> PublishAsync(string key, long expected, byte[] journal, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = expected == 0
            ? $"INSERT INTO {_schema}.financial_import_heads(account_key,revision,digest,payload) VALUES (@key,1,@digest,@payload) ON CONFLICT DO NOTHING"
            : $"UPDATE {_schema}.financial_import_heads SET revision = revision + 1, digest = @digest, payload = @payload WHERE account_key = @key AND revision = @expected";
        cmd.Parameters.AddWithValue("key", FinancialImportHead.Identifier(key));
        cmd.Parameters.AddWithValue("digest", Sha256Digest.Compute(journal));
        cmd.Parameters.AddWithValue("payload", journal);
        if (expected != 0)
            cmd.Parameters.AddWithValue("expected", expected);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    public async Task<string> RetainAsync(string key, byte[] bytes, CancellationToken ct)
    {
        var digest = Sha256Digest.Compute(bytes);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"INSERT INTO {_schema}.financial_import_evidence(account_key,digest,payload) VALUES (@key,@digest,@payload) ON CONFLICT DO NOTHING";
        cmd.Parameters.AddWithValue("key", FinancialImportHead.Identifier(key));
        cmd.Parameters.AddWithValue("digest", digest);
        cmd.Parameters.AddWithValue("payload", bytes);
        if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 0)
        {
            await connection.CloseAsync().ConfigureAwait(false);
            await EvidenceAsync(key, digest, ct).ConfigureAwait(false);
        }
        return digest;
    }

    public async Task<byte[]> EvidenceAsync(string key, string digest, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT payload FROM {_schema}.financial_import_evidence WHERE account_key = @key AND digest = @digest";
        cmd.Parameters.AddWithValue("key", FinancialImportHead.Identifier(key));
        cmd.Parameters.AddWithValue("digest", FinancialImportHead.Identifier(digest));
        var bytes = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as byte[]
            ?? throw new InvalidDataException("Financial import evidence is missing.");
        return FinancialImportHead.Verify(digest, bytes);
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        if (!_migrated)
        {
            await _migrationGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!_migrated)
                {
                    await _migrations.EnsureMigratedAsync(ct).ConfigureAwait(false);
                    _migrated = true;
                }
            }
            finally
            {
                _migrationGate.Release();
            }
        }
        var connection = new NpgsqlConnection(_connectionString);
        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
