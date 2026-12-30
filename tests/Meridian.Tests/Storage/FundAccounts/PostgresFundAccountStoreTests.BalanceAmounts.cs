using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.Storage.FundAccounts;
using Npgsql;

namespace Meridian.Tests.Storage.FundAccounts;

public sealed partial class PostgresFundAccountStoreTests
{
    [FundAccountDatabaseFact]
    public async Task BalanceAmounts_RoundTripOnlyTheWinningExactObservation_RejectScaleAndOverflow()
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
        retained.Should().BeEquivalentTo(snapshot);
        (await store.GetBalanceHistoryAsync(account.AccountId, snapshot.AsOfDate, snapshot.AsOfDate, ct))
            .Should().ContainSingle().Which.Should().BeEquivalentTo(snapshot);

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

        const decimal fine = 0.00000000001m;
        foreach (var input in new[]
        {
            snapshot with { CashBalance = fine },
            snapshot with { SecuritiesMarketValue = -fine },
            snapshot with { AccruedInterest = fine },
            snapshot with { PendingSettlement = -fine },
            snapshot with { UnrealizedPnl = fine },
            snapshot with { RealizedPnl = -fine }
        })
        {
            var invalid = input with { SnapshotId = Guid.NewGuid() };
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.InsertBalanceSnapshotAsync(invalid, ct));
            command.Parameters["id"].Value = invalid.SnapshotId;
            (await command.ExecuteScalarAsync(ct)).Should().BeNull();
        }

        var overflow = snapshot with { SnapshotId = Guid.NewGuid(), CashBalance = 999999999999999999.9999995000m };
        var failure = await Assert.ThrowsAsync<PostgresException>(() => store.InsertBalanceSnapshotAsync(overflow, ct));
        failure.SqlState.Should().Be(PostgresErrorCodes.NumericValueOutOfRange);
        command.Parameters["id"].Value = overflow.SnapshotId;
        (await command.ExecuteScalarAsync(ct)).Should().BeNull();
        (await store.GetBalanceHistoryAsync(account.AccountId, null, null, ct)).Should().ContainSingle();
    }

    [FundAccountDatabaseFact]
    public async Task BalanceAmounts_CaptureOnlyHistoryStaysAtSixPlaces_EvenAfterRetryAndBackfill()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        var store = CreateStore();
        var account = MakeAccount();
        await store.UpsertAccountAsync(account, ct);
        var schema = _fixture.Options.Schema;
        var older = Guid.NewGuid();
        var captured = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 5, 25, 20, 0, 0, TimeSpan.Zero);
        await using var db = new NpgsqlConnection(_fixture.Options.ConnectionString);
        await db.OpenAsync(ct);
        await using var seed = new NpgsqlCommand($"""
            insert into "{schema}".account_balance_snapshot
                (snapshot_id, account_id, as_of_date, currency, cash_balance, source)
            values (@older, @account, '2026-05-22', 'USD', 10.1234567, 'prior'),
                   (@captured, @account, '2026-05-23', 'USD', 10.000000001, 'capture');
            insert into "{schema}".account_balance_snapshot_amounts(snapshot_id, cash_balance)
                values (@captured, 10.000000001);
            """, db);
        seed.Parameters.AddWithValue("older", older);
        seed.Parameters.AddWithValue("captured", captured);
        seed.Parameters.AddWithValue("account", account.AccountId);
        await seed.ExecuteNonQueryAsync(ct);
        var current = new AccountBalanceSnapshotDto(Guid.NewGuid(), account.AccountId, account.FundId,
            new DateOnly(2026, 5, 25), "USD", 11.0000000001m, null,
            2.123456789100m, null, "fixture", now, null);
        await store.InsertBalanceSnapshotAsync(current with { SnapshotId = older }, ct);
        (await store.GetLatestBalanceSnapshotAsync(account.AccountId, ct))!.CashBalance.Should().Be(10m);
        await using var backfill = new NpgsqlCommand(
            $"""select * from "{schema}".backfill_balance_snapshot_amounts(null, 500)""", db);
        await backfill.ExecuteNonQueryAsync(ct);
        await store.InsertBalanceSnapshotAsync(current, ct);
        var history = await store.GetBalanceHistoryAsync(account.AccountId, null, null, ct);
        history.Select(x => x.CashBalance).Should().Equal(11.0000000001m, 10m, 10.123457m);
        history[0].AccruedInterest.Should().Be(2.1234567891m);
        history[1].SnapshotId.Should().Be(captured);
        history[2].SnapshotId.Should().Be(older);
    }

    [FundAccountDatabaseFact]
    public async Task BalanceAmounts_ReplayOfAnOverScaleCapture_RequiresTheSameOwnerIdentityAndValues()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        var store = CreateStore();
        var account = MakeAccount();
        var other = MakeAccount();
        await store.UpsertAccountAsync(account, ct);
        await store.UpsertAccountAsync(other, ct);
        var schema = _fixture.Options.Schema;
        var historical = new AccountBalanceSnapshotDto(Guid.NewGuid(), account.AccountId, account.FundId,
            new DateOnly(2026, 4, 1), "USD", 2.50000000001m, null, -0.00000000001m, null, "capture",
            new DateTimeOffset(2026, 4, 1, 12, 0, 0, TimeSpan.Zero), null);
        await using var connection = new NpgsqlConnection(_fixture.Options.ConnectionString);
        await connection.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand($"""
            insert into "{schema}".account_balance_snapshot
                (snapshot_id,account_id,fund_id,as_of_date,currency,cash_balance,accrued_interest,source,recorded_at)
            values (@id,@account,@fund,'2026-04-01','USD',2.5,0,'capture',@recorded);
            insert into "{schema}".account_balance_precision_exceptions
                (snapshot_id,cash_balance,accrued_interest) values (@id,2.50000000001,-0.00000000001);
            """, connection);
        cmd.Parameters.AddWithValue("id", historical.SnapshotId);
        cmd.Parameters.AddWithValue("account", historical.AccountId);
        cmd.Parameters.AddWithValue("fund", historical.FundId!.Value);
        cmd.Parameters.AddWithValue("recorded", historical.RecordedAt);
        await cmd.ExecuteNonQueryAsync(ct);

        await store.InsertBalanceSnapshotAsync(historical, ct);
        foreach (var different in new[]
        {
            historical with { AccountId = other.AccountId },
            historical with { SnapshotId = Guid.NewGuid() },
            historical with { ExternalReference = "changed" },
            historical with { CashBalance = 2.50000000002m }
        })
        {
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.InsertBalanceSnapshotAsync(different, ct));
        }

        var history = await store.GetBalanceHistoryAsync(account.AccountId, null, null, ct);
        history.Should().ContainSingle().Which.CashBalance.Should().Be(2.5m);
        history[0].AccruedInterest.Should().Be(0m);
        cmd.CommandText = $"""
            select count(*) from "{schema}".account_balance_snapshot_amounts where snapshot_id = @id
            """;
        (await cmd.ExecuteScalarAsync(ct)).Should().Be(0L);
    }
}
