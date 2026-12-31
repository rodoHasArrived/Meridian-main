using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Npgsql;
using Xunit;

namespace Meridian.Tests.Storage.FundAccounts;

public sealed partial class PostgresFundAccountStoreTests
{
    [FundAccountDatabaseFact]
    public async Task StoredAccountCodes_MatchExactlyTheReadableEnumNames()
    {
        await using var connection = new NpgsqlConnection(_fixture.Options.ConnectionString);
        await connection.OpenAsync();
        var names = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["ck_account_definition_account_type_code"] = Enum.GetNames<AccountTypeDto>(),
            ["ck_account_definition_operational_status_code"] = Enum.GetNames<AccountOperationalStatusDto>(),
            ["ck_account_sync_history_status_code"] = Enum.GetNames<AccountSyncStatusDto>(),
            ["ck_account_sync_history_provider_link_status_code"] = Enum.GetNames<AccountProviderLinkStatusDto>(),
            ["ck_account_sync_history_failure_kind_code"] = Enum.GetNames<AccountSyncFailureKindDto>(),
            ["ck_account_margin_snapshot_margin_type_code"] = Enum.GetNames<MarginModelTypeDto>(),
            ["ck_account_margin_snapshot_margin_call_status_code"] = Enum.GetNames<MarginCallStatusDto>()
        };
        await using var command = new NpgsqlCommand(
            """
            select c.conname, pg_catalog.pg_get_expr(c.conbin, c.conrelid)
            from pg_catalog.pg_constraint c
            join pg_catalog.pg_namespace n on n.oid = c.connamespace
            where n.nspname = @schema and c.contype = 'c' and c.conname = any(@checks)
            """, connection);
        command.Parameters.AddWithValue("schema", _fixture.Options.Schema);
        command.Parameters.AddWithValue("checks", names.Keys.ToArray());
        await using var rows = await command.ExecuteReaderAsync();
        while (await rows.ReadAsync())
        {
            var constraint = rows.GetString(0);
            var expression = rows.GetString(1);
            expression.Should().Contain("COLLATE \"C\"");
            var start = expression.IndexOf('{') + 1;
            var end = expression.IndexOf('}');
            expression[start..end].Split(',').Should().BeEquivalentTo(names[constraint], constraint);
            names.Remove(constraint);
        }

        names.Should().BeEmpty();
    }
}
