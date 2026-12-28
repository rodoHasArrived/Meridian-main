using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Storage.FundAccounts;
using Npgsql;

namespace Meridian.Tests.Storage.FundAccounts;

public sealed partial class PostgresFundAccountStoreTests
{
    [FundAccountDatabaseFact]
    public async Task BalanceAmounts_OnlyWinningInsertRetainsExactObservation_AndLegacyReaderIsStable()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var ct = timeout.Token;
        var store = CreateStore();
        var account = MakeAccount();
        await store.UpsertAccountAsync(account, ct);
        var now = new DateTimeOffset(2026, 5, 25, 20, 0, 0, TimeSpan.Zero);
        var snapshot = new AccountBalanceSnapshotDto(Guid.NewGuid(), account.AccountId, account.FundId,
            new DateOnly(2026, 5, 25), "USD", 999999999999999999.9999994999m, -123.1234567891m,
            null, -0.0000000001m, "fixture", now, null, 42.0000000001m, -99.9999995000m);

        await store.InsertBalanceSnapshotAsync(snapshot, ct);
        await store.InsertBalanceSnapshotAsync(snapshot with { CashBalance = 7m }, ct);
        var retained = await CreateStore().GetLatestBalanceSnapshotAsync(account.AccountId, ct);
        retained!.CashBalance.Should().Be(999999999999999999.999999m);
        retained.PendingSettlement.Should().Be(0m);
        retained.RealizedPnl.Should().Be(-100m);

        await using var connection = new NpgsqlConnection(_fixture.Options.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand($"""
            select provenance, cash_balance, securities_market_value, accrued_interest,
                   pending_settlement, unrealized_pnl, realized_pnl
            from "{_fixture.Options.Schema}".account_balance_snapshot_amounts where snapshot_id=@id
            """, connection);
        command.Parameters.AddWithValue("id", snapshot.SnapshotId);
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            (await reader.ReadAsync(ct)).Should().BeTrue();
            reader.GetString(0).Should().Be("Observed");
            reader.GetDecimal(1).Should().Be(snapshot.CashBalance);
            reader.GetDecimal(2).Should().Be(snapshot.SecuritiesMarketValue!.Value);
            reader.IsDBNull(3).Should().BeTrue();
            reader.GetDecimal(4).Should().Be(snapshot.PendingSettlement!.Value);
            reader.GetDecimal(5).Should().Be(snapshot.UnrealizedPnl!.Value);
            reader.GetDecimal(6).Should().Be(snapshot.RealizedPnl!.Value);
            (await reader.ReadAsync(ct)).Should().BeFalse();
        }

        var finer = snapshot with { SnapshotId = Guid.NewGuid(), AccruedInterest = 0.00000000001m };
        await store.InsertBalanceSnapshotAsync(finer, ct);
        await store.InsertBalanceSnapshotAsync(finer with { AccruedInterest = 1m }, ct);
        command.Parameters["id"].Value = finer.SnapshotId;
        (await command.ExecuteScalarAsync(ct)).Should().BeNull("a replay cannot fabricate exact digits for a precision exception");

        await using var exception = new NpgsqlCommand($"""
            select cash_balance, accrued_interest, realized_pnl
            from "{_fixture.Options.Schema}".account_balance_precision_exceptions where snapshot_id=@id
            """, connection);
        exception.Parameters.AddWithValue("id", finer.SnapshotId);
        await using (var reader = await exception.ExecuteReaderAsync(ct))
        {
            (await reader.ReadAsync(ct)).Should().BeTrue();
            reader.GetDecimal(0).Should().Be(finer.CashBalance);
            reader.GetDecimal(1).Should().Be(finer.AccruedInterest!.Value);
            reader.GetDecimal(2).Should().Be(finer.RealizedPnl!.Value);
            (await reader.ReadAsync(ct)).Should().BeFalse();
        }

        var overflow = snapshot with { SnapshotId = Guid.NewGuid(), CashBalance = 999999999999999999.9999995000m };
        var failure = await Assert.ThrowsAsync<PostgresException>(() => store.InsertBalanceSnapshotAsync(overflow, ct));
        failure.SqlState.Should().Be(PostgresErrorCodes.NumericValueOutOfRange);
        command.Parameters["id"].Value = overflow.SnapshotId;
        (await command.ExecuteScalarAsync(ct)).Should().BeNull();
        (await store.GetBalanceHistoryAsync(account.AccountId, null, null, ct)).Should().HaveCount(2);
    }
}
