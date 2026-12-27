using System.Diagnostics;
using FluentAssertions;
using Meridian.Storage.DirectLending;
using Npgsql;
using Xunit.Abstractions;

namespace Meridian.DirectLending.Tests;

[Trait("Category", "Integration")]
public sealed class OutboxStorageRecoveryTests(ITestOutputHelper output)
{
    [DirectLendingDatabaseFact]
    public async Task StorageRecovery_AbandonedClaimsAreRedeliveredOnlyAfterExpiry()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync()
            ?? throw new InvalidOperationException("PostgreSQL fixture unavailable");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        await using var observer = new NpgsqlConnection(db.ConnectionString);
        await observer.OpenAsync(ct);
        await using var sql = observer.CreateCommand();
        const int count = 16;
        var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
        sql.CommandText = $"""
            insert into {db.Schema}.outbox_message
                (outbox_message_id, topic, message_key, payload, occurred_at, visible_after)
            select id, 'storage.test', id::text, jsonb_build_object('id', id), now(), now()
            from unnest(@ids) as t(id)
            """;
        sql.Parameters.AddWithValue("ids", ids);
        (await sql.ExecuteNonQueryAsync(ct)).Should().Be(count);

        // Worker exits after the claim transaction commits, before any acknowledgement.
        var abandoned = await db.Store.GetPendingOutboxMessagesAsync(count, ct);
        abandoned.Select(m => m.OutboxMessageId).Should().BeEquivalentTo(ids);
        var replacement = new PostgresDirectLendingStateStore(db.Options);
        (await replacement.GetPendingOutboxMessagesAsync(count, ct)).Should().BeEmpty();

        // Advance only these live leases, without sleeping through the five-minute timeout.
        sql.CommandText = $"""
            update {db.Schema}.outbox_message set visible_after = now() - interval '1 second'
            where outbox_message_id = any(@ids) and processed_at is null and visible_after > now()
            """;
        (await sql.ExecuteNonQueryAsync(ct)).Should().Be(count);
        var recovery = Stopwatch.StartNew();
        var recovered = await replacement.GetPendingOutboxMessagesAsync(count, ct);
        foreach (var message in recovered)
            await replacement.MarkOutboxProcessedAsync(message.OutboxMessageId, ct);

        sql.CommandText = $"""
            select count(*) from {db.Schema}.outbox_message
            where outbox_message_id = any(@ids) and processed_at is not null and error_count = 0
            """;
        var acknowledged = await sql.ExecuteScalarAsync(ct);
        recovery.Stop();
        acknowledged.Should().Be((long)count);
        recovered.Should().BeEquivalentTo(abandoned, options => options.Excluding(m => m.VisibleAfter));
        recovered.Should().OnlyContain(m => m.ErrorCount == 0 && m.LastError == null);

        output.WriteLine($"outbox claims={count} redeliveries={recovered.Count} reason=worker_lost_before_ack " +
            $"lease_expiry=simulated acknowledged={count} recovery_ms={recovery.Elapsed.TotalMilliseconds:F3}");
    }

    [DirectLendingDatabaseFact]
    public async Task PermanentFailures_WaitLongerEachTimeAndNeverHoldUpNewerMessages()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync()
            ?? throw new InvalidOperationException("PostgreSQL fixture unavailable");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        await using var observer = new NpgsqlConnection(db.ConnectionString);
        await observer.OpenAsync(ct);
        await using var sql = observer.CreateCommand();
        var poison = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
        var newer = Guid.NewGuid();
        sql.CommandText = $"""
            insert into {db.Schema}.outbox_message
                (outbox_message_id, topic, message_key, payload, occurred_at, visible_after)
            select id, 'storage.test', id::text, jsonb_build_object(), now() - interval '2 days', now() - interval '1 second'
            from unnest(@poison) as t(id)
            union all
            select @newer, 'storage.test', @newer::text, jsonb_build_object(), now(), now() - interval '1 minute'
            """;
        sql.Parameters.AddWithValue("poison", poison);
        sql.Parameters.AddWithValue("newer", newer);
        (await sql.ExecuteNonQueryAsync(ct)).Should().Be(5);

        // A batch smaller than the number of permanent failures: the older ones used to fill it every time.
        (await db.Store.GetPendingOutboxMessagesAsync(1, ct)).Should().ContainSingle()
            .Which.OutboxMessageId.Should().Be(newer);

        sql.CommandText = $"select extract(epoch from visible_after - now())::double precision from {db.Schema}.outbox_message where outbox_message_id = @one";
        sql.Parameters.AddWithValue("one", poison[0]);
        var delays = new List<double>();
        for (var attempt = 0; attempt < 12; attempt++)
        {
            await db.Store.MarkOutboxFailedAsync(poison[0], "permanent", ct);
            delays.Add((double)(await sql.ExecuteScalarAsync(ct))!);
        }

        double[] expected = [30, 60, 120, 240, 480, 960, 1920, 3600, 3600, 3600, 3600, 3600];
        for (var i = 0; i < expected.Length; i++)
            delays[i].Should().BeApproximately(expected[i], 10, $"of the delay after failure {i + 1}");
        sql.CommandText = $"select error_count = 12 and processed_at is null from {db.Schema}.outbox_message where outbox_message_id = @one";
        (await sql.ExecuteScalarAsync(ct)).Should().Be(true, "the work is kept and still retried");
    }
}
