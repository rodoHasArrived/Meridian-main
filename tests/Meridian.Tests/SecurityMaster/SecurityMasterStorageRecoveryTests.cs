using System.Diagnostics;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Application.SecurityMaster.Rebuild;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit.Abstractions;
using static Meridian.Tests.SecurityMaster.SecurityMasterPostgresProjectionNotificationTests;

namespace Meridian.Tests.SecurityMaster;

[Trait("Category", "Integration")]
public sealed class SecurityMasterStorageRecoveryTests(SecurityMasterDatabaseFixture fixture, ITestOutputHelper output)
    : IClassFixture<SecurityMasterDatabaseFixture>
{
    private const int Writers = 4;
    private const string Checkpoint = "security_master_cache";

    private sealed record Revision(int Number, string Value, string Actor, DateTimeOffset RecordedAt);

    [SecurityMasterDatabaseFact]
    public async Task StorageRecovery_ConcurrentCorrectionsSurviveReconnectAndInterruptedRebuild()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        var security = Guid.NewGuid();
        var alias = new SecurityAliasDto(Guid.NewGuid(), security, "Ticker", "BASE", null,
            SecurityAliasScope.Operations, null, "seed", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null, true);
        var options = new SecurityMasterOptions
        {
            Schema = fixture.Options.Schema,
            ConnectionString = new NpgsqlConnectionStringBuilder(fixture.Options.ConnectionString)
            {
                ApplicationName = $"storage-{security:N}",
                Pooling = true,
                MinPoolSize = 0,
                MaxPoolSize = Writers
            }.ConnectionString
        };
        var store = new PostgresSecurityMasterStore(options);
        await store.UpsertProjectionAsync(CreateProjection(security, "LOAD", "Storage test", 1), ct);
        var committed = new List<(string Value, string Actor)>();
        var history = Array.Empty<Revision>();
        var writers = Enumerable.Range(0, Writers).Select(_ => new PostgresSecurityMasterStore(options)).ToArray();
        foreach (var depth in new[] { 16, 64, 256 })
        {
            var samples = new List<double>();
            var before = await WorkAsync(options, ct);
            while (committed.Count < depth)
            {
                var start = committed.Count;
                var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var wave = writers.Select(async (writer, index) =>
                {
                    var change = alias with { AliasValue = $"R{start + index:D4}", CreatedBy = $"writer-{index}" };
                    await gate.Task;
                    var timer = Stopwatch.StartNew();
                    var saved = await writer.UpsertAliasAsync(change, ct);
                    timer.Stop();
                    saved!.AliasValue.Should().Be(change.AliasValue);
                    return (change.AliasValue, change.CreatedBy, timer.Elapsed.TotalMilliseconds);
                }).ToArray();
                gate.SetResult();
                foreach (var result in await Task.WhenAll(wave))
                {
                    committed.Add((result.AliasValue, result.CreatedBy));
                    samples.Add(result.TotalMilliseconds);
                }
            }

            Report("write", depth, samples, before, await WorkAsync(options, ct));
            history = await VerifyHistoryAsync(options, alias, committed, history, ct);
            samples.Clear();
            before = await WorkAsync(options, ct);
            for (var i = 0; i < 60; i++)
            {
                var expected = history[(i % 3) switch { 0 => 0, 1 => depth / 2 - 1, _ => depth - 1 }];
                var timer = Stopwatch.StartNew();
                var result = await store.GetAliasesRecordedAsOfAsync(security, expected.RecordedAt, ct);
                samples.Add(timer.Elapsed.TotalMilliseconds);
                result.Should().ContainSingle().Which.AliasValue.Should().Be(expected.Value);
            }
            Report("as_of", depth, samples, before, await WorkAsync(options, ct));
        }

        await using (var node = await ListeningNode.StartAsync(options, preload: true, reconnectDelay: TimeSpan.FromSeconds(1)))
        {
            node.Cache.Get(security)!.Aliases.Should().ContainSingle().Which.AliasValue.Should().Be(history[^1].Value);
            var listening = node.WaitForNextListenAsync();
            var timer = Stopwatch.StartNew();
            await TerminateListenerBackendsAsync(options);
            var missed = alias with { AliasValue = "MISSED", CreatedBy = "offline" };
            await store.UpsertAliasAsync(missed, ct);
            committed.Add((missed.AliasValue, missed.CreatedBy));
            await listening.WaitAsync(TimeSpan.FromSeconds(30), ct);
            timer.Stop();
            node.Cache.Get(security)!.Aliases.Should().ContainSingle().Which.AliasValue.Should().Be(missed.AliasValue);
            node.HandledPayloads.Should().BeEmpty("the missed commit must arrive through cache resynchronization");
            output.WriteLine($"cache recovery_ms={timer.Elapsed.TotalMilliseconds:F3} reconnect_reason=terminated_backend");
        }

        history = await VerifyHistoryAsync(options, alias, committed, history, ct);
        await InterruptRebuildAsync(options, security, history[^1].Value, ct);
        await VerifyHistoryAsync(options, alias, committed, history, ct);
    }

    private async Task<Revision[]> VerifyHistoryAsync(SecurityMasterOptions options, SecurityAliasDto alias,
        List<(string Value, string Actor)> committed, Revision[] previous, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(options.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            select revision, alias_value, recorded_by, recorded_at, is_retired
            from {options.Schema}.security_alias_revisions
            where security_id = @security and alias_id = @alias order by revision
            """;
        command.Parameters.AddWithValue("security", alias.SecurityId);
        command.Parameters.AddWithValue("alias", alias.AliasId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = new List<Revision>();
        while (await reader.ReadAsync(ct))
        {
            reader.GetBoolean(4).Should().BeFalse();
            rows.Add(new Revision(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetDateTime(3)));
        }

        output.WriteLine($"committed={committed.Count} retained={rows.Count} write_retries=0");
        rows.Select(r => r.Number).Should().Equal(Enumerable.Range(1, committed.Count));
        rows.Select(r => (r.Value, r.Actor)).Order().Should().Equal(committed.Order());
        rows.Take(previous.Length).Should().Equal(previous);
        output.WriteLine("revision_equality=exact lost=0");
        return rows.ToArray();
    }

    private async Task InterruptRebuildAsync(SecurityMasterOptions options, Guid security, string expected, CancellationToken ct)
    {
        var events = new PostgresSecurityMasterEventStore(options, NullLogger<PostgresSecurityMasterEventStore>.Instance);
        var store = new PostgresSecurityMasterStore(options);
        var cache = new SecurityMasterProjectionCache();
        var aggregate = new SecurityMasterAggregateRebuilder(events, new PostgresSecurityMasterSnapshotStore(options));
        var projections = new SecurityMasterProjectionService(store, cache, aggregate, NullLogger<SecurityMasterProjectionService>.Instance);
        var rebuild = new SecurityMasterRebuildOrchestrator(events, store, cache, aggregate, projections,
            options, NullLogger<SecurityMasterRebuildOrchestrator>.Instance);

        // SHARE permits the checkpoint read but blocks the final upsert after projection writes.
        await using var blocker = new NpgsqlConnection(fixture.Options.ConnectionString);
        await blocker.OpenAsync(ct);
        await using var transaction = await blocker.BeginTransactionAsync(ct);
        await using var command = blocker.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"lock table {options.Schema}.projection_checkpoint in share mode";
        await command.ExecuteNonQueryAsync(ct);
        using var interrupt = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var attempt = rebuild.RebuildAsync(interrupt.Token);
        command.CommandText = """
            select exists(select from pg_stat_activity
                where application_name = @name and pg_backend_pid() = any(pg_blocking_pids(pid)))
            """;
        command.Parameters.AddWithValue("name", new NpgsqlConnectionStringBuilder(options.ConnectionString).ApplicationName!);
        while (await command.ExecuteScalarAsync(ct) is not true)
        {
            if (attempt.IsCompleted)
            {
                await attempt;
                Assert.Fail("Rebuild completed without attempting a checkpoint");
            }
            await Task.Delay(10, ct);
        }

        interrupt.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => attempt);
        await transaction.RollbackAsync(ct);
        (await store.GetCheckpointAsync(Checkpoint, ct)).Should().BeNull();
        cache.Count.Should().Be(0);

        var timer = Stopwatch.StartNew();
        await rebuild.RebuildAsync(ct);
        timer.Stop();
        (await store.GetCheckpointAsync(Checkpoint, ct)).Should().Be(await events.GetLatestSequenceAsync(ct));
        cache.Get(security)!.Aliases.Should().ContainSingle().Which.AliasValue.Should().Be(expected);
        (await store.GetProjectionAsync(security, ct))!.Aliases.Should().ContainSingle().Which.AliasValue.Should().Be(expected);
        output.WriteLine($"rebuild recovery_ms={timer.Elapsed.TotalMilliseconds:F3} retries=1 reason=cancelled_before_checkpoint");
    }

    private sealed record Work(long SequentialRows, long IndexFetches, long Inserts);

    private static async Task<Work> WorkAsync(SecurityMasterOptions options, CancellationToken ct)
    {
        // Hold every slot in this test's private pool so all backends flush their own counters.
        var connections = Enumerable.Range(0, Writers).Select(_ => new NpgsqlConnection(options.ConnectionString)).ToArray();
        try
        {
            foreach (var connection in connections)
            {
                await connection.OpenAsync(ct);
                await using var flush = new NpgsqlCommand("select pg_stat_force_next_flush()", connection);
                await flush.ExecuteNonQueryAsync(ct);
            }

            await using var command = connections[0].CreateCommand();
            command.CommandText = """
                select seq_tup_read, coalesce(idx_tup_fetch, 0), n_tup_ins
                from pg_stat_user_tables where schemaname = @schema and relname = 'security_alias_revisions'
                """;
            command.Parameters.AddWithValue("schema", options.Schema);
            await using var reader = await command.ExecuteReaderAsync(ct);
            (await reader.ReadAsync(ct)).Should().BeTrue();
            return new Work(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
        }
        finally
        {
            foreach (var connection in connections)
                await connection.DisposeAsync();
        }
    }

    private void Report(string operation, int depth, List<double> samples, Work before, Work after)
    {
        if (operation == "write")
            (after.Inserts - before.Inserts).Should().Be(samples.Count, "each committed correction must insert one revision");
        else
            (after.SequentialRows - before.SequentialRows + after.IndexFetches - before.IndexFetches)
                .Should().BePositive("historical reads must register database work (enable track_counts)");

        samples.Sort();
        double Percentile(double p) => samples[(int)Math.Ceiling(samples.Count * p) - 1];
        output.WriteLine($"operation={operation} depth={depth} n={samples.Count} p50_ms={Percentile(.50):F3} " +
            $"p95_ms={Percentile(.95):F3} p99_ms={Percentile(.99):F3} seq_rows={after.SequentialRows - before.SequentialRows} " +
            $"index_fetches={after.IndexFetches - before.IndexFetches} inserts={after.Inserts - before.Inserts}");
    }
}
