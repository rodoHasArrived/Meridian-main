using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.Ledger;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Meridian.Storage.SecurityMaster;
using Npgsql;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// Review A4 / P4: one change record per economic event, written in the event's transaction, claimed
/// with SKIP LOCKED. A change whose transaction commits AFTER a later-sequenced one is still
/// delivered, which a <c>global_sequence &gt; cursor</c> reader would have skipped.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SecurityMasterChangeOutboxPostgresTests : IClassFixture<SecurityMasterDatabaseFixture>
{
    private readonly SecurityMasterDatabaseFixture _fixture;

    public SecurityMasterChangeOutboxPostgresTests(SecurityMasterDatabaseFixture fixture)
    {
        _fixture = fixture;
    }

    [SecurityMasterDatabaseFact]
    public async Task FailedOldDeliveryDoesNotStarveFreshChangesInASingleSlotBatch()
    {
        var outbox = new PostgresSecurityMasterChangeOutbox(_fixture.Options);
        await using var connection = new NpgsqlConnection(_fixture.Options.ConnectionString);
        await connection.OpenAsync();
        async Task<Guid> InsertAsync()
        {
            var id = Guid.NewGuid();
            await using var transaction = await connection.BeginTransactionAsync();
            await PostgresSecurityMasterChangeOutbox.InsertAsync(connection, transaction, _fixture.Options.Schema,
                Envelope(id, 1), CancellationToken.None);
            await transaction.CommitAsync();
            return id;
        }

        var old = await InsertAsync();
        var leased = (await ClaimAllAsync(outbox, "interrupted")).Single(row => row.SecurityId == old);
        await using var expire = connection.CreateCommand();
        expire.CommandText = $"""
            update {_fixture.Options.Schema}.security_master_change_outbox
            set claimed_at = now() - interval '6 minutes'
            where change_id = @id;
            """;
        expire.Parameters.AddWithValue("id", leased.ChangeId);
        await expire.ExecuteNonQueryAsync();
        var fresh = await InsertAsync();
        var batch = await outbox.ClaimAsync("next", 1, TimeSpan.FromMinutes(5));
        batch.Should().ContainSingle().Which.SecurityId.Should().Be(fresh);
        (await ClaimAllAsync(outbox, "retry")).Should().Contain(row => row.SecurityId == old);
    }

    [SecurityMasterDatabaseFact]
    public async Task InterruptedDelivery_RetainsDecisionChecksLeaseAndDoesNotDuplicateTheCase()
    {
        var outbox = new PostgresSecurityMasterChangeOutbox(_fixture.Options);
        var securityId = Guid.NewGuid();
        var cases = new PostgresSecurityMasterExceptionCaseStore(_fixture.Options);
        await using var connection = new NpgsqlConnection(_fixture.Options.ConnectionString);
        await connection.OpenAsync();
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await PostgresSecurityMasterChangeOutbox.InsertAsync(connection, transaction, _fixture.Options.Schema,
                Envelope(securityId, 2), CancellationToken.None);
            await transaction.CommitAsync();
        }

        var consumer = $"before-crash-{Guid.NewGuid():N}";
        var change = (await ClaimAllAsync(outbox, consumer)).Single(row => row.SecurityId == securityId);
        var json = JsonSerializer.Serialize(new { changeId = change.ChangeId, restatementRequired = true });
        (await outbox.SaveClaimedDecisionAsync("other-worker", change.ChangeId, json)).Should().BeFalse();
        (await outbox.SaveClaimedDecisionAsync(consumer, change.ChangeId, json)).Should().BeTrue();
        (await outbox.SaveClaimedDecisionAsync(consumer, change.ChangeId, json)).Should().BeFalse();
        var resolver = Substitute.For<IPeriodAwareRestatementResolver>();
        var dispatcher = new SecurityMasterChangeDispatcher(outbox, Substitute.For<ISecurityMasterEventStore>(),
            Substitute.For<ILedgerJournalStore>(), resolver, cases, NullLogger<SecurityMasterChangeDispatcher>.Instance);

        async Task<SecurityMasterExceptionCase> RecoverAsync()
        {
            // Simulate a process loss first after the decision, then after case insertion.
            await using var expire = connection.CreateCommand();
            expire.CommandText = $"""
                update {_fixture.Options.Schema}.security_master_change_outbox
                set claimed_at = now() - interval '6 minutes', processed_at = null
                where change_id = @id;
                """;
            expire.Parameters.AddWithValue("id", change.ChangeId);
            await expire.ExecuteNonQueryAsync();
            await dispatcher.DispatchAsync();
            var item = (await outbox.ListAsync(securityId)).Single();
            item.ProcessedAt.Should().NotBeNull();
            return (await cases.FindEventsAsync(securityId, SecurityMasterChangeDispatcher.Category, [change.ChangeId])).Single();
        }

        var first = await RecoverAsync();
        (await RecoverAsync()).Should().BeEquivalentTo(first);
        (await cases.ReviewRestatementAsync(first.CaseId, "reviewer", "Impact reviewed in case 42")).Should().BeTrue();
        (await cases.ReviewRestatementAsync(first.CaseId, "other", "overwrite")).Should().BeFalse();
        var retained = await RecoverAsync();
        retained.CaseId.Should().Be(first.CaseId);
        retained.Status.Should().Be(SecurityMasterExceptionCaseStatus.Closed);
        retained.ClosedReason.Should().Contain("reviewer").And.Contain("case 42");
        await resolver.DidNotReceiveWithAnyArgs().ResolveAsync(default!, default);
        (await outbox.MarkProcessedAsync(consumer, [change.ChangeId])).Should().Be(0);
    }

    [SecurityMasterDatabaseFact]
    public async Task LateCommittingLowerSequence_IsStillDelivered()
    {
        var outbox = new PostgresSecurityMasterChangeOutbox(_fixture.Options);
        var consumer = $"consumer-{Guid.NewGuid():N}";
        var early = Guid.NewGuid();
        var late = Guid.NewGuid();

        // Transaction A takes the LOWER change sequence position first but commits last.
        await using var connectionA = new NpgsqlConnection(_fixture.Options.ConnectionString);
        await connectionA.OpenAsync();
        await using var transactionA = await connectionA.BeginTransactionAsync();
        await PostgresSecurityMasterChangeOutbox.InsertAsync(connectionA, transactionA, _fixture.Options.Schema, Envelope(late, 1), CancellationToken.None);

        await using (var connectionB = new NpgsqlConnection(_fixture.Options.ConnectionString))
        {
            await connectionB.OpenAsync();
            await using var transactionB = await connectionB.BeginTransactionAsync();
            await PostgresSecurityMasterChangeOutbox.InsertAsync(connectionB, transactionB, _fixture.Options.Schema, Envelope(early, 1), CancellationToken.None);
            await transactionB.CommitAsync();
        }

        var firstPass = await ClaimAllAsync(outbox, consumer);
        firstPass.Should().Contain(change => change.SecurityId == early);
        firstPass.Should().NotContain(change => change.SecurityId == late, "an uncommitted change is not yet visible");
        await outbox.MarkProcessedAsync(consumer, firstPass.Select(static change => change.ChangeId).ToArray());

        await transactionA.CommitAsync();

        var secondPass = await ClaimAllAsync(outbox, consumer);
        secondPass.Should().Contain(change => change.SecurityId == late,
            "the late-committing change is delivered once it commits, unlike a sequence cursor that already moved past it");
    }

    [SecurityMasterDatabaseFact]
    public async Task ConcurrentConsumers_NeverClaimTheSameChange()
    {
        var outbox = new PostgresSecurityMasterChangeOutbox(_fixture.Options);
        await using (var connection = new NpgsqlConnection(_fixture.Options.ConnectionString))
        {
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            for (var i = 0; i < 20; i++)
            {
                await PostgresSecurityMasterChangeOutbox.InsertAsync(connection, transaction, _fixture.Options.Schema, Envelope(Guid.NewGuid(), 1), CancellationToken.None);
            }

            await transaction.CommitAsync();
        }

        var claims = await Task.WhenAll(Enumerable.Range(0, 4).Select(index =>
            outbox.ClaimAsync($"parallel-{index}-{Guid.NewGuid():N}", 50, TimeSpan.FromMinutes(5))));

        var claimed = claims.SelectMany(static batch => batch).Select(static change => change.ChangeId).ToArray();
        claimed.Should().OnlyHaveUniqueItems();
    }

    [SecurityMasterDatabaseFact]
    public async Task RestatementDecision_IsPersistedOnTheChangeRecord()
    {
        var outbox = new PostgresSecurityMasterChangeOutbox(_fixture.Options);
        var securityId = Guid.NewGuid();
        await using (var connection = new NpgsqlConnection(_fixture.Options.ConnectionString))
        {
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await PostgresSecurityMasterChangeOutbox.InsertAsync(connection, transaction, _fixture.Options.Schema, Envelope(securityId, 2), CancellationToken.None);
            await transaction.CommitAsync();
        }

        (await outbox.RecordRestatementDecisionAsync(securityId, 2, """{"restatementRequired":true}""")).Should().BeTrue();

        var record = (await outbox.ListAsync(securityId)).Single();
        using var decision = JsonDocument.Parse(record.RestatementDecisionJson!);
        decision.RootElement.GetProperty("restatementRequired").GetBoolean().Should().BeTrue();
    }

    [SecurityMasterDatabaseFact]
    public async Task GovernedMerge_HoldsClaimUntilOwnerDecisionAndRefusesRewrites()
    {
        var outbox = new PostgresSecurityMasterChangeOutbox(_fixture.Options);
        var securityId = Guid.NewGuid();
        var revision = Guid.NewGuid();
        var consumer = $"routing-{Guid.NewGuid():N}";
        await InsertGovernedChangeAsync(securityId, revision);

        (await ClaimAllAsync(outbox, consumer)).Should().NotContain(row => row.SecurityId == securityId);
        var decision = JsonSerializer.Serialize(new { revisionId = revision, restatementRequired = true });
        var wrongRevision = JsonSerializer.Serialize(new { revisionId = Guid.NewGuid(), restatementRequired = true });
        (await outbox.RecordRestatementDecisionAsync(securityId, 2, wrongRevision)).Should().BeFalse();
        (await outbox.RecordRestatementDecisionAsync(securityId, 2, decision)).Should().BeTrue();
        var change = (await ClaimAllAsync(outbox, consumer)).Single(row => row.SecurityId == securityId);
        change.RestatementDecisionJson.Should().Contain(revision.ToString());
        (await outbox.MarkProcessedAsync(consumer, [change.ChangeId])).Should().Be(1);

        (await outbox.RecordRestatementDecisionAsync(securityId, 2, decision)).Should().BeTrue("a retry of the original decision is idempotent");
        (await outbox.RecordRestatementDecisionAsync(securityId, 2, wrongRevision)).Should().BeFalse();
        var conflicting = JsonSerializer.Serialize(new { revisionId = revision, restatementRequired = false });
        (await outbox.RecordRestatementDecisionAsync(securityId, 2, conflicting)).Should().BeFalse();
        (await outbox.ListAsync(securityId)).Single().RestatementDecisionJson.Should().Be(change.RestatementDecisionJson);
    }

    [SecurityMasterDatabaseFact]
    public async Task PreparedRouting_CannotBeReplacedOrClaimedBeforeFinalization()
    {
        var outbox = new PostgresSecurityMasterChangeOutbox(_fixture.Options);
        var security = Guid.NewGuid();
        var revision = Guid.NewGuid();
        await InsertGovernedChangeAsync(security, revision);
        var prepared = JsonSerializer.Serialize(new { revisionId = revision, restatementRequired = true, candidates = Array.Empty<Guid>() });
        var different = JsonSerializer.Serialize(new { revisionId = revision, restatementRequired = false });
        var final = JsonSerializer.Serialize(new { revisionId = revision, restatementRequired = true });

        (await outbox.PrepareAsync(security, 2, prepared, default)).Should().BeTrue();
        (await outbox.PrepareAsync(security, 2, prepared, default)).Should().BeTrue();
        (await outbox.PrepareAsync(security, 2, different, default)).Should().BeFalse();
        (await outbox.RecordRestatementDecisionAsync(security, 2, different)).Should().BeFalse();
        (await ClaimAllAsync(outbox, $"pending-{Guid.NewGuid():N}")).Should().NotContain(r => r.SecurityId == security);
        (await outbox.RecordRestatementDecisionAsync(security, 2, final)).Should().BeTrue();
        (await outbox.FindPreparedAsync(security, revision, default)).Should().BeNull();
        (await outbox.PrepareAsync(security, 2, different, default)).Should().BeFalse();
    }

    [SecurityMasterDatabaseFact]
    public async Task Decision_JoinsUncommittedAppendAndRollsBackWithPublication()
    {
        var outbox = new PostgresSecurityMasterChangeOutbox(_fixture.Options);
        var securityId = Guid.NewGuid();
        var revision = Guid.NewGuid();
        var decision = JsonSerializer.Serialize(new { revisionId = revision, restatementRequired = false });

        async Task<bool> Publish(bool interrupt)
        {
            await InsertGovernedChangeAsync(securityId, revision);
            (await outbox.RecordRestatementDecisionAsync(securityId, 2, decision)).Should().BeTrue();
            if (interrupt)
                throw new InvalidOperationException("transition interrupted");
            return true;
        }

        var fail = () => PostgresSecurityMasterMutation.ExecuteAsync(_fixture.Options, securityId, () => Publish(true));
        await fail.Should().ThrowAsync<InvalidOperationException>().WithMessage("transition interrupted");
        (await outbox.ListAsync(securityId)).Should().BeEmpty();
        await PostgresSecurityMasterMutation.ExecuteAsync(_fixture.Options, securityId, () => Publish(false));
        (await outbox.ListAsync(securityId)).Single().RestatementDecisionJson.Should().Contain(revision.ToString());
    }

    private async Task InsertGovernedChangeAsync(Guid securityId, Guid revision)
    {
        var envelope = Envelope(securityId, 2) with { Metadata = JsonSerializer.SerializeToElement(new { approvedRevisionId = revision }) };
        await PostgresSecurityMasterMutation.ExecuteAsync(_fixture.Options, securityId, async () =>
        {
            await using var lease = await PostgresSecurityMasterMutation.OpenConnectionAsync(_fixture.Options, CancellationToken.None);
            await PostgresSecurityMasterChangeOutbox.InsertAsync(lease.Connection, lease.Transaction!, _fixture.Options.Schema, envelope, CancellationToken.None);
            return true;
        });
    }

    private static async Task<IReadOnlyList<SecurityMasterChangeRecord>> ClaimAllAsync(ISecurityMasterChangeOutbox outbox, string consumer)
        => await outbox.ClaimAsync(consumer, 10_000, TimeSpan.FromMinutes(5));

    private static SecurityMasterEventEnvelope Envelope(Guid securityId, long version)
        => new(
            null,
            securityId,
            version,
            "TermsAmended",
            DateTimeOffset.UtcNow,
            "outbox-test",
            null,
            null,
            JsonSerializer.SerializeToElement(new { }),
            JsonSerializer.SerializeToElement(new { }));
}
