using System.Text.Json;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster;

public sealed class SecurityMasterRebuildOrchestratorTests
{
    [Fact]
    public async Task RebuildAsync_WhenCheckpointMissing_PersistsWarmSetAndSavesCheckpointInOneCall()
    {
        var eventStore = Substitute.For<ISecurityMasterEventStore>();
        var store = Substitute.For<ISecurityMasterStore>();
        var cache = new SecurityMasterProjectionCache();
        var snapshotStore = Substitute.For<ISecurityMasterSnapshotStore>();
        var rebuilder = new SecurityMasterAggregateRebuilder(eventStore, snapshotStore);
        var projectionService = new SecurityMasterProjectionService(store, cache, rebuilder, NullLogger<SecurityMasterProjectionService>.Instance);
        var options = new SecurityMasterOptions { PreloadProjectionCache = true, ProjectionReplayBatchSize = 10 };

        store.GetCheckpointAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((long?)null);
        eventStore.GetLatestSequenceAsync(Arg.Any<CancellationToken>()).Returns(42L);
        store.LoadAllAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<SecurityProjectionRecord>());

        var orchestrator = new SecurityMasterRebuildOrchestrator(
            eventStore,
            store,
            cache,
            rebuilder,
            projectionService,
            options,
            NullLogger<SecurityMasterRebuildOrchestrator>.Instance);

        await orchestrator.RebuildAsync();

        await store.Received(2).LoadAllAsync(Arg.Any<CancellationToken>());
        await store.Received(1).PersistProjectionBatchAsync(
            "security_master_cache",
            42L,
            Arg.Is<IReadOnlyList<SecurityProjectionRecord>>(records => records.Count == 0),
            Arg.Any<CancellationToken>());
        await store.DidNotReceive().SaveCheckpointAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RebuildAsync_WhenCheckpointExistsButCacheIsCold_PersistsWarmSetInsteadOfIncrementalReplay()
    {
        var securityId = Guid.NewGuid();
        var eventStore = Substitute.For<ISecurityMasterEventStore>();
        var store = Substitute.For<ISecurityMasterStore>();
        var cache = new SecurityMasterProjectionCache();
        var snapshotStore = Substitute.For<ISecurityMasterSnapshotStore>();
        var rebuilder = new SecurityMasterAggregateRebuilder(eventStore, snapshotStore);
        var projectionService = new SecurityMasterProjectionService(store, cache, rebuilder, NullLogger<SecurityMasterProjectionService>.Instance);
        var options = new SecurityMasterOptions { PreloadProjectionCache = true, ProjectionReplayBatchSize = 10 };

        var projection = CreateProjection(securityId, "Tail Name", 3);

        store.GetCheckpointAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(5L);
        eventStore.GetLatestSequenceAsync(Arg.Any<CancellationToken>()).Returns(7L);
        store.LoadAllAsync(Arg.Any<CancellationToken>()).Returns(new[] { projection });
        snapshotStore.LoadAsync(securityId, Arg.Any<CancellationToken>())
            .Returns((SecuritySnapshotRecord?)null);

        var orchestrator = new SecurityMasterRebuildOrchestrator(
            eventStore,
            store,
            cache,
            rebuilder,
            projectionService,
            options,
            NullLogger<SecurityMasterRebuildOrchestrator>.Instance);

        await orchestrator.RebuildAsync();

        await store.Received(2).LoadAllAsync(Arg.Any<CancellationToken>());
        await eventStore.DidNotReceive().LoadSinceSequenceAsync(Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
        await eventStore.Received(1).LoadAsync(securityId, Arg.Any<CancellationToken>());
        cache.Count.Should().Be(1);
        await store.Received(1).PersistProjectionBatchAsync(
            "security_master_cache",
            7L,
            Arg.Is<IReadOnlyList<SecurityProjectionRecord>>(records =>
                records.Count == 1 &&
                records[0].SecurityId == securityId &&
                records[0].DisplayName == "Tail Name"),
            Arg.Any<CancellationToken>());
        await store.DidNotReceive().SaveCheckpointAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RebuildAsync_WhenCheckpointExistsAndCacheIsWarm_PersistsReplayBatchBeforeUpdatingCache()
    {
        var securityId = Guid.NewGuid();
        var eventStore = Substitute.For<ISecurityMasterEventStore>();
        var store = Substitute.For<ISecurityMasterStore>();
        var cache = new SecurityMasterProjectionCache();
        var snapshotStore = Substitute.For<ISecurityMasterSnapshotStore>();
        var rebuilder = new SecurityMasterAggregateRebuilder(eventStore, snapshotStore);
        var projectionService = new SecurityMasterProjectionService(store, cache, rebuilder, NullLogger<SecurityMasterProjectionService>.Instance);
        var options = new SecurityMasterOptions { PreloadProjectionCache = true, ProjectionReplayBatchSize = 10 };

        cache.Upsert(CreateProjection(Guid.NewGuid(), "Existing", 1));

        var projection = CreateProjection(securityId, "Tail Name", 3);

        store.GetCheckpointAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(5L);
        eventStore.GetLatestSequenceAsync(Arg.Any<CancellationToken>()).Returns(7L);
        eventStore.LoadSinceSequenceAsync(5L, 10, Arg.Any<CancellationToken>())
            .Returns(new[]
            {
                new SecurityMasterEventEnvelope(
                    6,
                    securityId,
                    3,
                    "TermsAmended",
                    DateTimeOffset.UtcNow,
                    "codex",
                    null,
                    null,
                    JsonSerializer.SerializeToElement(projection, Meridian.Core.Serialization.SecurityMasterJsonContext.Default.SecurityProjectionRecord),
                    JsonSerializer.SerializeToElement(new { sourceSystem = "test" }))
            });
        eventStore.LoadSinceSequenceAsync(6L, 10, Arg.Any<CancellationToken>())
            .Returns(Array.Empty<SecurityMasterEventEnvelope>());
        store.GetProjectionAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(projection);
        snapshotStore.LoadAsync(securityId, Arg.Any<CancellationToken>())
            .Returns((SecuritySnapshotRecord?)null);

        var orchestrator = new SecurityMasterRebuildOrchestrator(
            eventStore,
            store,
            cache,
            rebuilder,
            projectionService,
            options,
            NullLogger<SecurityMasterRebuildOrchestrator>.Instance);

        await orchestrator.RebuildAsync();

        Received.InOrder(() =>
        {
            eventStore.LoadSinceSequenceAsync(5L, 10, Arg.Any<CancellationToken>());
            store.GetProjectionAsync(securityId, Arg.Any<CancellationToken>());
            store.PersistProjectionBatchAsync(
                "security_master_cache",
                6L,
                Arg.Is<IReadOnlyList<SecurityProjectionRecord>>(records => records.Count == 1 && records[0].SecurityId == securityId),
                Arg.Any<CancellationToken>());
            store.GetProjectionAsync(securityId, Arg.Any<CancellationToken>());
        });

        cache.Get(securityId).Should().NotBeNull();
        await store.DidNotReceive().SaveCheckpointAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RebuildAsync_WhenProjectionBatchPersisted_RecordsConflictsForRebuiltProjections()
    {
        var securityId = Guid.NewGuid();
        var eventStore = Substitute.For<ISecurityMasterEventStore>();
        var store = Substitute.For<ISecurityMasterStore>();
        var cache = new SecurityMasterProjectionCache();
        var snapshotStore = Substitute.For<ISecurityMasterSnapshotStore>();
        var conflictService = Substitute.For<ISecurityMasterConflictService>();
        var rebuilder = new SecurityMasterAggregateRebuilder(eventStore, snapshotStore);
        var projectionService = new SecurityMasterProjectionService(store, cache, rebuilder, NullLogger<SecurityMasterProjectionService>.Instance);
        var options = new SecurityMasterOptions { PreloadProjectionCache = true, ProjectionReplayBatchSize = 10 };

        cache.Upsert(CreateProjection(Guid.NewGuid(), "Existing", 1));

        var projection = CreateProjection(securityId, "Tail Name", 3);

        store.GetCheckpointAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(5L);
        eventStore.GetLatestSequenceAsync(Arg.Any<CancellationToken>()).Returns(7L);
        eventStore.LoadSinceSequenceAsync(5L, 10, Arg.Any<CancellationToken>())
            .Returns(new[]
            {
                new SecurityMasterEventEnvelope(
                    6,
                    securityId,
                    3,
                    "TermsAmended",
                    DateTimeOffset.UtcNow,
                    "codex",
                    null,
                    null,
                    JsonSerializer.SerializeToElement(projection, Meridian.Core.Serialization.SecurityMasterJsonContext.Default.SecurityProjectionRecord),
                    JsonSerializer.SerializeToElement(new { sourceSystem = "test" }))
            });
        eventStore.LoadSinceSequenceAsync(6L, 10, Arg.Any<CancellationToken>())
            .Returns(Array.Empty<SecurityMasterEventEnvelope>());
        store.GetProjectionAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(projection);
        snapshotStore.LoadAsync(securityId, Arg.Any<CancellationToken>())
            .Returns((SecuritySnapshotRecord?)null);

        var orchestrator = new SecurityMasterRebuildOrchestrator(
            eventStore,
            store,
            cache,
            rebuilder,
            projectionService,
            options,
            NullLogger<SecurityMasterRebuildOrchestrator>.Instance,
            conflictService);

        await orchestrator.RebuildAsync();

        Received.InOrder(() =>
        {
            store.PersistProjectionBatchAsync(
                "security_master_cache",
                6L,
                Arg.Is<IReadOnlyList<SecurityProjectionRecord>>(records => records.Count == 1 && records[0].SecurityId == securityId),
                Arg.Any<CancellationToken>());
            conflictService.RecordConflictsForProjectionsAsync(
                Arg.Is<IReadOnlyList<SecurityProjectionRecord>>(records => records.Count == 1 && records[0].SecurityId == securityId),
                Arg.Any<CancellationToken>());
        });
    }

    /// <summary>
    /// The batch is durably committed before conflict detection runs, and a cancellation escapes
    /// the scan's failure boundary by design. The cache must therefore already hold the committed
    /// batch when the scan starts: with the checkpoint advanced, the next rebuild takes the
    /// checkpoint-current path and would never revisit these records, leaving a nonempty cache
    /// permanently stale.
    /// </summary>
    [Fact]
    public async Task RebuildAsync_WhenCancelledDuringConflictDetection_CacheAlreadyHoldsTheCommittedBatch()
    {
        var securityId = Guid.NewGuid();
        var eventStore = Substitute.For<ISecurityMasterEventStore>();
        var store = Substitute.For<ISecurityMasterStore>();
        var cache = new SecurityMasterProjectionCache();
        var snapshotStore = Substitute.For<ISecurityMasterSnapshotStore>();
        var conflictService = Substitute.For<ISecurityMasterConflictService>();
        var rebuilder = new SecurityMasterAggregateRebuilder(eventStore, snapshotStore);
        var projectionService = new SecurityMasterProjectionService(store, cache, rebuilder, NullLogger<SecurityMasterProjectionService>.Instance);
        var options = new SecurityMasterOptions { PreloadProjectionCache = true, ProjectionReplayBatchSize = 10 };

        cache.Upsert(CreateProjection(Guid.NewGuid(), "Existing", 1));

        var projection = CreateProjection(securityId, "Tail Name", 3);

        store.GetCheckpointAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(5L);
        eventStore.GetLatestSequenceAsync(Arg.Any<CancellationToken>()).Returns(7L);
        eventStore.LoadSinceSequenceAsync(5L, 10, Arg.Any<CancellationToken>())
            .Returns(new[]
            {
                new SecurityMasterEventEnvelope(
                    6,
                    securityId,
                    3,
                    "TermsAmended",
                    DateTimeOffset.UtcNow,
                    "codex",
                    null,
                    null,
                    JsonSerializer.SerializeToElement(projection, Meridian.Core.Serialization.SecurityMasterJsonContext.Default.SecurityProjectionRecord),
                    JsonSerializer.SerializeToElement(new { sourceSystem = "test" }))
            });
        store.GetProjectionAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(projection);
        snapshotStore.LoadAsync(securityId, Arg.Any<CancellationToken>())
            .Returns((SecuritySnapshotRecord?)null);
        conflictService.RecordConflictsForProjectionsAsync(
                Arg.Any<IReadOnlyList<SecurityProjectionRecord>>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException(new OperationCanceledException()));

        var orchestrator = new SecurityMasterRebuildOrchestrator(
            eventStore,
            store,
            cache,
            rebuilder,
            projectionService,
            options,
            NullLogger<SecurityMasterRebuildOrchestrator>.Instance,
            conflictService);

        var act = () => orchestrator.RebuildAsync();

        await act.Should().ThrowAsync<OperationCanceledException>();
        orchestrator.PendingConflictChecks.Should().Be(1);
        cache.Get(securityId).Should().NotBeNull(
            "the committed batch must reach the cache before the cancellable conflict scan");
    }

    /// <summary>
    /// The replay checkpoint is persisted before conflict detection runs, so a batch whose
    /// detection fails would otherwise never be rescanned: the next rebuild takes the
    /// checkpoint-current path. A transient failure must therefore be retried after replay
    /// rather than only logged.
    /// </summary>
    [Fact]
    public async Task RebuildAsync_WhenConflictDetectionFailsForABatch_RetriesThatBatchAfterReplay()
    {
        var securityId = Guid.NewGuid();
        var (orchestrator, conflictService, _) = CreateReplayScenario(securityId);
        conflictService.RecordConflictsForProjectionsAsync(
                Arg.Any<IReadOnlyList<SecurityProjectionRecord>>(),
                Arg.Any<CancellationToken>())
            .Returns(
                _ => Task.FromException(new InvalidOperationException("conflict store unavailable")),
                _ => Task.CompletedTask);

        await orchestrator.RebuildAsync();

        await conflictService.Received(2).RecordConflictsForProjectionsAsync(
            Arg.Is<IReadOnlyList<SecurityProjectionRecord>>(records => records.Count == 1 && records[0].SecurityId == securityId),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RebuildAsync_WhenConflictDetectionFailsTwice_CompletesTheRebuildWithoutThrowing()
    {
        var securityId = Guid.NewGuid();
        var (orchestrator, conflictService, _) = CreateReplayScenario(securityId);
        conflictService.RecordConflictsForProjectionsAsync(
                Arg.Any<IReadOnlyList<SecurityProjectionRecord>>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException(new InvalidOperationException("conflict store unavailable")));

        var act = () => orchestrator.RebuildAsync();

        await act.Should().NotThrowAsync();
        await conflictService.Received(2).RecordConflictsForProjectionsAsync(
            Arg.Any<IReadOnlyList<SecurityProjectionRecord>>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RebuildAsync_SeveralEventsForOneSecurityInABatch_RebuildsItOnce()
    {
        var securityId = Guid.NewGuid();
        var (orchestrator, _, store) = CreateReplayScenario(securityId, events: 2);

        await orchestrator.RebuildAsync();

        await store.Received(1).PersistProjectionBatchAsync("security_master_cache", 7L,
            Arg.Is<IReadOnlyList<SecurityProjectionRecord>>(records => records.Count == 1 && records[0].SecurityId == securityId),
            Arg.Any<CancellationToken>());
        // One read before the rebuild and one after the batch is saved.
        await store.Received(2).GetProjectionAsync(securityId, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData(4L)]
    [InlineData(5L)]
    public async Task NonAdvancingReplayBatch_DoesNotSpinOrMoveCheckpoint(long? sequence)
    {
        var (orchestrator, conflicts, store) = CreateReplayScenario(Guid.NewGuid(), sequence);
        var run = () => orchestrator.RebuildAsync();
        await run.Should().ThrowAsync<InvalidDataException>().WithMessage("*sequence 5*");
        store.ReceivedCalls().Should().NotContain(call => call.GetMethodInfo().Name == "PersistProjectionBatchAsync");
        await conflicts.DidNotReceiveWithAnyArgs().RecordConflictsForProjectionsAsync(default!, default);
    }

    [Fact]
    public async Task ScopedWriteInterruptedWithoutPreload_RechecksOnlyAttemptedIdsAgainstDurableState()
    {
        var first = CreateProjection(Guid.NewGuid(), "First", 1);
        var second = CreateProjection(Guid.NewGuid(), "Second", 1);
        var third = CreateProjection(Guid.NewGuid(), "Unattempted", 1);
        var events = Substitute.For<ISecurityMasterEventStore>();
        var store = Substitute.For<ISecurityMasterStore>();
        var cache = new SecurityMasterProjectionCache();
        var conflicts = Substitute.For<ISecurityMasterConflictService>();
        var rebuilder = new SecurityMasterAggregateRebuilder(events, Substitute.For<ISecurityMasterSnapshotStore>());
        var projections = new SecurityMasterProjectionService(store, cache, rebuilder, NullLogger<SecurityMasterProjectionService>.Instance);
        var orchestrator = new SecurityMasterRebuildOrchestrator(events, store, cache, rebuilder, projections,
            new SecurityMasterOptions { PreloadProjectionCache = false }, NullLogger<SecurityMasterRebuildOrchestrator>.Instance, conflicts);
        store.LoadAllAsync(Arg.Any<CancellationToken>()).Returns(new[] { first, second, third });
        store.UpsertProjectionAsync(Arg.Is<SecurityProjectionRecord>(row => row.SecurityId == second.SecurityId), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new IOException("write acknowledgement lost")));
        store.GetProjectionAsync(first.SecurityId, Arg.Any<CancellationToken>()).Returns(first);
        store.GetProjectionAsync(second.SecurityId, Arg.Any<CancellationToken>()).Returns(second with { Version = 2 });

        var scoped = () => orchestrator.RebuildAssetClassAsync("Equity");
        await scoped.Should().ThrowAsync<IOException>();
        orchestrator.PendingConflictChecks.Should().Be(2);

        await orchestrator.RebuildAsync();
        orchestrator.PendingConflictChecks.Should().Be(0);
        cache.Get(second.SecurityId)!.Version.Should().Be(2);
        await store.DidNotReceive().GetProjectionAsync(third.SecurityId, Arg.Any<CancellationToken>());
        await conflicts.Received(1).RecordConflictsForProjectionsAsync(
            Arg.Is<IReadOnlyList<SecurityProjectionRecord>>(rows => rows.Count == 2 &&
                rows.Any(row => row.SecurityId == second.SecurityId && row.Version == 2)), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ScopedRebuild_BatchReadback_CachesTheCommittedRowsAndEvictsTheMissingOne()
    {
        var kept = CreateProjection(Guid.NewGuid(), "Kept", 1);
        var gone = CreateProjection(Guid.NewGuid(), "Removed during the rebuild", 1);
        var events = Substitute.For<ISecurityMasterEventStore>();
        var store = Substitute.For<ISecurityMasterStore, ISecurityProjectionBatchReader>();
        var cache = new SecurityMasterProjectionCache();
        cache.Upsert(gone);
        var rebuilder = new SecurityMasterAggregateRebuilder(events, Substitute.For<ISecurityMasterSnapshotStore>());
        var projections = new SecurityMasterProjectionService(store, cache, rebuilder, NullLogger<SecurityMasterProjectionService>.Instance);
        var orchestrator = new SecurityMasterRebuildOrchestrator(events, store, cache, rebuilder, projections,
            new SecurityMasterOptions { PreloadProjectionCache = false }, NullLogger<SecurityMasterRebuildOrchestrator>.Instance);
        store.LoadAllAsync(Arg.Any<CancellationToken>()).Returns(new[] { kept, gone });
        ((ISecurityProjectionBatchReader)store).GetProjectionsAsync(
                Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Count == 2), Arg.Any<CancellationToken>())
            .Returns(new[] { kept with { Version = 2 } });

        (await orchestrator.RebuildAssetClassAsync("Equity")).Should().Be(2);

        cache.Get(kept.SecurityId)!.Version.Should().Be(2, "a newer committed write wins over the rebuilt row");
        cache.Get(gone.SecurityId).Should().BeNull();
        await store.DidNotReceive().GetProjectionAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CurrentCheckpoint_RetriesOutstandingConflictScanAgainstLatestCommittedVersionOnce()
    {
        var securityId = Guid.NewGuid();
        var (orchestrator, conflicts, store) = CreateReplayScenario(securityId);
        var failing = true;
        conflicts.RecordConflictsForProjectionsAsync(Arg.Any<IReadOnlyList<SecurityProjectionRecord>>(), Arg.Any<CancellationToken>())
            .Returns(_ => failing ? Task.FromException(new IOException("synthetic outage")) : Task.CompletedTask);
        await orchestrator.RebuildAsync();
        orchestrator.PendingConflictChecks.Should().Be(1);

        failing = false;
        store.GetCheckpointAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(7L);
        store.GetProjectionAsync(securityId, Arg.Any<CancellationToken>()).Returns(CreateProjection(securityId, "Updated", 4));
        store.ClearReceivedCalls();
        conflicts.ClearReceivedCalls();

        await orchestrator.RebuildAsync();
        await orchestrator.RebuildAsync();

        orchestrator.PendingConflictChecks.Should().Be(0);
        await conflicts.Received(1).RecordConflictsForProjectionsAsync(
            Arg.Is<IReadOnlyList<SecurityProjectionRecord>>(rows => rows.Count == 1 && rows[0].Version == 4),
            Arg.Any<CancellationToken>());
        store.ReceivedCalls().Should().NotContain(call => call.GetMethodInfo().Name == "PersistProjectionBatchAsync");
    }

    [Fact]
    public async Task RebuildAsync_WhenDeferredReloadFails_CompletesTheRebuildWithoutThrowing()
    {
        var securityId = Guid.NewGuid();
        var (orchestrator, conflictService, store) = CreateReplayScenario(securityId);
        conflictService.RecordConflictsForProjectionsAsync(
                Arg.Any<IReadOnlyList<SecurityProjectionRecord>>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException(new InvalidOperationException("conflict store unavailable")));
        // The first read seeds replay and the second reads committed state; the third is the
        // deferred retry's reload, where a
        // transient store failure must degrade to a logged error, not fail the committed rebuild.
        var projection = (await store.GetProjectionAsync(securityId, CancellationToken.None))!;
        store.GetProjectionAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(
                _ => Task.FromResult<SecurityProjectionRecord?>(projection),
                _ => Task.FromResult<SecurityProjectionRecord?>(projection),
                _ => Task.FromException<SecurityProjectionRecord?>(new IOException("projection store unavailable")));

        var act = () => orchestrator.RebuildAsync();

        await act.Should().NotThrowAsync();
        await conflictService.Received(1).RecordConflictsForProjectionsAsync(
            Arg.Any<IReadOnlyList<SecurityProjectionRecord>>(),
            Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// The deferred retry reloads each security individually, and the projection checkpoints have
    /// already committed — so one security's transient reload failure must not abandon the scan
    /// for the rest of the deferred population, or every other deferred ambiguity stays invisible
    /// until a full conflict refresh.
    /// </summary>
    [Fact]
    public async Task RebuildAsync_WhenOneDeferredReloadFails_StillScansTheRemainingDeferredSecurities()
    {
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        var eventStore = Substitute.For<ISecurityMasterEventStore>();
        var store = Substitute.For<ISecurityMasterStore>();
        var cache = new SecurityMasterProjectionCache();
        var snapshotStore = Substitute.For<ISecurityMasterSnapshotStore>();
        var conflictService = Substitute.For<ISecurityMasterConflictService>();
        var rebuilder = new SecurityMasterAggregateRebuilder(eventStore, snapshotStore);
        var projectionService = new SecurityMasterProjectionService(store, cache, rebuilder, NullLogger<SecurityMasterProjectionService>.Instance);
        var options = new SecurityMasterOptions { PreloadProjectionCache = true, ProjectionReplayBatchSize = 10 };

        cache.Upsert(CreateProjection(Guid.NewGuid(), "Existing", 1));
        var firstProjection = CreateProjection(firstId, "First Name", 3);
        var secondProjection = CreateProjection(secondId, "Second Name", 3);

        store.GetCheckpointAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(5L);
        eventStore.GetLatestSequenceAsync(Arg.Any<CancellationToken>()).Returns(7L);
        eventStore.LoadSinceSequenceAsync(5L, 10, Arg.Any<CancellationToken>())
            .Returns(new[]
            {
                new SecurityMasterEventEnvelope(
                    6,
                    firstId,
                    3,
                    "TermsAmended",
                    DateTimeOffset.UtcNow,
                    "codex",
                    null,
                    null,
                    JsonSerializer.SerializeToElement(firstProjection, Meridian.Core.Serialization.SecurityMasterJsonContext.Default.SecurityProjectionRecord),
                    JsonSerializer.SerializeToElement(new { sourceSystem = "test" })),
                new SecurityMasterEventEnvelope(
                    7,
                    secondId,
                    3,
                    "TermsAmended",
                    DateTimeOffset.UtcNow,
                    "codex",
                    null,
                    null,
                    JsonSerializer.SerializeToElement(secondProjection, Meridian.Core.Serialization.SecurityMasterJsonContext.Default.SecurityProjectionRecord),
                    JsonSerializer.SerializeToElement(new { sourceSystem = "test" }))
            });
        eventStore.LoadSinceSequenceAsync(7L, 10, Arg.Any<CancellationToken>())
            .Returns(Array.Empty<SecurityMasterEventEnvelope>());
        // The first read seeds replay and the second reads committed state; the third is the
        // deferred retry's reload, which
        // fails for this security only — the other deferred security must still be scanned.
        store.GetProjectionAsync(firstId, Arg.Any<CancellationToken>())
            .Returns(
                _ => Task.FromResult<SecurityProjectionRecord?>(firstProjection),
                _ => Task.FromResult<SecurityProjectionRecord?>(firstProjection),
                _ => Task.FromException<SecurityProjectionRecord?>(new IOException("projection store unavailable")));
        store.GetProjectionAsync(secondId, Arg.Any<CancellationToken>())
            .Returns(secondProjection);
        snapshotStore.LoadAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns((SecuritySnapshotRecord?)null);
        conflictService.RecordConflictsForProjectionsAsync(
                Arg.Any<IReadOnlyList<SecurityProjectionRecord>>(),
                Arg.Any<CancellationToken>())
            .Returns(
                _ => Task.FromException(new InvalidOperationException("conflict store unavailable")),
                _ => Task.CompletedTask);

        var orchestrator = new SecurityMasterRebuildOrchestrator(
            eventStore,
            store,
            cache,
            rebuilder,
            projectionService,
            options,
            NullLogger<SecurityMasterRebuildOrchestrator>.Instance,
            conflictService);

        var act = () => orchestrator.RebuildAsync();

        await act.Should().NotThrowAsync();
        await conflictService.Received(1).RecordConflictsForProjectionsAsync(
            Arg.Is<IReadOnlyList<SecurityProjectionRecord>>(records =>
                records.Count == 1 && records[0].SecurityId == secondId),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task FullRebuild_PublishesEffectiveDurableReadbackAndScansThatState()
    {
        var id = Guid.NewGuid();
        var prepared = CreateProjection(id, "Prepared older terms", 1);
        var current = CreateProjection(id, "Concurrent committed terms", 3);
        var events = Substitute.For<ISecurityMasterEventStore>();
        var store = Substitute.For<ISecurityMasterStore>();
        var snapshots = Substitute.For<ISecurityMasterSnapshotStore>();
        var cache = new SecurityMasterProjectionCache();
        var orphanId = Guid.NewGuid();
        cache.Upsert(CreateProjection(orphanId, "Removed durable member", 7));
        var conflicts = Substitute.For<ISecurityMasterConflictService>();
        store.GetCheckpointAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((long?)null);
        var durable = prepared;
        store.LoadAllAsync(Arg.Any<CancellationToken>()).Returns(_ => new[] { durable });
        store.PersistProjectionBatchAsync(Arg.Any<string>(), Arg.Any<long>(),
            Arg.Any<IReadOnlyList<SecurityProjectionRecord>>(), Arg.Any<CancellationToken>()).Returns(_ =>
            {
                // Another instance wins after preparation, so the store's monotonic guard keeps
                // v3 instead of applying our stale v1 batch. The target is absent from this cache.
                durable = current;
                return Task.CompletedTask;
            });
        var rebuilder = new SecurityMasterAggregateRebuilder(events, snapshots);
        var projectionService = new SecurityMasterProjectionService(store, cache, rebuilder,
            NullLogger<SecurityMasterProjectionService>.Instance);
        var orchestrator = new SecurityMasterRebuildOrchestrator(events, store, cache, rebuilder,
            projectionService, new SecurityMasterOptions(), NullLogger<SecurityMasterRebuildOrchestrator>.Instance, conflicts);

        await orchestrator.RebuildAsync();

        await store.Received().PersistProjectionBatchAsync(Arg.Any<string>(), Arg.Any<long>(),
            Arg.Is<IReadOnlyList<SecurityProjectionRecord>>(records => records.Single().Version == 1), Arg.Any<CancellationToken>());
        cache.Get(id)!.Version.Should().Be(3);
        cache.Get(orphanId).Should().BeNull("full replacement preserves authoritative deletion semantics");
        await conflicts.Received().RecordConflictsForProjectionsAsync(
            Arg.Is<IReadOnlyList<SecurityProjectionRecord>>(records => records.Single().Version == 3), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CommittedBatchReadbackFailure_NextRebuildReconcilesDespiteCurrentCheckpointAndNonemptyCache()
    {
        var id = Guid.NewGuid();
        var prepared = CreateProjection(id, "Prepared older terms", 1);
        var current = CreateProjection(id, "Concurrent committed terms", 3);
        var events = Substitute.For<ISecurityMasterEventStore>();
        events.GetLatestSequenceAsync(Arg.Any<CancellationToken>()).Returns(42L);
        var store = Substitute.For<ISecurityMasterStore>();
        long? checkpoint = null;
        store.GetCheckpointAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ => checkpoint);
        store.PersistProjectionBatchAsync(Arg.Any<string>(), Arg.Any<long>(),
            Arg.Any<IReadOnlyList<SecurityProjectionRecord>>(), Arg.Any<CancellationToken>()).Returns(call =>
            {
                checkpoint = call.Arg<long>();
                return Task.CompletedTask;
            });
        store.LoadAllAsync(Arg.Any<CancellationToken>()).Returns(
            _ => Task.FromResult<IReadOnlyList<SecurityProjectionRecord>>([prepared]),
            _ => Task.FromException<IReadOnlyList<SecurityProjectionRecord>>(new IOException("committed readback unavailable")),
            _ => Task.FromResult<IReadOnlyList<SecurityProjectionRecord>>([current]));
        var snapshots = Substitute.For<ISecurityMasterSnapshotStore>();
        var cache = new SecurityMasterProjectionCache();
        cache.Upsert(prepared);
        var rebuilder = new SecurityMasterAggregateRebuilder(events, snapshots);
        var projectionService = new SecurityMasterProjectionService(store, cache, rebuilder,
            NullLogger<SecurityMasterProjectionService>.Instance);
        var orchestrator = new SecurityMasterRebuildOrchestrator(events, store, cache, rebuilder,
            projectionService, new SecurityMasterOptions(), NullLogger<SecurityMasterRebuildOrchestrator>.Instance);

        await orchestrator.Invoking(service => service.RebuildAsync()).Should().ThrowAsync<IOException>();
        checkpoint.Should().Be(42);
        cache.Get(id)!.Version.Should().Be(1);
        await orchestrator.RebuildAsync();

        cache.Get(id)!.Version.Should().Be(3);
        await store.Received(2).PersistProjectionBatchAsync(Arg.Any<string>(), 42,
            Arg.Any<IReadOnlyList<SecurityProjectionRecord>>(), Arg.Any<CancellationToken>());
    }

    /// <summary>One replayable event past the checkpoint, mirroring the recorded-conflicts scenario.</summary>
    private static (SecurityMasterRebuildOrchestrator Orchestrator, ISecurityMasterConflictService ConflictService, ISecurityMasterStore Store) CreateReplayScenario(Guid securityId, long? sequence = 6, int events = 1)
    {
        var eventStore = Substitute.For<ISecurityMasterEventStore>();
        var store = Substitute.For<ISecurityMasterStore>();
        var cache = new SecurityMasterProjectionCache();
        var snapshotStore = Substitute.For<ISecurityMasterSnapshotStore>();
        var conflictService = Substitute.For<ISecurityMasterConflictService>();
        var rebuilder = new SecurityMasterAggregateRebuilder(eventStore, snapshotStore);
        var projectionService = new SecurityMasterProjectionService(store, cache, rebuilder, NullLogger<SecurityMasterProjectionService>.Instance);
        var options = new SecurityMasterOptions { PreloadProjectionCache = true, ProjectionReplayBatchSize = 10 };

        cache.Upsert(CreateProjection(Guid.NewGuid(), "Existing", 1));
        var projection = CreateProjection(securityId, "Tail Name", 3);

        store.GetCheckpointAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(5L);
        eventStore.GetLatestSequenceAsync(Arg.Any<CancellationToken>()).Returns(7L);
        eventStore.LoadSinceSequenceAsync(5L, 10, Arg.Any<CancellationToken>())
            .Returns(Enumerable.Range(0, events).Select(offset =>
                new SecurityMasterEventEnvelope(
                    sequence + offset,
                    securityId,
                    3,
                    "TermsAmended",
                    DateTimeOffset.UtcNow,
                    "codex",
                    null,
                    null,
                    JsonSerializer.SerializeToElement(projection, Meridian.Core.Serialization.SecurityMasterJsonContext.Default.SecurityProjectionRecord),
                    JsonSerializer.SerializeToElement(new { sourceSystem = "test" }))).ToArray());
        eventStore.LoadSinceSequenceAsync(6L, 10, Arg.Any<CancellationToken>())
            .Returns(Array.Empty<SecurityMasterEventEnvelope>());
        store.GetProjectionAsync(securityId, Arg.Any<CancellationToken>())
            .Returns(projection);
        snapshotStore.LoadAsync(securityId, Arg.Any<CancellationToken>())
            .Returns((SecuritySnapshotRecord?)null);

        var orchestrator = new SecurityMasterRebuildOrchestrator(
            eventStore,
            store,
            cache,
            rebuilder,
            projectionService,
            options,
            NullLogger<SecurityMasterRebuildOrchestrator>.Instance,
            conflictService);
        return (orchestrator, conflictService, store);
    }

    private static SecurityProjectionRecord CreateProjection(Guid securityId, string displayName, long version)
        => new(
            securityId,
            "Equity",
            SecurityStatusDto.Active,
            displayName,
            "USD",
            "Ticker",
            "ACME",
            JsonSerializer.SerializeToElement(new
            {
                displayName,
                currency = "USD"
            }),
            JsonSerializer.SerializeToElement(new
            {
                shareClass = "Common"
            }),
            JsonSerializer.SerializeToElement(new
            {
                sourceSystem = "test",
                asOf = DateTimeOffset.UtcNow,
                updatedBy = "codex"
            }),
            version,
            DateTimeOffset.UtcNow.AddDays(-1),
            null,
            new[]
            {
                new SecurityIdentifierDto(SecurityIdentifierKind.Ticker, "ACME", true, DateTimeOffset.UtcNow.AddDays(-1), null, null)
            },
            Array.Empty<SecurityAliasDto>());
}
