using FluentAssertions;
using Meridian.Application.Integrations;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Plaid;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Storage.FundAccounts;
using Meridian.Tests.Contracts;
using Npgsql;
using NSubstitute;
using static Meridian.Tests.Contracts.FinancialSyncFixtures;

namespace Meridian.Tests.Storage.FundAccounts;

public sealed partial class PostgresFinancialSyncStoreTests
{
    private async Task<FinancialSyncRequest> MappedAsync(params string[] externals)
    {
        var targets = new List<FinancialAccountBinding>();
        foreach (var external in externals)
        {
            var id = Guid.NewGuid();
            var entity = Guid.NewGuid();
            var account = new AccountSummaryDto(id, AccountTypeDto.Bank, entity, null, null, null,
                id.ToString("N"), "Synthetic bank", "USD", null, true, DateTimeOffset.UnixEpoch, null, null, null, null, null);
            (await Store().TryCreateAccountAsync(account)).Should().BeTrue();
            targets.Add(new(external, id, entity, "USD"));
        }
        var request = Request() with { Accounts = targets };
        await Store().VerifyAccountsAsync(request, default);
        return request;
    }

    private Task<FinancialSyncRun> ExecuteAsync(FinancialSyncRequest request, IEnumerable<object> responses,
        FinancialRecovery? recovery = null, Func<CancellationToken, Task<IDisposable>>? recheck = null,
        Func<CancellationToken, Task<IReadOnlyList<AccountBalanceSnapshotDto>>>? balances = null)
    {
        var fake = Substitute.For<IPlaidClient>();
        var script = new Queue<object>(responses);
        fake.SyncTransactionsAsync(Arg.Any<PlaidClientCredentials>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var response = script.Dequeue();
                return response is Exception ex ? Task.FromException<PlaidTransactionsSyncResult>(ex)
                    : Task.FromResult((PlaidTransactionsSyncResult)response);
            });
        var store = Store();
        return new FinancialSyncOrchestrator(store, new PostgresFundAccountService(store), fake)
            .ExecuteAsync(request, new("synthetic", "synthetic", PlaidEnvironmentDto.Sandbox), "synthetic",
                recheck ?? (_ => Task.FromResult<IDisposable>(new MemoryStream())), balances, recovery, default);
    }

    private async Task AssertPostedAsync(FinancialSyncRequest request, int count, decimal net)
    {
        var lines = await Store().GetBankStatementLinesAsync(request.Accounts[0].AccountId, null, null);
        lines.Should().HaveCount(count);
        lines.Sum(l => l.Amount).Should().Be(net);
        lines.Should().OnlyContain(l => l.IsTransactionFeed == true && l.ClosingBalance == null);
        BankStatementClosingBalanceAuthority.SelectClosingBalance(lines).Should().BeNull();
    }

    [FundAccountDatabaseFact]
    public async Task InterruptedWindow_ResumesWithoutChangingCommittedCashAndRepeatedCommandReturnsReceipt()
    {
        var request = await MappedAsync("bank");
        var first = await ExecuteAsync(request, R1);
        first.Status.Should().Be(FinancialSyncStatus.Completed, first.FailureCode ?? "expected a receipt");
        first.Counts.Pending.Should().Be(1);
        await AssertPostedAsync(request, 2, 74.90m);
        var repeat = await ExecuteAsync(request, []);
        repeat.ReceiptId.Should().Be(first.ReceiptId);
        var next = request with { CommandId = Guid.NewGuid() };
        var failed = await ExecuteAsync(next, [R2[0], R2[1], new InvalidDataException("interrupted")]);
        failed.Status.Should().Be(FinancialSyncStatus.Blocked);
        failed.PageCount.Should().Be(2);
        await AssertPostedAsync(request, 2, 74.90m);
        var recovered = await ExecuteAsync(next, R2, new(failed.RunId, failed.Version, false));
        recovered.ReceiptId.Should().NotBeNull();
        recovered.Attempt.Should().Be(2);
        await AssertPostedAsync(request, 3, 62.90m);
        var last = await ExecuteAsync(request with { CommandId = Guid.NewGuid() }, R3);
        last.Counts.Removed.Should().Be(1);
        await AssertPostedAsync(request, 2, 72.90m);
        var current = await Store().CurrentAsync(request.Scope, default);
        current.Single(r => r.Observation.TransactionId == "t1").Revision.Should().Be(2);
        current.Single(r => r.Observation.TransactionId == "t3").Observation.Operation.Should().Be(FinancialOperation.Removed);
        var probe = await Store().BeginAsync(request with { CommandId = Guid.NewGuid() }, null, default);
        probe.Lease!.Checkpoint.Should().Be(new FinancialSyncCheckpoint(3, "c5"));
    }

    [FundAccountDatabaseFact]
    public async Task ChangedAuthority_PreventsPublicationAcrossAllAccounts()
    {
        var request = await MappedAsync("bank", "second");
        var row = Row("t2", -12) with { PlaidAccountId = "second" };
        var result = await ExecuteAsync(request, [Page("end", added: [Row("t1", 1), row])],
            recheck: _ => throw new UnauthorizedAccessException());
        result.FailureCode.Should().Be("ownership-changed");
        (await Store().CurrentAsync(request.Scope, default)).Should().BeEmpty();
        await AssertPostedAsync(request, 0, 0);
    }

    [FundAccountDatabaseFact]
    public async Task PostgresFailures_RollBackEveryAccountRevisionSnapshotReceiptAndCheckpoint()
    {
        var request = await MappedAsync("bank", "second");
        var second = Row("t2", -12) with { PlaidAccountId = "second" };
        var pages = new[] { Page("terminal", added: [Row("t1", 1), second]) };
        var schema = fixture.Options.Schema;
        await using var db = new NpgsqlConnection(fixture.Options.ConnectionString);
        await db.OpenAsync();
        async Task Run(string sql)
        {
            await using var cmd = new NpgsqlCommand(sql, db);
            await cmd.ExecuteNonQueryAsync();
        }
        await Run($"""
            CREATE FUNCTION {schema}.interrupt_publication() RETURNS trigger LANGUAGE plpgsql AS
            $$ BEGIN RAISE EXCEPTION 'synthetic publication interruption'; END; $$;
            """);
        var account = request.Accounts[0];
        var snapshot = new AccountBalanceSnapshotDto(Guid.NewGuid(), account.AccountId, null, Date, "USD", 12,
            null, null, null, "PlaidCachedBalance", DateTimeOffset.UtcNow, account.ExternalAccountId);
        Task<IReadOnlyList<AccountBalanceSnapshotDto>> Read(CancellationToken _) =>
            Task.FromResult<IReadOnlyList<AccountBalanceSnapshotDto>>([snapshot]);

        foreach (var (table, operation) in new[] { ("financial_transaction_revision", "INSERT"), ("bank_statement_line", "INSERT"),
            ("account_balance_snapshot", "INSERT"), ("financial_sync_receipt", "INSERT"), ("financial_sync_outbox", "INSERT"),
            ("financial_sync_checkpoint", "UPDATE") })
        {
            await Run($"CREATE TRIGGER interruption AFTER {operation} ON {schema}.{table} FOR EACH ROW EXECUTE FUNCTION {schema}.interrupt_publication()");
            try
            {
                var result = await ExecuteAsync(request with { CommandId = Guid.NewGuid() }, pages, balances: Read);
                result.FailureCode.Should().Be("storage-failure", table);
                result.ReceiptId.Should().BeNull();
                (await Store().CurrentAsync(request.Scope, default)).Should().BeEmpty();
                foreach (var binding in request.Accounts)
                    (await Store().GetBankStatementLinesAsync(binding.AccountId, null, null)).Should().BeEmpty();
                (await Store().GetBalanceHistoryAsync(account.AccountId, null, null)).Should().BeEmpty();
                await using var verify = new NpgsqlCommand($"""
                    SELECT version=0 AND cursor IS NULL
                    AND NOT EXISTS(SELECT FROM {schema}.financial_sync_receipt WHERE scope_key=@scope)
                    AND NOT EXISTS(SELECT FROM {schema}.financial_sync_outbox WHERE account_id=@id)
                    FROM {schema}.financial_sync_checkpoint WHERE scope_key=@scope
                    """, db);
                verify.Parameters.AddWithValue("scope", request.Scope.Key);
                verify.Parameters.AddWithValue("id", account.AccountId);
                (await verify.ExecuteScalarAsync()).Should().Be(true);
            }
            finally
            {
                await Run($"DROP TRIGGER interruption ON {schema}.{table}");
            }
        }
        (await ExecuteAsync(request, pages, balances: Read)).Status.Should().Be(FinancialSyncStatus.Completed);
        (await Store().GetBalanceHistoryAsync(account.AccountId, null, null)).Should().ContainSingle();
        await AssertPostedAsync(request, 1, -1);
    }
}
