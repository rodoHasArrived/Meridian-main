using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Services;
using Meridian.Tests.Storage;
using Meridian.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.Strategies;

/// <summary>
/// Behavior every reconciliation break queue store must share: the file store and the PostgreSQL
/// per-break store run the same scenarios, so casework outcomes (including stale-version conflicts
/// and all-or-nothing bulk casework) do not depend on which persistence a host selected.
/// </summary>
public abstract class ReconciliationBreakQueueStoreContractTests
{
    protected static readonly ReconciliationBreakQueueScope Scope = new("tenant-contract", "company-contract");
    private static readonly ReconciliationBreakQueueScope OtherScope = new("tenant-other", "company-contract");

    /// <summary>Opens a repository over the test's store. Each call returns a separate instance
    /// (a separate "host") over the same durable state.</summary>
    protected abstract IReconciliationBreakQueueRepository OpenRepository();

    /// <summary>
    /// Makes the next commit of each listed repository wait until all of them have loaded their state,
    /// so their commits genuinely overlap. Stores that serialize whole mutations do nothing.
    /// </summary>
    protected virtual void RendezvousBeforeNextCommit(params IReconciliationBreakQueueRepository[] repositories)
    {
    }

    protected async Task Create_get_and_scope_isolation_scenario()
    {
        var repo = OpenRepository();
        var item = CreateItem("contract-scoped");
        (await repo.CreateIfMissingAsync(Scope, item)).Should().BeTrue();
        (await repo.CreateIfMissingAsync(Scope, item)).Should().BeFalse("break ids are unique");
        var legacy = CreateItem("contract-legacy") with { TenantId = null, CompanyId = null };
        (await repo.CreateIfMissingAsync(legacy)).Should().BeTrue();

        var reopened = OpenRepository();
        var retained = await reopened.GetByIdAsync(Scope, "CONTRACT-SCOPED");
        retained.Should().NotBeNull("break ids are case-insensitive and survive a new host");
        retained!.BreakId.Should().Be(item.BreakId);
        retained.Variance.Should().Be(item.Variance);
        retained.RecordedAt.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5), "the queue states when it stored the case");
        await reopened.SaveAsync(retained with { RecordedAt = DateTimeOffset.UnixEpoch });
        (await OpenRepository().GetByIdAsync(Scope, item.BreakId))!.RecordedAt.Should().Be(retained.RecordedAt, "a caller cannot change it");
        (await reopened.GetByIdAsync(OtherScope, item.BreakId)).Should().BeNull();
        (await reopened.GetAllAsync(OtherScope)).Should().BeEmpty();
        (await reopened.GetAllAsync(Scope)).Select(static entry => entry.BreakId).Should().Equal(item.BreakId);
        (await reopened.GetByIdAsync(Scope, legacy.BreakId)).Should().BeNull("unscoped legacy cases belong to no scope");
        (await reopened.GetAllAsync()).Select(static entry => entry.BreakId)
            .Should().BeEquivalentTo([item.BreakId, legacy.BreakId]);
        (await reopened.StartReviewAsync(OtherScope, new ReviewReconciliationBreakRequest(item.BreakId, "eve", "eve", "probe")))
            .Status.Should().Be(ReconciliationBreakQueueTransitionStatus.NotFound);
    }

    protected async Task Resolve_with_stale_expected_version_conflicts_scenario()
    {
        var repo = OpenRepository();
        var item = CreateItem("contract-resolve");
        await repo.CreateIfMissingAsync(Scope, item);
        var review = await repo.StartReviewAsync(Scope, new ReviewReconciliationBreakRequest(item.BreakId, "alice", "alice", "Investigate"));
        review.Status.Should().Be(ReconciliationBreakQueueTransitionStatus.Success);
        var request = new ResolveReconciliationBreakRequest(
            item.BreakId, ReconciliationBreakQueueStatus.Resolved, "bob", "evidence: reviewed retained proof", "Evidence reviewed")
        {
            RootCauseCode = "BrokerCashTiming",
            ResolutionCode = "EvidenceAccepted"
        };

        var stale = await OpenRepository().ResolveAsync(Scope, request with { ExpectedVersion = review.Item!.Version - 1 });

        stale.Status.Should().Be(ReconciliationBreakQueueTransitionStatus.Conflict);
        stale.ErrorCode.Should().Be(ReconciliationBreakQueueTransitionErrorCode.ConcurrencyConflict);
        stale.Item!.Version.Should().Be(review.Item.Version);
        (await repo.GetByIdAsync(Scope, item.BreakId))!.Status.Should().Be(ReconciliationBreakQueueStatus.InReview);

        var resolved = await repo.ResolveAsync(Scope, request with { ExpectedVersion = review.Item.Version });
        resolved.Status.Should().Be(ReconciliationBreakQueueTransitionStatus.Success, resolved.Error);
        (await OpenRepository().ResolveAsync(Scope, request with { ExpectedVersion = review.Item.Version }))
            .Should().BeEquivalentTo(resolved, "an exact retry replays its receipt in any host");
        (await OpenRepository().GetAuditHistoryAsync(Scope, item.BreakId))
            .Select(static entry => entry.EventType).Should().Contain("Resolved");
    }

    protected async Task Casework_command_is_audited_scenario()
    {
        var repo = OpenRepository();
        var item = CreateItem("contract-command");
        await repo.CreateIfMissingAsync(Scope, item);
        var current = (await repo.GetByIdAsync(Scope, item.BreakId))!;
        var before = await repo.GetAuditHistoryAsync(Scope, item.BreakId);
        var command = new ReconciliationCaseworkCommand(
            item.BreakId, ReconciliationCaseworkAction.Assign, "alice", "contract-assign", "contract-correlation",
            "contract-test", current.Version, Reason: "Owner", Assignee: "bob")
        {
            Handoff = new("Trading Ops", new DateOnly(2027, 1, 20), "Verify the wire.")
        };

        var applied = await repo.ApplyCaseworkCommandAsync(Scope, command);

        applied.Status.Should().Be(ReconciliationBreakQueueTransitionStatus.Success);
        applied.Item!.AssignedTo.Should().Be("bob");
        applied.Item.Version.Should().BeGreaterThan(current.Version);
        var reopened = OpenRepository();
        var history = await reopened.GetAuditHistoryAsync(Scope, item.BreakId);
        history.Count.Should().BeGreaterThan(before.Count);
        history.Should().OnlyContain(entry => entry.BreakId == item.BreakId);
        history.Select(static entry => entry.Sequence).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
        (await reopened.ApplyCaseworkCommandAsync(Scope, command)).Item!.Version
            .Should().Be(applied.Item.Version, "the exact command replays without a second mutation");
        var retained = (await reopened.GetByIdAsync(Scope, item.BreakId))!;
        retained.AssignedTo.Should().Be("bob");
        retained.Team.Should().Be("Trading Ops");
        retained.FollowUpDueDate.Should().Be(new DateOnly(2027, 1, 20));
        retained.Comments.Should().ContainSingle(comment => comment.AuthorId == "alice" && comment.Body == "Verify the wire.");
    }

    protected async Task Bulk_casework_is_all_or_nothing_scenario()
    {
        var repo = OpenRepository();
        var a = CreateItem("contract-bulk-a");
        var b = CreateItem("contract-bulk-b");
        await repo.CreateIfMissingAsync(Scope, a);
        await repo.CreateIfMissingAsync(Scope, b);
        var versionA = (await repo.GetByIdAsync(Scope, a.BreakId))!.Version;
        var versionB = (await repo.GetByIdAsync(Scope, b.BreakId))!.Version;
        var request = new ReconciliationBulkCaseworkRequest(
            [a.BreakId, b.BreakId], ReconciliationCaseworkAction.Assign, "alice", "contract-bulk", "contract-bulk",
            "contract-test", "contract-bulk", DryRun: false, AllowPartialSuccess: false, Assignee: "bob")
        {
            ExpectedVersions = new Dictionary<string, long> { [a.BreakId] = versionA, [b.BreakId] = versionB - 1 }
        };

        var atomic = await repo.ApplyBulkCaseworkAsync(Scope, request);

        atomic.SucceededCount.Should().Be(0);
        var afterAtomic = OpenRepository();
        (await afterAtomic.GetByIdAsync(Scope, a.BreakId))!.AssignedTo.Should().BeNull("one failure rolls back the whole batch");
        (await afterAtomic.GetByIdAsync(Scope, b.BreakId))!.AssignedTo.Should().BeNull();

        var partial = await afterAtomic.ApplyBulkCaseworkAsync(Scope, request with
        {
            CommandId = "contract-bulk-partial",
            IdempotencyKey = "contract-bulk-partial",
            AllowPartialSuccess = true
        });

        partial.SucceededCount.Should().Be(1);
        partial.FailedCount.Should().Be(1);
        var afterPartial = OpenRepository();
        (await afterPartial.GetByIdAsync(Scope, a.BreakId))!.AssignedTo.Should().Be("bob");
        (await afterPartial.GetByIdAsync(Scope, b.BreakId))!.AssignedTo.Should().BeNull();
        (await afterPartial.GetBulkCaseworkResultAsync(Scope, "contract-bulk-partial"))
            .Should().NotBeNull("the retained result is found by idempotency key in any host");
    }

    protected async Task Concurrent_updates_to_different_breaks_both_succeed_scenario()
    {
        var seed = OpenRepository();
        var a = CreateItem("contract-parallel-a");
        var b = CreateItem("contract-parallel-b");
        await seed.CreateIfMissingAsync(Scope, a);
        await seed.CreateIfMissingAsync(Scope, b);
        var versionA = (await seed.GetByIdAsync(Scope, a.BreakId))!.Version;
        var versionB = (await seed.GetByIdAsync(Scope, b.BreakId))!.Version;
        var first = OpenRepository();
        var second = OpenRepository();
        RendezvousBeforeNextCommit(first, second);

        var results = await Task.WhenAll(
            first.ApplyCaseworkCommandAsync(Scope, Assign(a.BreakId, "parallel-a", versionA, "bob")),
            second.ApplyCaseworkCommandAsync(Scope, Assign(b.BreakId, "parallel-b", versionB, "carol")));

        results.Should().OnlyContain(result => result.Status == ReconciliationBreakQueueTransitionStatus.Success);
        var reopened = OpenRepository();
        (await reopened.GetByIdAsync(Scope, a.BreakId))!.AssignedTo.Should().Be("bob");
        (await reopened.GetByIdAsync(Scope, b.BreakId))!.AssignedTo.Should().Be("carol");
        var sequences = (await reopened.GetAuditHistoryAsync(Scope, a.BreakId))
            .Concat(await reopened.GetAuditHistoryAsync(Scope, b.BreakId))
            .Select(static entry => entry.Sequence)
            .ToArray();
        sequences.Should().OnlyHaveUniqueItems("audit sequences are never shared across concurrent commits");
    }

    protected async Task Concurrent_stale_update_to_the_same_break_conflicts_scenario()
    {
        var seed = OpenRepository();
        var item = CreateItem("contract-race");
        await seed.CreateIfMissingAsync(Scope, item);
        var version = (await seed.GetByIdAsync(Scope, item.BreakId))!.Version;
        var first = OpenRepository();
        var second = OpenRepository();
        RendezvousBeforeNextCommit(first, second);

        var results = await Task.WhenAll(
            first.ApplyCaseworkCommandAsync(Scope, Assign(item.BreakId, "race-bob", version, "bob")),
            second.ApplyCaseworkCommandAsync(Scope, Assign(item.BreakId, "race-carol", version, "carol")));

        var winner = results.Should().ContainSingle(result => result.Status == ReconciliationBreakQueueTransitionStatus.Success).Subject;
        var loser = results.Should().ContainSingle(result => result.Status == ReconciliationBreakQueueTransitionStatus.Conflict).Subject;
        loser.ErrorCode.Should().Be(ReconciliationBreakQueueTransitionErrorCode.ConcurrencyConflict);
        loser.Item!.Version.Should().Be(winner.Item!.Version, "the loser sees the winner's committed case");
        (await OpenRepository().GetByIdAsync(Scope, item.BreakId))!.AssignedTo.Should().Be(winner.Item.AssignedTo);
    }

    /// <summary>One call for many cases must leave what one call per case leaves, including retries and refusals.</summary>
    protected async Task Create_many_matches_one_at_a_time_scenario()
    {
        var detected = DateTimeOffset.UtcNow;
        var repo = OpenRepository();
        await repo.CreateIfMissingAsync(Scope, Statement("many-old", "source-moved"));
        await repo.ApplyCaseworkCommandAsync(Scope, Assign("many-old", "many-assign", (await repo.GetByIdAsync(Scope, "many-old"))!.Version, "bob"));
        ReconciliationBreakQueueAdmission[] batch =
        [
            new(Statement("many-a", "source-a")),
            new(Statement("many-new", "source-moved"), "many-old"),
            new(Statement("many-b", "source-b"), "many-absent"),
            new(Statement("many-a", "source-a"))
        ];

        await repo.CreateOrMigrateManyAsync(Scope, batch);

        var reopened = OpenRepository();
        (await reopened.GetAllAsync(Scope)).Select(static item => item.BreakId).Should().BeEquivalentTo("many-a", "many-new", "many-b");
        (await reopened.GetByIdAsync(Scope, "many-new"))!.AssignedTo.Should().Be("bob", "a re-keyed case keeps its casework");
        (await EventsAsync(reopened, "many-a")).Should().Equal(["CaseCreated", "CreateReplayAccepted"], "a repeat inside the call is a replay");
        (await EventsAsync(reopened, "many-new")).Should().Equal("CaseCreated", "Assigned", "BreakIdMigrated");
        (await EventsAsync(reopened, "many-b")).Should().Equal("CaseCreated");

        await reopened.CreateOrMigrateManyAsync(Scope, batch);
        (await reopened.GetAllAsync(Scope)).Should().HaveCount(3);
        (await EventsAsync(reopened, "many-new")).Should().Equal("CaseCreated", "Assigned", "BreakIdMigrated", "CreateReplayAccepted");

        // A changed amount under a retained id is refused: earlier items and the conflict stay, later ones are not read.
        var refused = () => reopened.CreateOrMigrateManyAsync(Scope,
        [
            new(Statement("many-c", "source-c")),
            new(Statement("many-b", "source-b") with { Variance = 11m }),
            new(Statement("many-d", "source-d"))
        ]);
        await refused.Should().ThrowAsync<InvalidOperationException>().WithMessage("*'many-b' is already bound*");
        var afterRefusal = OpenRepository();
        (await afterRefusal.GetByIdAsync(Scope, "many-c")).Should().NotBeNull();
        (await afterRefusal.GetByIdAsync(Scope, "many-b"))!.Variance.Should().Be(10.50m);
        (await EventsAsync(afterRefusal, "many-b")).Should().Equal("CaseCreated", "CreateReplayAccepted", "CreateConflict");
        (await afterRefusal.GetByIdAsync(Scope, "many-d")).Should().BeNull();

        var foreign = () => afterRefusal.CreateOrMigrateManyAsync(OtherScope, [new(Statement("many-e", "source-e"))]);
        await foreign.Should().ThrowAsync<InvalidOperationException>().WithMessage("*tenant and company scope*");
        (await afterRefusal.GetByIdAsync("many-e")).Should().BeNull();

        ReconciliationBreakQueueItem Statement(string breakId, string sourceBreakId) => CreateItem(breakId) with
        {
            SourceType = "statement",
            SourceSystem = "statement-reconciliation",
            SourceBreakId = sourceBreakId,
            SourceFingerprint = breakId,
            DetectedAt = detected,
            LastUpdatedAt = detected
        };

        static async Task<string[]> EventsAsync(IReconciliationBreakQueueRepository queue, string breakId)
            => (await queue.GetAuditHistoryAsync(Scope, breakId)).Select(static entry => entry.EventType).ToArray();
    }

    protected async Task Create_many_survives_a_concurrent_update_to_another_break_scenario()
    {
        var seed = OpenRepository();
        await seed.CreateIfMissingAsync(Scope, CreateItem("many-other"));
        var version = (await seed.GetByIdAsync(Scope, "many-other"))!.Version;
        var first = OpenRepository();
        var second = OpenRepository();
        RendezvousBeforeNextCommit(first, second);

        var assign = second.ApplyCaseworkCommandAsync(Scope, Assign("many-other", "many-parallel", version, "carol"));
        await Task.WhenAll(
            first.CreateOrMigrateManyAsync(Scope, [new(CreateItem("many-1")), new(CreateItem("many-2"))]),
            assign);

        (await assign).Status.Should().Be(ReconciliationBreakQueueTransitionStatus.Success);
        var reopened = OpenRepository();
        (await reopened.GetAllAsync(Scope)).Should().HaveCount(3);
        (await reopened.GetByIdAsync(Scope, "many-other"))!.AssignedTo.Should().Be("carol");
        var sequences = new List<long>();
        foreach (var id in new[] { "many-other", "many-1", "many-2" })
            sequences.AddRange((await reopened.GetAuditHistoryAsync(Scope, id)).Select(static entry => entry.Sequence));
        sequences.Order().Should().Equal(1, 2, 3, 4);
    }

    protected static ReconciliationCaseworkCommand Assign(string breakId, string commandId, long expectedVersion, string assignee)
        => new(breakId, ReconciliationCaseworkAction.Assign, "alice", commandId, commandId, "contract-test",
            expectedVersion, Reason: "Owner", Assignee: assignee);

    protected static ReconciliationBreakQueueItem CreateItem(string breakId)
    {
        var now = DateTimeOffset.UtcNow;
        return new ReconciliationBreakQueueItem(
            BreakId: breakId,
            RunId: "run-contract",
            StrategyName: "strat",
            Category: ReconciliationBreakCategory.CashMismatch,
            Status: ReconciliationBreakQueueStatus.Open,
            Variance: 10.50m,
            Reason: "variance",
            AssignedTo: null,
            DetectedAt: now,
            LastUpdatedAt: now,
            Severity: ReconciliationBreakSeverity.Medium,
            RequiredSignoffRole: null,
            SignoffStatus: "pending")
        {
            TenantId = Scope.TenantId,
            CompanyId = Scope.CompanyId
        };
    }
}

public sealed class FileReconciliationBreakQueueStoreContractTests : ReconciliationBreakQueueStoreContractTests, IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"recon-break-contract-{Guid.NewGuid():N}");

    protected override IReconciliationBreakQueueRepository OpenRepository()
        => new FileReconciliationBreakQueueRepository(_root, NullLogger<FileReconciliationBreakQueueRepository>.Instance);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public Task Create_get_and_scope_isolation() => Create_get_and_scope_isolation_scenario();

    [Fact]
    public Task Resolve_with_stale_expected_version_conflicts() => Resolve_with_stale_expected_version_conflicts_scenario();

    [Fact]
    public Task Casework_command_is_audited() => Casework_command_is_audited_scenario();

    [Fact]
    public Task Bulk_casework_is_all_or_nothing() => Bulk_casework_is_all_or_nothing_scenario();

    [Fact]
    public Task Concurrent_updates_to_different_breaks_both_succeed() => Concurrent_updates_to_different_breaks_both_succeed_scenario();

    [Fact]
    public Task Concurrent_stale_update_to_the_same_break_conflicts() => Concurrent_stale_update_to_the_same_break_conflicts_scenario();

    [Fact]
    public Task Create_many_matches_one_at_a_time() => Create_many_matches_one_at_a_time_scenario();

    [Fact]
    public Task Create_many_survives_a_concurrent_update_to_another_break() => Create_many_survives_a_concurrent_update_to_another_break_scenario();

    [Fact]
    public async Task Create_many_writes_the_snapshot_once_and_retains_nothing_when_it_cannot()
    {
        var writes = 0;
        Func<string, string, CancellationToken, Task>? fail = (_, _, _) => throw new IOException("injected");
        var repo = new FileReconciliationBreakQueueRepository(_root, NullLogger<FileReconciliationBreakQueueRepository>.Instance,
            stateWriter: async (path, content, ct) =>
            {
                writes++;
                await (fail?.Invoke(path, content, ct) ?? File.WriteAllTextAsync(path, content, ct));
            });
        var batch = Enumerable.Range(0, 60).Select(static index => new ReconciliationBreakQueueAdmission(CreateItem($"many-{index}"))).ToArray();

        await ((Func<Task>)(() => repo.CreateOrMigrateManyAsync(Scope, batch))).Should().ThrowAsync<IOException>();
        (await repo.GetAllAsync(Scope)).Should().BeEmpty();
        using var cancelled = new CancellationTokenSource();
        fail = (_, _, _) => { cancelled.Cancel(); throw new OperationCanceledException(cancelled.Token); };
        await ((Func<Task>)(() => repo.CreateOrMigrateManyAsync(Scope, batch, cancelled.Token))).Should().ThrowAsync<OperationCanceledException>();
        (await OpenRepository().GetAllAsync(Scope)).Should().BeEmpty();

        (fail, writes) = (null, 0);
        await repo.CreateOrMigrateManyAsync(Scope, batch);
        await repo.CreateOrMigrateManyAsync(Scope, []);

        writes.Should().Be(1, "each write serializes, hashes and replaces the whole queue file");
        (await OpenRepository().GetAllAsync(Scope)).Should().HaveCount(60);
    }
}

[Trait("Category", "Integration")]
public sealed partial class PostgresReconciliationBreakQueueStoreContractTests : ReconciliationBreakQueueStoreContractTests, IAsyncLifetime
{
    private PostgresTestServer? _server;
    private ReconciliationBreakQueueStoreOptions? _options;

    public async Task InitializeAsync()
    {
        if (PostgresTestServer.ResolveExternalConnectionString("MERIDIAN_LEDGER_CONNECTION_STRING") is null
            && !File.Exists("/var/run/docker.sock") && !OperatingSystem.IsWindows())
        {
            return; // LedgerDatabaseFact skips every test; do not start a container.
        }

        _server = await PostgresTestServer.CreateAsync("MERIDIAN_LEDGER_CONNECTION_STRING");
        _options = new ReconciliationBreakQueueStoreOptions
        {
            ConnectionString = _server.ConnectionString,
            Schema = _server.CreateSchemaName("recon_breaks")
        };
    }

    public async Task DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync();
        }
    }

    protected override IReconciliationBreakQueueRepository OpenRepository()
        => new PostgresReconciliationBreakQueueRepository(
            _options ?? throw new InvalidOperationException("PostgreSQL is not configured for this test."),
            NullLogger<PostgresReconciliationBreakQueueRepository>.Instance);

    protected override void RendezvousBeforeNextCommit(params IReconciliationBreakQueueRepository[] repositories)
    {
        var arrived = 0;
        var allArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        foreach (var repository in repositories.Cast<PostgresReconciliationBreakQueueRepository>())
        {
            var store = repository.StateStore;
            store.BeforeCommitAsync = async ct =>
            {
                // Only the first commit waits; a retry after a conflict proceeds at once.
                store.BeforeCommitAsync = null;
                if (Interlocked.Increment(ref arrived) == repositories.Length)
                {
                    allArrived.TrySetResult();
                }

                await allArrived.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            };
        }
    }

    [LedgerDatabaseFact]
    public Task Create_get_and_scope_isolation() => Create_get_and_scope_isolation_scenario();

    [LedgerDatabaseFact]
    public Task Resolve_with_stale_expected_version_conflicts() => Resolve_with_stale_expected_version_conflicts_scenario();

    [LedgerDatabaseFact]
    public Task Casework_command_is_audited() => Casework_command_is_audited_scenario();

    [LedgerDatabaseFact]
    public Task Bulk_casework_is_all_or_nothing() => Bulk_casework_is_all_or_nothing_scenario();

    [LedgerDatabaseFact]
    public Task Concurrent_updates_to_different_breaks_both_succeed() => Concurrent_updates_to_different_breaks_both_succeed_scenario();

    [LedgerDatabaseFact]
    public Task Concurrent_stale_update_to_the_same_break_conflicts() => Concurrent_stale_update_to_the_same_break_conflicts_scenario();

    [LedgerDatabaseFact]
    public Task Create_many_matches_one_at_a_time() => Create_many_matches_one_at_a_time_scenario();

    [LedgerDatabaseFact]
    public Task Create_many_survives_a_concurrent_update_to_another_break() => Create_many_survives_a_concurrent_update_to_another_break_scenario();
}
