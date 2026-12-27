using FluentAssertions;
using Meridian.Application.Integrations;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Integrations;
using Meridian.Storage.FundAccounts;
using Npgsql;
using static Meridian.Tests.Contracts.FinancialSyncFixtures;

namespace Meridian.Tests.Storage.FundAccounts;

public sealed partial class PostgresFinancialSyncStoreTests
{
    private async Task<int> ActivitySqlAsync(string sql, Guid account)
    {
        await using var db = new NpgsqlConnection(fixture.Options.ConnectionString);
        await db.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql.Replace("__SCHEMA__", fixture.Options.Schema, StringComparison.Ordinal), db);
        cmd.Parameters.AddWithValue("account", account);
        return await cmd.ExecuteNonQueryAsync();
    }

    [FundAccountDatabaseFact]
    public async Task Dispatch_ClaimsOnceRecoversAnExpiredLeaseAndRetainsBothBookingDates()
    {
        var request = await MappedAsync("bank");
        var account = request.Accounts[0].AccountId;
        var access = new FinancialMonitorScope(request.Scope, request.Accounts);
        var first = await ExecuteAsync(request, R1);
        // Existing receipts have no schemaVersion property.
        await ActivitySqlAsync("UPDATE __SCHEMA__.financial_sync_outbox SET event=event-'schemaVersion' WHERE account_id=@account", account);
        var claims = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Store().ClaimActivityAsync(access, default)));
        var old = claims.OfType<FinancialActivityClaim>().Single();
        old.ReceiptId.Should().Be(first.ReceiptId!.Value);
        await ActivitySqlAsync("UPDATE __SCHEMA__.financial_activity_delivery SET available_at=now() WHERE account_id=@account", account);
        var current = (await Store().ClaimActivityAsync(access, default))!;
        current.Attempt.Should().Be(2);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Store().CompleteActivityAsync(access, old, default));
        await Store().FailActivityAsync(access, old, false, default);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Store("other").CompleteActivityAsync(access, current, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Store().ClaimActivityAsync(access with { Accounts = [] }, default));
        var other = access with { Scope = request.Scope with { CompanyId = "other" } };
        (await Store().ClaimActivityAsync(other, default)).Should().BeNull();

        var move = Page("more", modified: [Row("t1", 27.10m) with { Date = Date.AddMonths(1) }]);
        (await ExecuteAsync(request with { CommandId = Guid.NewGuid() }, [move])).Status.Should().Be(FinancialSyncStatus.Completed);
        (await FinancialActivityDispatcher.DrainAsync(Store(), access, default)).Should().Be(1);
        await Store().CompleteActivityAsync(access, current, default);
        await Store().CompleteActivityAsync(access, current, default);
        (await Store().HealthAsync(access, default)).Delivery.Should().Be(new FinancialDeliveryHealth(0, 0, 2));
        (await FinancialActivityDispatcher.DrainAsync(Store(), access, default)).Should().Be(0);
        (await ActivitySqlAsync("UPDATE __SCHEMA__.financial_activity_impact SET review_status='Reviewed' WHERE account_id=@account", account)).Should().Be(3);
        await AssertPostedAsync(request, 2, 72.90m);
    }

    [FundAccountDatabaseFact]
    public async Task Dispatch_RollsBackImpactsWhenAcknowledgementFailsAndRetriesOnlyTheDelivery()
    {
        var request = await MappedAsync("bank");
        var account = request.Accounts[0].AccountId;
        var access = new FinancialMonitorScope(request.Scope, request.Accounts);
        var first = await ExecuteAsync(request, R1);
        await ActivitySqlAsync($"ALTER TABLE __SCHEMA__.financial_sync_outbox ADD CONSTRAINT block_ack CHECK(account_id<>'{account}' OR delivered_at IS NULL)", account);
        try
        {
            (await FinancialActivityDispatcher.DrainAsync(Store(), access, default)).Should().Be(0);
            (await Store().HealthAsync(access, default)).Delivery.Should().Be(new FinancialDeliveryHealth(1, 0, 0));
            (await Store().ClaimActivityAsync(access, default)).Should().BeNull();
        }
        finally
        {
            await ActivitySqlAsync("ALTER TABLE __SCHEMA__.financial_sync_outbox DROP CONSTRAINT block_ack", account);
        }
        await ActivitySqlAsync("UPDATE __SCHEMA__.financial_activity_delivery SET available_at=now() WHERE account_id=@account", account);
        (await FinancialActivityDispatcher.DrainAsync(Store(), access, default)).Should().Be(1);
        foreach (var pages in new[] { R2, R3 })
            (await ExecuteAsync(request with { CommandId = Guid.NewGuid() }, pages)).Status.Should().Be(FinancialSyncStatus.Completed);
        (await FinancialActivityDispatcher.DrainAsync(Store(), access, default)).Should().Be(2);
        (await ExecuteAsync(request, [])).ReceiptId.Should().Be(first.ReceiptId);
        (await Store().HealthAsync(access, default)).Delivery.Should().Be(new FinancialDeliveryHealth(0, 0, 1));
        await AssertPostedAsync(request, 2, 72.90m);
    }

    [FundAccountDatabaseFact]
    public async Task Dispatch_RequiresPreciselyTheRetainedBalanceAndRevisionDates()
    {
        var request = await MappedAsync("bank");
        var account = request.Accounts[0];
        var access = new FinancialMonitorScope(request.Scope, request.Accounts);
        var snapshot = new AccountBalanceSnapshotDto(Guid.NewGuid(), account.AccountId, null, Date.AddDays(1), "USD", 12,
            null, null, null, "PlaidCachedBalance", DateTimeOffset.UtcNow, account.ExternalAccountId);
        Task<IReadOnlyList<AccountBalanceSnapshotDto>> Read(CancellationToken _) =>
            Task.FromResult<IReadOnlyList<AccountBalanceSnapshotDto>>([snapshot]);
        await ExecuteAsync(request, R1, balances: Read);
        var claim = (await Store().ClaimActivityAsync(access, default))!;
        foreach (var dates in new[] { """["2026-01-08"]""", """["2026-01-08","2026-01-10"]""" })
        {
            await ActivitySqlAsync($"UPDATE __SCHEMA__.financial_sync_outbox SET event=jsonb_set(event,'{{affectedDates}}','{dates}') WHERE account_id=@account", account.AccountId);
            await Assert.ThrowsAsync<InvalidDataException>(() => Store().CompleteActivityAsync(access, claim, default));
        }
        await ActivitySqlAsync("""
            UPDATE __SCHEMA__.financial_sync_outbox SET event=jsonb_set(event,'{affectedDates}','["2026-01-08","2026-01-09"]')
            WHERE account_id=@account
            """, account.AccountId);
        await Store().CompleteActivityAsync(access, claim, default);
        (await Store().HealthAsync(access, default)).Delivery.Should().Be(new FinancialDeliveryHealth(0, 0, 2));
    }

    [FundAccountDatabaseFact]
    public async Task Dispatch_UnsupportedEvidenceAndExhaustedWorkersRemainVisibleWithoutChangingTheReceipt()
    {
        var request = await MappedAsync("bank");
        var account = request.Accounts[0].AccountId;
        var access = new FinancialMonitorScope(request.Scope, request.Accounts);
        var original = await ExecuteAsync(request, R1);
        await ActivitySqlAsync("UPDATE __SCHEMA__.financial_sync_outbox SET event=jsonb_set(event,'{schemaVersion}','42') WHERE account_id=@account", account);
        (await FinancialActivityDispatcher.DrainAsync(Store(), access, default)).Should().Be(0);
        var next = await ExecuteAsync(request with { CommandId = Guid.NewGuid() }, R2);
        next.Status.Should().Be(FinancialSyncStatus.Completed);
        for (var i = 1; i <= 5; i++)
        {
            (await Store().ClaimActivityAsync(access, default))!.Attempt.Should().Be(i);
            await ActivitySqlAsync("UPDATE __SCHEMA__.financial_activity_delivery SET available_at=now() WHERE account_id=@account", account);
        }
        (await Store().ClaimActivityAsync(access, default)).Should().BeNull();
        (await Store().HealthAsync(access, default)).Delivery.Should().Be(new FinancialDeliveryHealth(0, 2, 0, next.RunId));
        var retry = new FinancialDeliveryRetry(account, "USD", 0, "Worker restarted");
        var invalid = (await Store().DetailAsync(access, original.RunId, default))!;
        invalid.FailedDeliveries.Single().Code.Should().Be("invalid-evidence");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Store().RetryActivityAsync(access, original.RunId, invalid.Run.Version, retry, "manager", default));
        var expired = (await Store().DetailAsync(access, next.RunId, default))!;
        expired.FailedDeliveries.Single().Should().Be(new FinancialDeliveryFailure(account, "USD", 0, "worker-expired", 5));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Store().RetryActivityAsync(access, next.RunId, expired.Run.Version, retry with { Reason = "x\ny" }, "manager", default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Store().RetryActivityAsync(access, next.RunId, expired.Run.Version, retry with { Cycle = -1 }, "manager", default));
        await Store().RetryActivityAsync(access, next.RunId, expired.Run.Version, retry, "manager", default);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Store().RetryActivityAsync(access, next.RunId, expired.Run.Version, retry, "manager", default));
        (await FinancialActivityDispatcher.DrainAsync(Store(), access, default)).Should().Be(1);
        (await Store().HealthAsync(access, default)).Delivery.Should().Be(new FinancialDeliveryHealth(0, 1, 1, original.RunId));
        (await ActivitySqlAsync("""
            UPDATE __SCHEMA__.financial_activity_delivery SET status=status
             WHERE account_id=@account AND status='Delivered' AND retries->0->>'actor'='manager'
               AND retries->0->>'reason'='Worker restarted'
            """, account)).Should().Be(1);
        (await Store().FindAsync(request.Scope, original.RunId, default))!.ReceiptId.Should().Be(original.ReceiptId);
        await AssertPostedAsync(request, 3, 62.90m);
    }
}
