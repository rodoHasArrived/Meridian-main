using System.Text.Json;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Npgsql;

namespace Meridian;

/// <summary>
/// Checks the retained ledger audit chain of one database and exits, without starting a host,
/// applying migrations, or reading configuration files. Recovery checks run it against a restored copy.
/// </summary>
internal static class LedgerAuditCli
{
    public const string Flag = "--verify-ledger-audit";
    private const string ConnectionStringVariable = "MERIDIAN_LEDGER_CONNECTION_STRING";
    private const string SchemaVariable = "MERIDIAN_LEDGER_SCHEMA";

    // Process exit codes follow the documented CLI categories.
    public const int Verified = 0;
    public const int UsageError = 2;
    public const int NotConfigured = 3;
    public const int CouldNotCheck = 4;
    public const int Broken = 6;

    public static bool Handles(string[] args) => args is [Flag, ..];

    public static async Task<int> RunAsync(string[] args, TextWriter output, CancellationToken ct = default)
    {
        if (args is not [Flag])
        {
            Write(output, "usage-error", $"Use {Flag} on its own; the database comes from {ConnectionStringVariable}.");
            return UsageError;
        }

        var connectionString = Environment.GetEnvironmentVariable(ConnectionStringVariable);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            Write(output, "not-configured", $"{ConnectionStringVariable} is not set.");
            return NotConfigured;
        }

        var schema = Environment.GetEnvironmentVariable(SchemaVariable);
        return await VerifyAsync(() => new PostgresLedgerJournalStore(new LedgerJournalStoreOptions
        {
            // Each statement reads a whole table; a large ledger outlasts the 30-second default.
            ConnectionString = new NpgsqlConnectionStringBuilder(connectionString) { CommandTimeout = 0 }.ConnectionString,
            SchemaName = string.IsNullOrWhiteSpace(schema) ? "ledger" : schema
        }), output, ct).ConfigureAwait(false);
    }

    internal static async Task<int> VerifyAsync(
        Func<ILedgerEventAuditVerifier> createVerifier, TextWriter output, CancellationToken ct = default)
    {
        try
        {
            var result = await createVerifier().VerifyLedgerEventAuditAsync(ct).ConfigureAwait(false);
            // A chain with no links protects nothing yet, so do not call it verified.
            Write(output, result.ChainedEvents > 0 ? "verified" : "not-started", null, result.ChainedEvents, result.UnprotectedGenesisFacts);
            return Verified;
        }
        catch (LedgerValidationException ex) when (ex.Data.Contains(LedgerEventAuditFailureData.UnsupportedSchemaVersion))
        {
            // Written under hashing rules this build lacks: unverifiable, not evidence of tampering.
            Write(output, "could-not-check", ex.Message);
            return CouldNotCheck;
        }
        catch (LedgerValidationException ex)
        {
            Write(output, "broken", ex.Message, ex.Data[LedgerEventAuditFailureData.ChainedEventsVerified] as long?);
            return Broken;
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.InvalidSchemaName)
        {
            Write(output, "not-configured", "The database has no ledger audit tables in the configured schema.");
            return NotConfigured;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Connection errors can quote the connection string; report only the type.
            Write(output, "could-not-check", $"The ledger audit could not be read ({ex.GetType().Name}).");
            return CouldNotCheck;
        }
    }

    private static void Write(TextWriter output, string status, string? detail, long? chainedEvents = null, long? genesisFacts = null)
        => output.WriteLine(JsonSerializer.Serialize(new { status, detail, chainedEvents, unprotectedGenesisFacts = genesisFacts }));
}
