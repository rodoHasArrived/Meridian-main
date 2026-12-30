using System.Globalization;
using Meridian.Ledger;
using Npgsql;

namespace Meridian.Storage.Ledger;

public sealed partial class PostgresLedgerJournalStore
{
    /// <summary>
    /// One account's balance, and where its first line stands in posting order. Equal accounts can be written
    /// differently, so the account is kept as its first line wrote it.
    /// </summary>
    private sealed record InventoryBalance(LedgerAccount Account, decimal Balance, (long Micros, long Sequence, long Line) First)
    {
        public InventoryBalance Add(InventoryBalance other)
            => (First.CompareTo(other.First) <= 0 ? this : other) with { Balance = Balance + other.Balance };
    }

    /// <summary>
    /// Balances of the accounts that carry lots, and of instrument assets without a proven role, over the whole
    /// book up to the date. PostgreSQL totals accounts that already have lots. The role of any other instrument asset
    /// depends on its journal's evidence, so only those journals are read. Both lists are in posting order.
    /// </summary>
    private async Task<(IReadOnlyDictionary<LedgerAccount, InventoryBalance> Carrying,
        IReadOnlyDictionary<LedgerAccount, InventoryBalance> Unknown)> ReadInventoryBalancesAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid bookId, DateOnly asOf,
        DateTimeOffset? cutoffUtc, IReadOnlySet<LedgerAccount> lotAccounts, CancellationToken ct)
    {
        var carrying = new Dictionary<LedgerAccount, InventoryBalance>();
        var unknown = new Dictionary<LedgerAccount, InventoryBalance>();
        var unproven = new List<LedgerAccount>();
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = $"""
                select jl.account_name, jl.account_type, jl.symbol, jl.financial_account_id, jl.account_security_id,
                       sum(jl.debit - jl.credit),
                       min(array[(extract(epoch from je.occurred_at) * 1000000)::bigint, je.global_sequence, jl.line_no::bigint])
                {InventoryPopulationSql}
                """;
            BindInventoryPopulation(command, bookId, asOf, cutoffUtc);
            command.Parameters.AddWithValue("lot_account_names", lotAccounts.Select(static account => account.Name).Distinct().ToArray());
            command.CommandText += """
                 and (jl.account_name = any(@lot_account_names) or lower(jl.account_type) = 'asset')
                group by jl.account_name, jl.account_type, jl.symbol, jl.financial_account_id, jl.account_security_id;
                """;
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var account = new LedgerAccount(reader.GetString(0),
                    Enum.Parse<LedgerAccountType>(reader.GetString(1), ignoreCase: true),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetGuid(4));
                if (lotAccounts.Contains(account))
                {
                    var first = reader.GetFieldValue<long[]>(6);
                    Accumulate(carrying, new(account, reader.ReadLedgerDecimal(5), (first[0], first[1], first[2])));
                }
                else if (LedgerInventoryAccountRoleClassifier.CanHoldInstruments(account))
                    unproven.Add(account);
            }
        }
        if (unproven.Count > 0)
        {
            var wanted = unproven.ToHashSet();
            await using var command = CreateJournalEntryReadCommand(connection);
            command.Transaction = transaction;
            command.CommandText += $"""
                where je.journal_entry_id in (
                    select je.journal_entry_id
                    {InventoryPopulationSql}
                """;
            BindInventoryPopulation(command, bookId, asOf, cutoffUtc);
            command.Parameters.AddWithValue("names", unproven.Select(static account => account.Name).ToArray());
            command.Parameters.AddWithValue("symbols", unproven.Select(static account => account.Symbol).ToArray());
            command.CommandText += """
                 and lower(jl.account_type) = 'asset' and exists (
                        select from unnest(@names, @symbols) wanted(name, symbol)
                        where wanted.name = jl.account_name and wanted.symbol is not distinct from jl.symbol))
                order by je.occurred_at, je.global_sequence, jl.line_no;
                """;
            foreach (var record in await ReadJournalEntriesAsync(command, ct).ConfigureAwait(false))
            {
                var micros = (record.Entry.Timestamp.UtcTicks - DateTimeOffset.UnixEpoch.Ticks) / TimeSpan.TicksPerMicrosecond;
                for (var i = 0; i < record.Entry.Lines.Count; i++)
                {
                    var line = record.Entry.Lines[i];
                    if (!wanted.Contains(line.Account))
                        continue;
                    var role = LedgerInventoryAccountRoleClassifier.Classify(line, record.Entry.Metadata, lotAccounts);
                    var target = role switch
                    {
                        LedgerInventoryAccountRole.LotCarrying => carrying,
                        LedgerInventoryAccountRole.UnknownInstrumentAsset => unknown,
                        _ => null
                    };
                    if (target is not null)
                        Accumulate(target, new(line.Account, line.Debit - line.Credit, (micros, record.GlobalSequence, i + 1)));
                }
            }
        }
        return (InPostingOrder(carrying), InPostingOrder(unknown));

        static void Accumulate(Dictionary<LedgerAccount, InventoryBalance> balances, InventoryBalance next)
            => balances[next.Account] = balances.TryGetValue(next.Account, out var held) ? held.Add(next) : next;

        static IReadOnlyDictionary<LedgerAccount, InventoryBalance> InPostingOrder(Dictionary<LedgerAccount, InventoryBalance> balances)
            => new OrderedDictionary<LedgerAccount, InventoryBalance>(balances.Values.OrderBy(static held => held.First)
                .Select(static held => KeyValuePair.Create(held.Account, held)));
    }

    private string InventoryPopulationSql => $"""
        from {Qualified("journal_legs")} jl
        join {Qualified("journal_entries")} je on je.journal_entry_id = jl.journal_entry_id
        join {Qualified("accounting_periods")} p on p.period_id = je.period_id
        where p.ledger_book_id = @book and {EffectiveDateSql("je")} <= @effective_to
          and (@occurred_to::timestamptz is null or je.occurred_at <= @occurred_to)
        """;

    // Appends the tenant predicate, so the command must end with the population's where clause.
    private void BindInventoryPopulation(NpgsqlCommand command, Guid bookId, DateOnly asOf, DateTimeOffset? cutoffUtc)
    {
        command.Parameters.AddWithValue("book", bookId);
        command.Parameters.AddWithValue("effective_to", asOf.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.Add(new NpgsqlParameter("occurred_to", NpgsqlTypes.NpgsqlDbType.TimestampTz)
        { Value = (object?)cutoffUtc?.UtcDateTime ?? DBNull.Value });
        ApplyTenantReadFilter(command, "p.tenant_id", ResolveCallerTenant());
    }
}
