using FluentAssertions;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Services;
using Meridian.Tests.Storage;
using Meridian.TestSupport;
using Npgsql;

namespace Meridian.Tests.Strategies;

public sealed partial class PostgresReconciliationBreakQueueStoreContractTests
{
    [LedgerDatabaseFact]
    public async Task FailedFinalWrite_RollsBackCaseAuditAndReceipt_RetrySurvivesLostAcknowledgement()
    {
        var first = OpenRepository();
        var item = CreateItem("rollback-command");
        await first.CreateIfMissingAsync(Scope, item);
        var prior = (await first.GetByIdAsync(Scope, item.BreakId))!;
        var audit = await first.GetAuditHistoryAsync(Scope, item.BreakId);
        var command = Assign(item.BreakId, "recover-command", prior.Version, "bob");

        await FailFinalWriteAsync(async () =>
        {
            var failure = await first.ApplyCaseworkCommandAsync(Scope, command);
            failure.Status.Should().Be(ReconciliationBreakQueueTransitionStatus.Failed);
            failure.ErrorCode.Should().Be(ReconciliationBreakQueueTransitionErrorCode.PersistenceFailed);
            failure.Item.Should().BeEquivalentTo(prior);
            return failure.Outcome;
        });
        (await first.GetByIdAsync(Scope, item.BreakId)).Should().BeEquivalentTo(prior);
        (await first.GetAuditHistoryAsync(Scope, item.BreakId)).Should().BeEquivalentTo(audit);

        var recovery = OpenRepository();
        (await recovery.GetByIdAsync(Scope, item.BreakId)).Should().BeEquivalentTo(prior);
        (await recovery.GetAuditHistoryAsync(Scope, item.BreakId)).Should().BeEquivalentTo(audit);
        (await CountReceiptsAsync()).Should().Be(0);

        var applied = await recovery.ApplyCaseworkCommandAsync(Scope, command);
        applied.Status.Should().Be(ReconciliationBreakQueueTransitionStatus.Success);
        var committed = await recovery.GetAuditHistoryAsync(Scope, item.BreakId);
        committed.Should().HaveCount(audit.Count + 1);
        committed.Should().ContainSingle(entry => entry.EventType == "Assigned" && entry.CommandId == command.CommandId);
        (await CountReceiptsAsync()).Should().Be(1);

        // Lose the client acknowledgement, reopen and submit exactly the same command.
        var replay = await OpenRepository().ApplyCaseworkCommandAsync(Scope, command);
        replay.Status.Should().Be(ReconciliationBreakQueueTransitionStatus.Success);
        replay.Outcome.Should().BeEquivalentTo(applied.Outcome);
        replay.Item!.AssignedTo.Should().Be("bob");
        replay.Item.Version.Should().Be(applied.Item!.Version);
        var reader = OpenRepository();
        var history = await reader.GetAuditHistoryAsync(Scope, item.BreakId);
        var replayAudit = history.Should().ContainSingle(entry => entry.EventType == "CaseworkReplayAccepted").Which;
        replayAudit.CommandId.Should().Be(command.CommandId);
        replayAudit.Actor.Should().Be(command.Actor);
        replayAudit.PreviousStatus.Should().Be(replayAudit.NewStatus);
        replayAudit.PreviousLifecycleState.Should().Be(replayAudit.NewLifecycleState);
        history.Where(entry => entry.EventType != "CaseworkReplayAccepted").Should().BeEquivalentTo(committed);
        (await reader.GetByIdAsync(Scope, item.BreakId)).Should().BeEquivalentTo(applied.Item);
        (await CountReceiptsAsync()).Should().Be(1);
    }

    [LedgerDatabaseFact]
    public async Task FailedBulkCommit_RollsBackBothCasesResultAndIdempotencyKey()
    {
        var repo = OpenRepository();
        var a = CreateItem("rollback-a");
        var b = CreateItem("rollback-b");
        await repo.CreateIfMissingAsync(Scope, a);
        await repo.CreateIfMissingAsync(Scope, b);
        var ids = new[] { a.BreakId, b.BreakId };
        var versions = new Dictionary<string, long>();
        var before = new Dictionary<string, int>();
        foreach (var id in ids)
        {
            versions[id] = (await repo.GetByIdAsync(Scope, id))!.Version;
            before[id] = (await repo.GetAuditHistoryAsync(Scope, id)).Count;
        }
        var request = new ReconciliationBulkCaseworkRequest(
            ids, ReconciliationCaseworkAction.Assign, "alice", "recover-bulk", "recover-bulk",
            "contract-test", "recover-bulk", DryRun: false, AllowPartialSuccess: false, Assignee: "bob")
        {
            ExpectedVersions = versions
        };

        await FailFinalWriteAsync(async () =>
        {
            var failure = await repo.ApplyBulkCaseworkAsync(Scope, request);
            failure.SucceededCount.Should().Be(0);
            failure.FailedCount.Should().Be(ids.Length);
            failure.Results.Should().HaveCount(ids.Length).And.OnlyContain(result => !result.Succeeded);
            return failure.Outcome;
        });
        foreach (var id in ids)
            (await repo.GetByIdAsync(Scope, id))!.Version.Should().Be(versions[id]);

        var reopened = OpenRepository();
        (await CountReceiptsAsync()).Should().Be(0);
        foreach (var id in ids)
        {
            var retained = await reopened.GetByIdAsync(Scope, id);
            retained!.AssignedTo.Should().BeNull();
            retained.Version.Should().Be(versions[id]);
            (await reopened.GetAuditHistoryAsync(Scope, id)).Should().HaveCount(before[id]);
        }
        var retried = await reopened.ApplyBulkCaseworkAsync(Scope, request);
        retried.SucceededCount.Should().Be(2);
        var receipts = await CountReceiptsAsync();
        receipts.Should().BeGreaterThanOrEqualTo(3);
        var committed = new Dictionary<string, long>();
        foreach (var id in ids)
        {
            committed[id] = (await reopened.GetByIdAsync(Scope, id))!.Version;
            before[id] = (await reopened.GetAuditHistoryAsync(Scope, id)).Count;
        }
        var replay = await OpenRepository().ApplyBulkCaseworkAsync(Scope, request);
        replay.BulkActionId.Should().Be(retried.BulkActionId);
        (await CountReceiptsAsync()).Should().Be(receipts);
        var reader = OpenRepository();
        foreach (var id in ids)
        {
            var retained = await reader.GetByIdAsync(Scope, id);
            retained!.AssignedTo.Should().Be("bob");
            retained.Version.Should().Be(committed[id]);
            (await reader.GetAuditHistoryAsync(Scope, id)).Should().HaveCount(before[id]);
        }
    }

    private async Task FailFinalWriteAsync(Func<Task<VerifiedOperationOutcome>> mutate)
    {
        // Only the generated schema for this test is touched. The queue head UPDATE is the
        // final batch command, after case, audit and receipt writes in the same transaction.
        await using var connection = new NpgsqlConnection(_options!.ConnectionString);
        await connection.OpenAsync();
        var table = $"{TestSchema()}.reconciliation_break_queue_state";
        await using var current = new NpgsqlCommand($"SELECT revision FROM {table} WHERE state_id = 1", connection);
        var revision = Convert.ToInt64(await current.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
        revision.Should().BePositive();
        const string name = "reject_test_revision";
        await using var deny = new NpgsqlCommand($"ALTER TABLE {table} ADD CONSTRAINT {name} CHECK (revision <= {revision})", connection);
        await deny.ExecuteNonQueryAsync();
        try
        {
            // The queue converts a failed write to a terminal receipt.
            // Distinguish an actual server write failure from a preflight rejection.
            var outcome = await mutate();
            outcome.State.Should().Be(OperationTerminalState.Failed);
            outcome.Issues.Should().ContainSingle(issue => issue.ExceptionType == typeof(PostgresException).FullName);
            VerifiedOperationOutcomeValidator.Validate(outcome).Should().BeEmpty();
            (await current.ExecuteScalarAsync()).Should().Be(revision);
        }
        finally
        {
            await using var restore = new NpgsqlCommand($"ALTER TABLE {table} DROP CONSTRAINT {name}", connection);
            await restore.ExecuteNonQueryAsync();
        }
    }

    private string TestSchema()
    {
        using var builder = new NpgsqlCommandBuilder();
        return builder.QuoteIdentifier(_options!.Schema);
    }

    private async Task<long> CountReceiptsAsync()
    {
        await using var connection = new NpgsqlConnection(_options!.ConnectionString);
        await connection.OpenAsync();
        var schema = TestSchema();
        await using var count = new NpgsqlCommand($"""
            SELECT (SELECT count(*) FROM {schema}.reconciliation_break_command_receipts)
                 + (SELECT count(*) FROM {schema}.reconciliation_break_bulk_results)
                 + (SELECT count(*) FROM {schema}.reconciliation_break_bulk_receipts)
                 + (SELECT count(*) FROM {schema}.reconciliation_break_bulk_idempotency)
            """, connection);
        return (long)(await count.ExecuteScalarAsync())!;
    }
}
