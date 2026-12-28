using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Storage.FundAccounts;
using Npgsql;

namespace Meridian.Tests.InvestmentReview;

// The opt-in postgres.sh fixture is a new networkless container. Installation and synthetic
// ingestion finish before testing. The only application connection uses a SELECT-only role.
internal sealed class ReviewAuditDatabase
{
    private readonly string schema = "review_" + Guid.NewGuid().ToString("N");
    private readonly string writer;
    private readonly string reader;

    private ReviewAuditDatabase(string socket)
    {
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = socket,
            Username = "postgres",
            Database = "postgres",
            Pooling = false
        };
        writer = builder.ConnectionString;
        builder.Username = "wave_reader";
        reader = builder.ConnectionString;
    }

    internal static async Task<ReviewAuditDatabase?> CreateAsync()
    {
        var path = Environment.GetEnvironmentVariable("INVESTMENT_REVIEW_AUDIT_SOCKET");
        if (string.IsNullOrEmpty(path))
            return null;
        if (!Path.IsPathFullyQualified(path) || !path.EndsWith("/socket", StringComparison.Ordinal) ||
            !File.Exists(Path.Combine(path, ".s.PGSQL.5432")))
            throw new InvalidOperationException("Expected private benchmark socket.");
        var db = new ReviewAuditDatabase(path);
        await using var connection = new NpgsqlConnection(db.writer);
        await connection.OpenAsync();
        await using var marker = new NpgsqlCommand("SELECT token FROM review_fixture_identity", connection);
        ((string?)await marker.ExecuteScalarAsync()).Should().Be(Path.GetFileName(Path.GetDirectoryName(path)));
        await new FundAccountMigrationRunner(db.Options(db.writer)).EnsureMigratedAsync();
        await using var setup = new NpgsqlCommand($"""
            CREATE TABLE {db.schema}.retained_input (id text PRIMARY KEY, content bytea NOT NULL);
            GRANT USAGE ON SCHEMA {db.schema} TO wave_reader;
            GRANT SELECT ON ALL TABLES IN SCHEMA {db.schema} TO wave_reader;
            """, connection);
        await setup.ExecuteNonQueryAsync();
        return db;
    }

    private FundAccountStoreOptions Options(string connection) => new() { ConnectionString = connection, Schema = schema };

    public async Task<IFundAccountStore> SeedHoldingAsync(AccountSummaryDto account,
        CustodianStatementBatchDto batch, CustodianPositionLineDto line)
    {
        var store = new PostgresFundAccountStore(Options(writer));
        await store.UpsertAccountAsync(account);
        await store.InsertCustodianStatementBatchAsync(batch with { ContentSha256 = null }, [line]);
        return new PostgresFundAccountStore(Options(reader));
    }

    public async Task SeedAsync(string key, byte[] value)
    {
        await using var connection = new NpgsqlConnection(writer);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"INSERT INTO {schema}.retained_input VALUES ($1,$2)", connection);
        command.Parameters.AddWithValue(key);
        command.Parameters.AddWithValue(value);
        await command.ExecuteNonQueryAsync();
    }

    public async Task<byte[]> ReadAsync(string key, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(reader);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand($"SELECT content FROM {schema}.retained_input WHERE id=$1", connection);
        command.Parameters.AddWithValue(key);
        return (byte[])(await command.ExecuteScalarAsync(ct))!;
    }

    public async Task<string> CensusAsync()
    {
        await using var connection = new NpgsqlConnection(reader);
        await connection.OpenAsync();
        await using var tables = new NpgsqlCommand("""
            SELECT string_agg(format('SELECT %L AS name,count(*) AS rows,coalesce(sum(hashtextextended(row_to_json(t)::text,0)::numeric),0) AS checksum FROM %I.%I AS t',
                tablename,schemaname,tablename),' UNION ALL ' ORDER BY tablename)
            FROM pg_tables WHERE schemaname=$1 AND current_setting('transaction_read_only')='on'
            """, connection);
        tables.Parameters.AddWithValue(schema);
        var sql = (string)(await tables.ExecuteScalarAsync())!;
        sql.Should().Contain("custodian_statement_batch").And.Contain("retained_input");
        await using var census = new NpgsqlCommand($"SELECT json_agg(t ORDER BY name)::text FROM ({sql}) AS t", connection);
        return (string)(await census.ExecuteScalarAsync())!;
    }
}
