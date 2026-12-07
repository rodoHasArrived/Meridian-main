using Meridian.Contracts.Ledger;
using Npgsql;

namespace Meridian.Storage.Ledger;

/// <summary>
/// Append-only retention of activated configuration revisions (V_ledger_090). The table refuses
/// updates and deletes, so a retained revision can only ever be read back.
/// </summary>
public sealed partial class PostgresAccountingConfigurationStore
{
    public async Task RetainRevisionAsync(AccountingConfigurationRevisionDto revision, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(revision);
        // Refuses a revision whose content does not match its own digest before touching the table.
        AccountingConfigurationRevisions.RequiresAppend([], revision);

        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText =
                $"""
                insert into {Qualified("accounting_configuration_revisions")} (
                    tenant_id, company_id, fund_profile_id, configuration_scope_id, configuration_version,
                    content_digest, activated_at_utc, retained_at_utc, revision_payload)
                values (@tenant_id, @company_id, @fund_profile_id, @configuration_scope_id, @configuration_version,
                    @content_digest, @activated_at_utc, @retained_at_utc, @revision_payload)
                on conflict (tenant_id, company_id, fund_profile_id, configuration_scope_id, configuration_version) do nothing;
                """;
            AddRevisionScope(insert, revision.FundProfileId, revision.LedgerBookId, revision.TenantId, revision.CompanyId);
            insert.Parameters.AddWithValue("configuration_version", revision.ConfigurationVersion);
            insert.Parameters.AddWithValue("content_digest", revision.ContentDigest);
            insert.Parameters.AddWithValue("activated_at_utc", revision.ActivatedAtUtc.UtcDateTime);
            insert.Parameters.AddWithValue("retained_at_utc", revision.RetainedAtUtc.UtcDateTime);
            AddJson(insert, "revision_payload", revision);
            await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using (var check = connection.CreateCommand())
        {
            check.Transaction = transaction;
            check.CommandText =
                $"""
                select content_digest
                from {Qualified("accounting_configuration_revisions")}
                where tenant_id = @tenant_id and company_id = @company_id and fund_profile_id = @fund_profile_id
                  and configuration_scope_id = @configuration_scope_id and configuration_version = @configuration_version;
                """;
            AddRevisionScope(check, revision.FundProfileId, revision.LedgerBookId, revision.TenantId, revision.CompanyId);
            check.Parameters.AddWithValue("configuration_version", revision.ConfigurationVersion);
            var retainedDigest = (string?)await check.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (!string.Equals(retainedDigest, revision.ContentDigest, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    $"Configuration version '{revision.ConfigurationVersion}' is already retained with different content; a retained revision is never replaced.");
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AccountingConfigurationRevisionDto>> ListRevisionsAsync(
        string fundProfileId,
        Guid? ledgerBookId = null,
        CancellationToken ct = default,
        string? tenantId = null,
        string? companyId = null)
    {
        ct.ThrowIfCancellationRequested();
        await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            select revision_payload::text
            from {Qualified("accounting_configuration_revisions")}
            where tenant_id = @tenant_id and company_id = @company_id and fund_profile_id = @fund_profile_id
              and configuration_scope_id = @configuration_scope_id
            order by activated_at_utc, retained_at_utc, configuration_version;
            """;
        AddRevisionScope(command, fundProfileId, ledgerBookId, tenantId, companyId);
        var revisions = new List<AccountingConfigurationRevisionDto>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (Deserialize<AccountingConfigurationRevisionDto>(reader.GetString(0)) is { } revision)
                revisions.Add(revision);
        }

        return AccountingConfigurationRevisions.Order(revisions);
    }

    private static void AddRevisionScope(NpgsqlCommand command, string fundProfileId, Guid? ledgerBookId, string? tenantId, string? companyId)
    {
        command.Parameters.AddWithValue("tenant_id", TenantScopeId(tenantId));
        command.Parameters.AddWithValue("company_id", CompanyScopeId(companyId));
        command.Parameters.AddWithValue("fund_profile_id", NormalizeFundProfileId(fundProfileId));
        command.Parameters.AddWithValue("configuration_scope_id", ConfigurationScopeId(ledgerBookId));
    }
}
