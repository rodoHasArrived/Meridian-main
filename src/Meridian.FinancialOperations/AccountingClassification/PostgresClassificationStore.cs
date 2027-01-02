using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Storage.Ledger;
using Npgsql;
using NpgsqlTypes;

namespace Meridian.FinancialOperations.AccountingClassification;

/// <summary>Versioned, append-only statement decisions in the ledger database, including two-sided reservations.</summary>
public sealed class PostgresClassificationStore(LedgerJournalStoreOptions options) : IClassificationStore
{
    private readonly string _table = new NpgsqlCommandBuilder().QuoteIdentifier(options.SchemaName) + ".statement_accounting_decisions";

    public async Task<ClassificationHistory> ReadAsync(ClassificationSubject subject, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(options.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        // The subject + revision primary key supports a bounded seek. A statement
        // projection needs every prior decision, including superseded claims. Never
        // splice a new head into a read that is already checking earlier revisions.
        const int pageSize = 512;
        await using var snapshot = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct)
            .ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"""
            select revision, payload, payload_digest, command_id, claimed_economic_id, journal_entry_id
              from {_table} where {SubjectFilter} and revision > @after
              order by revision limit @pageSize
            """, connection, snapshot);
        Bind(command, subject);
        command.Parameters.AddWithValue("pageSize", pageSize);
        var after = command.Parameters.Add("after", NpgsqlDbType.Integer);
        var entries = new List<ClassificationChange>();
        while (true)
        {
            var start = entries.Count;
            after.Value = start;
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var payload = reader.GetString(1);
                var revision = reader.GetInt32(0);
                if (revision != entries.Count + 1 || Digest(subject, revision, payload) != reader.GetString(2))
                    throw new InvalidDataException("Statement accounting decision history is incomplete or inconsistent.");
                var change = JsonSerializer.Deserialize<ClassificationChange>(payload)
                    ?? throw new InvalidDataException("Statement accounting decision payload is unavailable.");
                if (change.CommandId != reader.GetGuid(3) ||
                    change.Claim?.Source.EconomicId != (reader.IsDBNull(4) ? null : reader.GetString(4)) ||
                    change.Claim?.JournalEntryId != (reader.IsDBNull(5) ? (Guid?)null : reader.GetGuid(5)))
                    throw new InvalidDataException("Statement accounting decision keys disagree with the retained facts.");
                change.Validate();
                entries.Add(change);
            }
            if (entries.Count - start < pageSize)
                break;
        }
        await snapshot.CommitAsync(ct).ConfigureAwait(false);
        return new(subject, entries);
    }

    public async Task AppendAsync(IReadOnlyList<ClassificationAppend> changes, CancellationToken ct)
    {
        if (changes.Count == 0)
            throw new ArgumentException("At least one classification decision is required.");
        await using var connection = new NpgsqlConnection(options.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        // Writers of opposite transfer legs acquire account versions in identical order.
        foreach (var append in changes.OrderBy(a => a.Subject.FundAccountId))
        {
            var (subject, version, change, openPeriodId) = append;
            if (openPeriodId is { } periodId)
            {
                var schema = new NpgsqlCommandBuilder().QuoteIdentifier(options.SchemaName);
                await using var check = new NpgsqlCommand($"""
                    select 1 from {schema}.accounting_periods
                     where ledger_book_id = @book and period_id = @period and status = 'Open' for share
                    """, connection, transaction);
                check.Parameters.AddWithValue("period", periodId);
                check.Parameters.AddWithValue("book", subject.LedgerBookId);
                if (await check.ExecuteScalarAsync(ct).ConfigureAwait(false) is null)
                    throw new InvalidOperationException("The ledger period is no longer open.");
            }
            change.Validate();
            var payload = JsonSerializer.Serialize(change);
            // One immutable unique slot per expected head. The MAX check also refuses
            // future versions. A competing writer cannot succeed on the same slot.
            await using var command = new NpgsqlCommand($"""
                insert into {_table} (
                    tenant_id, company_id, fund_profile_id, ledger_book_id, entity_id, fund_account_id,
                    revision, command_id, claimed_economic_id, journal_entry_id, payload, payload_digest)
                select @tenant, @company, @fund, @book, @entity, @account, @version + 1, @id, @claim, @journal, @payload, @digest
                 where @version = (select coalesce(max(revision), 0) from {_table} where {SubjectFilter})
                on conflict do nothing
                """, connection, transaction);
            Bind(command, subject);
            command.Parameters.AddWithValue("version", version);
            command.Parameters.AddWithValue("id", change.CommandId);
            command.Parameters.AddWithValue("claim", NpgsqlDbType.Text, (object?)change.Claim?.Source.EconomicId ?? DBNull.Value);
            command.Parameters.AddWithValue("journal", NpgsqlDbType.Uuid, (object?)change.Claim?.JournalEntryId ?? DBNull.Value);
            command.Parameters.AddWithValue("payload", payload);
            command.Parameters.AddWithValue("digest", Digest(subject, checked(version + 1), payload));
            if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
                throw new InvalidOperationException("Statement accounting changed or the event is already claimed. Refresh before continuing.");
        }
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    private const string SubjectFilter = """
        tenant_id = @tenant and company_id = @company and fund_profile_id = @fund
        and ledger_book_id = @book and entity_id = @entity and fund_account_id = @account
        """;

    private static string Digest(ClassificationSubject subject, int revision, string payload) =>
        Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(new { subject, revision, payload }));

    private static void Bind(NpgsqlCommand command, ClassificationSubject subject)
    {
        command.Parameters.AddWithValue("tenant", subject.TenantId);
        command.Parameters.AddWithValue("company", subject.CompanyId);
        command.Parameters.AddWithValue("fund", subject.FundProfileId);
        command.Parameters.AddWithValue("book", subject.LedgerBookId);
        command.Parameters.AddWithValue("entity", subject.EntityId);
        command.Parameters.AddWithValue("account", subject.FundAccountId);
    }
}
