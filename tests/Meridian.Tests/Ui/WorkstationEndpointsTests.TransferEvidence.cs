using System.Diagnostics;
using System.Net.Http.Json;
using Meridian.FSharp.Ledger;
using Meridian.Identity.Auth;
using Meridian.PortfolioRecords.Accounts;
using Meridian.Tests.Storage;
using Meridian.Ui.Shared.Contracts;
using Meridian.Ui.Shared.Services;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Meridian.Tests.Ui;

public sealed partial class WorkstationEndpointsTests
{
    // Synthetic normalized cash rows exercise the real authorized endpoint, including
    // serialization. Timings are observational. Only financial results gate the test.
    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task HouseholdTransferEvidence_EndpointWorkloads()
    {
        await using var db = await LedgerPostgresTestDatabase.CreateAsync();
        await using var connection = new NpgsqlConnection(db.Options.ConnectionString);
        await connection.OpenAsync();
        await CreateCashProjectionAsync(connection);

        foreach (var count in new[] { 100, 1_000, 10_000, 100_000 })
        {
            var household = await FamilyOfficeAccountCoverageTests.Household.CreateAsync();
            var ids = new Guid[count == 100_000 ? 4 : 2];
            for (int a = 0; a < ids.Length; a++)
                ids[a] = await household.AddAsync($"Account {a}", 1_000m, 100m);
            await using var seed = new NpgsqlCommand("""
                truncate pg_temp.household_capital_flows;
                insert into household_capital_flows (account_id, transaction_id, posted, amount, currency)
                select (@accounts)[1 + i % @size], i::text,
                    cast(@closing as date) - case when @sizeOfHistory <= 1000 or i < 2 then 5
                        when @sizeOfHistory = 10000 then 1000 else 100 + (i / 2) % 3650 end,
                    (case when i % 2 = 0 then -1 else 1 end) *
                    (case when @sizeOfHistory = 100 then 1 + i / 2 else 100 end), 'USD'
                from generate_series(0, @sizeOfHistory - 1) as i;
                -- Autovacuum cannot collect statistics for session-local tables.
                -- Give every workload its own plan statistics before timing it.
                analyze pg_temp.household_capital_flows;
                """, connection);
            seed.Parameters.AddWithValue("accounts", ids);
            seed.Parameters.AddWithValue("size", ids.Length);
            seed.Parameters.AddWithValue("sizeOfHistory", count);
            seed.Parameters.AddWithValue("closing", CashSource.End);
            await seed.ExecuteNonQueryAsync();
            await using var snapshot = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
            var source = new CashSource(connection, snapshot, count);
            await using var app = await CreateAppAsync(services =>
            {
                services.AddSingleton(household.Accounts);
                services.AddSingleton((IAccountQueryService)household.Accounts);
                services.AddSingleton(household.ReturnsService(source));
            }, currentUserPermissions: UserPermission.AdminMaintenance | UserPermission.ViewTrades);
            using var client = app.GetTestClient();
            var samples = new List<(double Http, double Database, long Allocated)>();
            var runs = Environment.GetEnvironmentVariable("MERIDIAN_TRANSFER_BENCHMARK") == "1" ? 8 : 1;
            for (int run = 0; run < runs; run++)
            {
                source.Elapsed = TimeSpan.Zero;
                var allocated = GC.GetTotalAllocatedBytes();
                var start = Stopwatch.GetTimestamp();
                using var response = await client.GetAsync("/api/workstation/family-office/returns");
                var elapsed = Stopwatch.GetElapsedTime(start);
                samples.Add((elapsed.TotalMilliseconds, source.Elapsed.TotalMilliseconds, GC.GetTotalAllocatedBytes() - allocated));
                response.EnsureSuccessStatusCode();
                var result = await response.Content.ReadFromJsonAsync<FamilyReturnsDto>(ServerJsonOptions);
                var scope = Assert.Single(result!.Scopes, s => s.ScopeKind == "Total");
                Assert.Equal(2, scope.Figures.Count);
                if (count == 1_000)
                {
                    Assert.Null(scope.NetPaidIn);
                    var review = Assert.Single(scope.TransferReview);
                    Assert.Equal(nameof(FlowTreatment.SearchLimit), review.Reason);
                    Assert.Equal(count, review.Count);
                    Assert.All(scope.Figures, f =>
                    {
                        Assert.Null(f.Value);
                        Assert.Equal("ReviewRequired", f.Status);
                        Assert.InRange(f.Reasons.Count, 1, 3);
                    });
                }
                else
                {
                    Assert.Equal(0m, scope.NetPaidIn);
                    Assert.All(scope.Figures, f => Assert.Equal("Reported", f.Status));
                    Assert.Equal(0.1m, Assert.Single(scope.Figures, f => f.Convention == "TimeWeighted").Value);
                    Assert.Empty(scope.TransferReview);
                }
            }
            if (runs > 1)
            {
                var results = samples.Skip(1).ToArray();
                Console.WriteLine(FormattableString.Invariant(
                    $"Transfer benchmark {count} rows median HTTP {results.Select(x => x.Http).Order().ElementAt(3):F3} ms, SQL {results.Select(x => x.Database).Order().ElementAt(3):F3} ms, process allocated {results.Select(x => x.Allocated).Order().ElementAt(3)} bytes"));
            }
        }
    }

    private static async Task CreateCashProjectionAsync(NpgsqlConnection connection)
    {
        await using var create = new NpgsqlCommand("""
            create temporary table household_capital_flows (
                row_id bigint generated always as identity primary key,
                tenant_id text default 'synthetic', company_id text default 'company', account_id uuid,
                transaction_id text, posted date, amount numeric, currency text, is_transfer boolean default true,
                unconfirmed boolean default false, transfer_journal uuid, counterparty uuid,
                economic_id text, revision text, other_economic_id text, other_revision text);
            create index on household_capital_flows (tenant_id, company_id, account_id, currency, abs(amount), posted);
            create index on household_capital_flows (tenant_id, company_id, account_id, posted);
            create index on household_capital_flows (tenant_id, company_id, account_id, transaction_id);
            create index on household_capital_flows (tenant_id, company_id, transfer_journal);
            """, connection);
        await create.ExecuteNonQueryAsync();
    }

    [LedgerDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task HouseholdTransferEvidence_SeekPreservesRemoteConflictsAndAuthorization()
    {
        await using var db = await LedgerPostgresTestDatabase.CreateAsync();
        await using var connection = new NpgsqlConnection(db.Options.ConnectionString);
        await connection.OpenAsync();
        await CreateCashProjectionAsync(connection);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var journal = Guid.NewGuid();
        await using var seed = new NpgsqlCommand("""
            insert into household_capital_flows
                (account_id, transaction_id, posted, amount, currency, is_transfer, transfer_journal, tenant_id, company_id)
            values
                (@a,'a','2026-07-01',-100,'USD',true,null,'synthetic','company'),
                (@b,'b','2026-07-06',100,'USD',true,null,'synthetic','company'),
                (@a,'c','2026-07-11',-100,'USD',true,null,'synthetic','company'),
                (@b,'d','2026-07-16',100,'USD',true,null,'synthetic','company'),
                (@b,'d','2020-01-01',10,'EUR',false,null,'synthetic','company'),
                (@a,'linked','2026-07-01',-500,'USD',true,@journal,'synthetic','company'),
                (@b,'remote','2020-01-01',30,'EUR',true,@journal,'synthetic','company'),
                (@b,'no-unit','2026-07-06',100,null,true,null,'synthetic','company'),
                (@b,'unknown','2026-07-06',100,chr(160),true,null,'synthetic','company'),
                (@b,'other-journal','2026-07-06',100,'USD',true,gen_random_uuid(),'synthetic','company'),
                (@b,'foreign','2026-07-06',100,'EUR',true,null,'synthetic','company'),
                (@b,'gap','2026-07-22',-100,'USD',true,null,'synthetic','company'),
                (@b,'tenant','2026-07-06',100,'USD',true,null,'other','company'),
                (@b,'company','2026-07-06',100,'USD',true,null,'synthetic','other'),
                (@outside,'outside','2026-07-06',100,'USD',true,@journal,'synthetic','company')
            """, connection);
        seed.Parameters.AddWithValue("a", first);
        seed.Parameters.AddWithValue("b", second);
        seed.Parameters.AddWithValue("outside", Guid.NewGuid());
        seed.Parameters.AddWithValue("journal", journal);
        await seed.ExecuteNonQueryAsync();
        await using var snapshot = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
        var reader = new PostgresTransferEvidenceReader(snapshot, "pg_temp", "synthetic", "company");
        var start = new DateOnly(2026, 6, 30);
        var rows = await reader.ReadAsync([first, second], [first], "USD", start, start.AddDays(1), default);
        Assert.Equal(new[] { "a", "b", "c", "d", "d", "linked", "no-unit", "remote", "unknown" }, rows.Select(r => r.TransactionId).Order());
        Assert.Equal(string.Empty, Assert.Single(rows, row => row.TransactionId == "no-unit").Currency);
        // The last out-of-period alternative falls on a later page. Its remote
        // ordinary duplicate can only be found by probing that page's identities.
        await using var extra = new NpgsqlCommand("""
            insert into household_capital_flows (account_id, transaction_id, posted, amount, currency)
                select @b, 'alt-' || i, date '2026-07-06', 100, 'USD' from generate_series(1, 513) as i;
            insert into household_capital_flows (account_id, transaction_id, posted, amount, currency, is_transfer)
                values (@b, 'alt-513', date '2010-01-01', 40, 'EUR', false);
            """, connection, snapshot);
        extra.Parameters.AddWithValue("b", second);
        await extra.ExecuteNonQueryAsync();
        var expanded = await reader.ReadAsync([first, second], [first], "USD", start, start.AddDays(1), default);
        Assert.Equal(rows.Count + 514, expanded.Count);
        Assert.Equal(2, expanded.Count(row => row.TransactionId == "alt-513"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            reader.ReadAsync([first], [second], "USD", start, start.AddDays(1), default));
    }

    private sealed class CashSource(NpgsqlConnection connection, NpgsqlTransaction snapshot, int count) : IAccountReturnHistorySource, IScopedTransferEvidenceReader
    {
        internal static readonly DateOnly End = new(2026, 12, 28);
        internal TimeSpan Elapsed { get; set; }

        public IScopedTransferEvidenceReader ScopedEvidence => this;

        public async Task<IReadOnlyList<AccountCapitalFlow>> ReadAsync(Guid[] authorized, Guid[] selected, string currency,
            DateOnly opening, DateOnly closing, CancellationToken ct)
        {
            var start = Stopwatch.GetTimestamp();
            var reader = new PostgresTransferEvidenceReader(snapshot, "pg_temp", "synthetic", "company");
            var rows = await reader.ReadAsync(authorized, selected, currency, opening, closing, ct);
            Elapsed += Stopwatch.GetElapsedTime(start);
            Assert.Equal(count <= 1_000 ? count : 2, rows.Count);
            return rows;
        }

        public Task<IReadOnlyList<DateOnly>> ReadValuationDatesAsync(Guid id, DateOnly? from, DateOnly? to, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<DateOnly>>([End.AddDays(-30), End]);

        public async Task<AccountReturnHistory> ReadReturnHistoryAsync(Guid id, DateOnly from, DateOnly to, CancellationToken ct)
            => new([new(from, 1_000m), new(to, 1_100m)], await ReadCapitalFlowsAsync(id, from, to, ct), [], []) { Currency = "USD" };

        public async Task<IReadOnlyList<AccountCapitalFlow>> ReadCapitalFlowsAsync(Guid id, DateOnly from, DateOnly to, CancellationToken ct)
        {
            Assert.NotEqual(DateOnly.MinValue, from);
            var start = Stopwatch.GetTimestamp();
            await using var command = new NpgsqlCommand("""
                select transaction_id, posted, amount from household_capital_flows where account_id = @id and currency = 'USD'
                    and posted between @first and @last order by posted, transaction_id
                """, connection);
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("first", from);
            command.Parameters.AddWithValue("last", to);
            await using var reader = await command.ExecuteReaderAsync(ct);
            var rows = new List<AccountCapitalFlow>();
            while (await reader.ReadAsync(ct))
                rows.Add(new(id, reader.GetString(0), reader.GetFieldValue<DateOnly>(1), reader.GetDecimal(2), true) { Currency = "USD" });
            Elapsed += Stopwatch.GetElapsedTime(start);
            return rows;
        }
    }
}
