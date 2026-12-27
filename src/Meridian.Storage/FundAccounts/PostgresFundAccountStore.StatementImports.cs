using Meridian.Contracts.Integrations;
using Meridian.Contracts.Integrity;
using Npgsql;

namespace Meridian.Storage.FundAccounts;

public interface IStatementPublicationStore
{
    Task<StatementPublicationRun> StageStatementAsync(StatementPublicationPlan plan, ReadOnlyMemory<byte> file,
        string channel, string actor, CancellationToken ct);
    Task<StatementPublicationRun> PublishStatementAsync(StatementAccountScope scope, Guid runId, long expectedVersion,
        string actor, string? retryReason, CancellationToken ct);
    Task<StatementPublicationRun> FailStatementAsync(StatementAccountScope scope, Guid runId, long expectedVersion,
        string actor, string? retryReason, CancellationToken ct);
    Task<IReadOnlyList<StatementPublicationRun>> ListStatementImportsAsync(StatementAccountScope scope,
        int offset, int limit, CancellationToken ct);
    /// <summary>The delivery retained for this exact command, or null. Nothing is staged.</summary>
    Task<StatementPublicationRun?> FindStatementAsync(StatementAccountScope scope, string commandKey, CancellationToken ct);
}

public sealed partial class PostgresFundAccountStore : IStatementPublicationStore
{
    private const string StatementColumns = """
        i.run_id,i.account_id,i.statement_date,i.statement_revision,i.currency,i.channel,i.profile_id,
        i.profile_version,i.source_digest,i.status,i.version,i.counts::text,i.updated_at,i.failure_code,
        p.receipt_id,p.batch_id,p.replaces_batch_id,p.closing_balance
        """;

    private static StatementPublicationRun ReadStatementRun(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetFieldValue<DateOnly>(2), reader.GetInt32(3),
        reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetInt32(7), reader.GetString(8),
        Enum.Parse<StatementPublicationStatus>(reader.GetString(9)), reader.GetInt64(10),
        Decode<FinancialImportCounts>(reader.GetString(11)), reader.GetFieldValue<DateTimeOffset>(12),
        reader.IsDBNull(13) ? null : reader.GetString(13), reader.IsDBNull(14) ? null : reader.GetGuid(14),
        reader.IsDBNull(15) ? null : reader.GetGuid(15), reader.IsDBNull(16) ? null : reader.GetGuid(16),
        reader.IsDBNull(17) ? null : reader.GetDecimal(17));

    private static NpgsqlCommand StatementCommand(NpgsqlConnection db, NpgsqlTransaction? tx, StatementAccountScope scope,
        string sql, params (string Name, object? Value)[] args)
    {
        var cmd = new NpgsqlCommand(sql, db, tx);
        cmd.Parameters.AddWithValue("scope", scope.Key);
        cmd.Parameters.AddWithValue("tenant", scope.TenantId);
        cmd.Parameters.AddWithValue("company", scope.CompanyId);
        cmd.Parameters.AddWithValue("account", scope.AccountId);
        cmd.Parameters.AddWithValue("currency", scope.Currency);
        foreach (var (name, value) in args)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    private async Task<(string? Institution, string? Bank)> RequireStatementAccountAsync(NpgsqlConnection db, NpgsqlTransaction tx,
        StatementAccountScope scope, bool write, CancellationToken ct)
    {
        if (ResolveCallerTenant() != scope.TenantId)
            throw new UnauthorizedAccessException("The statement is outside the tenant boundary.");
        if (write)
        {
            await using var claim = StatementCommand(db, tx, scope,
                "SELECT pg_advisory_xact_lock(hashtextextended(@lock,0))",
                ("lock", $"{_options.Schema}|bank-feed|{scope.AccountId:N}"));
            await claim.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await using var account = StatementCommand(db, tx, scope, $"""
            SELECT account_id, account_type, entity_id, fund_id, sleeve_id, vehicle_id,
                   account_code, display_name, base_currency, institution, is_active,
                   effective_from, effective_to, portfolio_id, ledger_reference,
                   strategy_id, run_id, operational_status, custodian_details, bank_details
            FROM {Qualified("account_definition")}
            WHERE tenant_id=@tenant AND account_id=@account AND entity_id IS NOT DISTINCT FROM @entity::uuid
              AND base_currency=@currency AND account_type='Bank' AND is_active AND operational_status='Active'
            FOR SHARE
            """, ("entity", scope.EntityId));
        await using var reader = await account.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            throw new UnauthorizedAccessException("An active bank account in this statement scope is required.");
        var current = ReadAccountSummary(reader);
        if (StatementAccountScope.From(current, scope.TenantId, scope.CompanyId) != scope)
            throw new UnauthorizedAccessException("The retained account binding is no longer current.");
        return (current.Institution, current.BankDetails?.BankName);
    }

    private static void RequireStatementBank((string? Institution, string? Bank) current, StatementPublicationPlan plan)
    {
        if (!string.Equals(current.Institution?.Trim(), plan.BankName, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(current.Bank?.Trim(), plan.BankName, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("The institution no longer matches the bank account.");
    }

    public async Task<StatementPublicationRun> StageStatementAsync(StatementPublicationPlan plan, ReadOnlyMemory<byte> file,
        string channel, string actor, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(channel);
        var raw = file.ToArray();
        var json = Evidence(plan);
        plan = Decode<StatementPublicationPlan>(json);
        var scope = plan.Scope;
        StatementPublicationValidation.Verify(plan);
        if (raw.Length == 0 || plan.SourceDigest != Sha256Digest.Compute(raw))
            throw new InvalidDataException("The source bytes do not match the reviewed file.");

        await using var db = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
        RequireStatementBank(await RequireStatementAccountAsync(db, tx, scope, true, ct).ConfigureAwait(false), plan);
        var id = Guid.NewGuid();
        var status = plan.IsComplete ? StatementPublicationStatus.Staged : StatementPublicationStatus.ReviewOnly;
        var key = plan.CommandKey;
        await using var insert = StatementCommand(db, tx, scope, $"""
            INSERT INTO {Qualified("bank_statement_import")}
                (run_id,scope_key,tenant_id,company_id,account_id,entity_id,currency,statement_date,statement_revision,
                 command_key,source_digest,source_bytes,plan_digest,normalized_plan,profile_id,profile_version,
                 channel,counts,status,created_by)
            VALUES (@id,@scope,@tenant,@company,@account,@entity,@currency,@date,@revision,@key,@source,@file,
                    @digest,@plan,@profile,@profileVersion,@channel,@counts::jsonb,@status,@actor)
            ON CONFLICT (scope_key,command_key) DO NOTHING
            """, ("id", id), ("entity", scope.EntityId), ("date", plan.StatementDate), ("revision", plan.Revision),
            ("key", key), ("source", plan.SourceDigest), ("file", raw), ("digest", Sha256Digest.ComputeUtf8(json)),
            ("plan", json), ("profile", plan.ProfileId), ("profileVersion", plan.ProfileVersion), ("channel", channel),
            ("counts", Evidence(plan.Counts)), ("status", status.ToString()), ("actor", actor));
        if (await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1)
            await StatementEventAsync(db, tx, scope, id, 1, status, actor, null, ct).ConfigureAwait(false);
        await using var lookup = StatementCommand(db, tx, scope, $"""
            SELECT {StatementColumns} FROM {Qualified("bank_statement_import")} i
            LEFT JOIN {Qualified("bank_statement_publication")} p USING(run_id)
            WHERE i.scope_key=@scope AND i.command_key=@key AND i.account_id=@account
            """, ("key", key));
        var result = await ReadOneStatementAsync(lookup, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return result;
    }

    private static async Task<StatementPublicationRun> ReadOneStatementAsync(NpgsqlCommand cmd, CancellationToken ct)
    {
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            throw new KeyNotFoundException("Statement import is unavailable in this scope.");
        return ReadStatementRun(reader);
    }

    public async Task<IReadOnlyList<StatementPublicationRun>> ListStatementImportsAsync(StatementAccountScope scope,
        int offset, int limit, CancellationToken ct)
    {
        if (offset < 0 || limit is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(limit));
        await using var db = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
        await RequireStatementAccountAsync(db, tx, scope, false, ct).ConfigureAwait(false);
        await using var list = StatementCommand(db, tx, scope, $"""
            SELECT {StatementColumns} FROM {Qualified("bank_statement_import")} i
            LEFT JOIN {Qualified("bank_statement_publication")} p USING(run_id)
            WHERE i.scope_key=@scope AND i.account_id=@account AND i.tenant_id=@tenant AND i.company_id=@company
            ORDER BY i.updated_at DESC, i.run_id DESC LIMIT @take OFFSET @skip
            """, ("take", limit), ("skip", offset));
        var results = new List<StatementPublicationRun>();
        await using (var reader = await list.ExecuteReaderAsync(ct).ConfigureAwait(false))
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                results.Add(ReadStatementRun(reader));
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return results;
    }

    public async Task<StatementPublicationRun?> FindStatementAsync(StatementAccountScope scope, string commandKey, CancellationToken ct)
    {
        await using var db = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(ct).ConfigureAwait(false);
        await RequireStatementAccountAsync(db, tx, scope, false, ct).ConfigureAwait(false);
        await using var lookup = StatementCommand(db, tx, scope, $"""
            SELECT {StatementColumns} FROM {Qualified("bank_statement_import")} i
            LEFT JOIN {Qualified("bank_statement_publication")} p USING(run_id)
            WHERE i.scope_key=@scope AND i.command_key=@key AND i.account_id=@account
              AND i.tenant_id=@tenant AND i.company_id=@company
            """, ("key", commandKey));
        await using var reader = await lookup.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadStatementRun(reader) : null;
    }

    private async Task StatementEventAsync(NpgsqlConnection db, NpgsqlTransaction tx, StatementAccountScope scope, Guid run,
        long version, StatementPublicationStatus outcome, string actor, string? reason, CancellationToken ct)
    {
        await using var cmd = StatementCommand(db, tx, scope, $"""
            INSERT INTO {Qualified("bank_statement_import_event")} (run_id,version,actor,outcome,reason)
            VALUES (@id,@version,@actor,@status,@reason)
            """, ("id", run), ("version", version), ("actor", actor), ("status", outcome.ToString()), ("reason", reason));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
