using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.SecurityMaster.Rebuild;

/// <summary>
/// Coordinates rebuilding Security Master projections across the universe or one asset class.
/// </summary>
public sealed class SecurityMasterRebuildOrchestrator
{
    private const string ProjectionName = "security_master_cache";

    private readonly ISecurityMasterEventStore _eventStore;
    private readonly ISecurityMasterStore _store;
    private readonly SecurityMasterProjectionCache _cache;
    private readonly SecurityMasterAggregateRebuilder _rebuilder;
    private readonly SecurityMasterProjectionService _projectionService;
    private readonly SecurityMasterOptions _options;
    private readonly ILogger<SecurityMasterRebuildOrchestrator> _logger;
    private readonly ISecurityMasterConflictService? _conflictService;
    private readonly ISecurityMasterTermsCapabilityVerifier _termsCapabilityVerifier;
    // A committed batch can be followed by a failed/cancelled readback. Its checkpoint must not
    // make a later invocation skip reconciliation of a nonempty cache left on the previous set.
    private int _cacheReadbackPending;
    private readonly SemaphoreSlim _rebuildGate = new(1, 1);
    // Mutated only under _rebuildGate. A restart takes the cold-cache full warm
    // path and scans the durable set. Keep only IDs between attempts.
    private readonly HashSet<Guid> _pendingConflictChecks = [];
    private int _pendingCount;

    public int PendingConflictChecks => Volatile.Read(ref _pendingCount);

    public SecurityMasterRebuildOrchestrator(
        ISecurityMasterEventStore eventStore,
        ISecurityMasterStore store,
        SecurityMasterProjectionCache cache,
        SecurityMasterAggregateRebuilder rebuilder,
        SecurityMasterProjectionService projectionService,
        SecurityMasterOptions options,
        ILogger<SecurityMasterRebuildOrchestrator> logger,
        ISecurityMasterConflictService? conflictService = null,
        ISecurityMasterTermsCapabilityVerifier? termsCapabilityVerifier = null)
    {
        _eventStore = eventStore;
        _store = store;
        _cache = cache;
        _rebuilder = rebuilder;
        _projectionService = projectionService;
        _options = options;
        _logger = logger;
        _conflictService = conflictService;
        // As on the command boundary: a configured writer cannot bypass the floor by omitting the
        // optional dependency, and an unconfigured graph does no persistence work.
        _termsCapabilityVerifier = termsCapabilityVerifier ?? new SecurityMasterTermsCapabilityVerifier(options, logger);
    }

    public async Task RebuildAsync(CancellationToken ct = default)
    {
        await _rebuildGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await RebuildCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _rebuildGate.Release();
        }
    }

    private async Task RebuildCoreAsync(CancellationToken ct)
    {
        var checkpoint = await _store.GetCheckpointAsync(ProjectionName, ct).ConfigureAwait(false);
        var latestSequence = await _eventStore.GetLatestSequenceAsync(ct).ConfigureAwait(false);

        if (!_options.PreloadProjectionCache)
        {
            // Scoped rebuilds can leave deferred checks even on nodes without a warm cache.
            await RetryDeferredConflictDetectionAsync(ct).ConfigureAwait(false);
            _logger.LogInformation("Security master rebuild skipped because preload is disabled.");
            return;
        }

        if (checkpoint is null || _cache.Count == 0 || Volatile.Read(ref _cacheReadbackPending) != 0)
        {
            // The cache must catch up with the committed batch before the cancellable conflict
            // scan: the checkpoint has already advanced, so a cancellation escaping the scan
            // would otherwise leave a nonempty cache permanently stale — the next rebuild takes
            // the checkpoint-current path and never revisits these records. The replacement
            // capture opens before the durable read, so a local write upserted during the read,
            // rebuild or persist is replayed into the swap instead of being dropped.
            // A rebuild persists terms-carrying projections, so the terms capability floor is
            // verified first, before any connection or capture opens (ADR-025).
            await _termsCapabilityVerifier.VerifyAsync(ct).ConfigureAwait(false);
            var rebuiltRecords = await _cache.ReplaceAllAsync(
                async token =>
                {
                    var records = await _projectionService.BuildWarmSetAsync(token).ConfigureAwait(false);
                    Interlocked.Exchange(ref _cacheReadbackPending, 1);
                    // The full warm persists what the bare adapter decode returns, as the scoped and
                    // incremental paths persist SecurityMasterAggregateRebuilder.RebuildAsync output:
                    // declare the family on each row first, because migration 068's
                    // ck_securities_terms_format_declared refuses an untagged row (ADR-024 amendment
                    // 2026-11-13). The rows are decoded from event history, so the frozen legacy
                    // classifier decides the family. Only the in-memory rows are tagged; no event is rewritten.
                    var persistable = records
                        .Select(static record => record with
                        {
                            AssetSpecificTerms = SecurityTermsLegacyEventClassifier.StampDeclaredFormat(record.AssetSpecificTerms)
                        })
                        .ToArray();
                    await _store.PersistProjectionBatchAsync(ProjectionName, latestSequence, persistable, token).ConfigureAwait(false);
                    // A newer writer may have committed after BuildWarmSet read. The durable
                    // version guard skips our stale rows; publish the effective committed set,
                    // including its membership, rather than reinstalling the prepared snapshot.
                    return await _store.LoadAllAsync(token).ConfigureAwait(false);
                },
                ct).ConfigureAwait(false);
            Interlocked.Exchange(ref _cacheReadbackPending, 0);
            await TryRecordConflictsAsync(rebuiltRecords, ct).ConfigureAwait(false);
            await RetryDeferredConflictDetectionAsync(ct).ConfigureAwait(false);
            _logger.LogInformation(
                "Security master rebuild performed full warm and checkpointed sequence {Sequence}",
                latestSequence);
            return;
        }

        if (checkpoint.Value >= latestSequence)
        {
            await RetryDeferredConflictDetectionAsync(ct).ConfigureAwait(false);
            _logger.LogInformation(
                "Security master rebuild is already up to date at sequence {Sequence}",
                checkpoint.Value);
            return;
        }

        var cursor = checkpoint.Value;
        while (cursor < latestSequence)
        {
            var events = await _eventStore.LoadSinceSequenceAsync(cursor, _options.ProjectionReplayBatchSize, ct).ConfigureAwait(false);
            if (events.Count == 0)
            {
                break;
            }

            // A rebuild reads the security's whole history, so one per security covers every event
            // it has in this batch.
            var securityIds = new HashSet<Guid>();
            foreach (var @event in events)
            {
                if (@event.GlobalSequence is not { } sequence || sequence <= cursor)
                    throw new InvalidDataException($"Security Master replay did not advance beyond sequence {cursor}. Check the retained batch before retrying.");
                securityIds.Add(@event.SecurityId);
                cursor = sequence;
            }

            var rebuiltRecords = new List<SecurityProjectionRecord>(securityIds.Count);
            foreach (var securityId in securityIds)
            {
                var projectionSeed = await _store.GetProjectionAsync(securityId, ct).ConfigureAwait(false);
                var rebuilt = await _rebuilder.RebuildAsync(securityId, projectionSeed, ct).ConfigureAwait(false);
                if (rebuilt is not null)
                {
                    rebuiltRecords.Add(rebuilt);
                }
            }

            // A fresh floor check per persisted batch, before the batch's own connection opens.
            await _termsCapabilityVerifier.VerifyAsync(ct).ConfigureAwait(false);
            Interlocked.Exchange(ref _cacheReadbackPending, 1);
            await _store.PersistProjectionBatchAsync(ProjectionName, cursor, rebuiltRecords, ct).ConfigureAwait(false);
            var persistedRecords = await ReadBackProjectionsAsync(rebuiltRecords, ct).ConfigureAwait(false);
            // The cache must catch up with the committed batch before the cancellable conflict
            // scan: the checkpoint has already advanced, so a cancellation escaping the scan
            // would otherwise leave these records permanently stale in a nonempty cache — the
            // next rebuild takes the checkpoint-current path and never revisits them.
            foreach (var persisted in persistedRecords)
            {
                _cache.Upsert(persisted);
            }
            Interlocked.Exchange(ref _cacheReadbackPending, 0);

            await TryRecordConflictsAsync(persistedRecords, ct).ConfigureAwait(false);
        }

        await RetryDeferredConflictDetectionAsync(ct).ConfigureAwait(false);

        _logger.LogInformation(
            "Security master rebuild replayed events through sequence {Sequence} using batch size {BatchSize}",
            cursor,
            _options.ProjectionReplayBatchSize);
    }

    /// <summary>
    /// Rebuilds ONLY the securities whose stored projection carries <paramref name="assetClass"/>,
    /// bounding the rebuild cost to that class's population instead of a full shared replay. The
    /// shared replay checkpoint is deliberately untouched — the scoped rebuild is a repair/refresh
    /// of one class's projections (event-stream fold, store upsert, cache upsert), not a
    /// stream-cursor advance, so it can never mark unrelated classes' events as replayed.
    /// Returns the number of projections rebuilt.
    /// </summary>
    public async Task<int> RebuildAssetClassAsync(string assetClass, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assetClass);
        await _rebuildGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await RebuildAssetClassCoreAsync(assetClass, ct).ConfigureAwait(false);
        }
        finally
        {
            _rebuildGate.Release();
        }
    }

    /// <summary>Run the same guarded rebuild, readback and conflict checks for one security only.</summary>
    internal async Task<bool> RebuildSecurityAsync(Guid securityId, string assetClass, CancellationToken ct)
    {
        await _rebuildGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var seed = await _store.GetProjectionAsync(securityId, ct).ConfigureAwait(false);
            return seed is not null && await RebuildAssetClassCoreAsync(assetClass, ct, [seed]).ConfigureAwait(false) == 1;
        }
        finally
        {
            _rebuildGate.Release();
        }
    }

    private async Task<int> RebuildAssetClassCoreAsync(string assetClass, CancellationToken ct,
        IReadOnlyList<SecurityProjectionRecord>? seeds = null)
    {
        seeds ??= await _store.LoadAllAsync(ct).ConfigureAwait(false);
        var rebuiltRecords = await _rebuilder.RebuildManyAsync(
            seeds.Where(seed => string.Equals(seed.AssetClass, assetClass, StringComparison.OrdinalIgnoreCase)).ToArray(),
            ct).ConfigureAwait(false);

        // The scoped rebuild upserts terms-carrying projections: verify the floor before the first write.
        await _termsCapabilityVerifier.VerifyAsync(ct).ConfigureAwait(false);
        var readbackWasPending = Interlocked.Exchange(ref _cacheReadbackPending, 1);
        foreach (var rebuilt in rebuiltRecords)
        {
            ct.ThrowIfCancellationRequested();
            // Scoped commits are independent. Even a cancelled or failed response may
            // follow a durable write, so remember every attempted subject before I/O.
            if (_conflictService is not null && _pendingConflictChecks.Add(rebuilt.SecurityId))
                Volatile.Write(ref _pendingCount, _pendingConflictChecks.Count);
            await _store.UpsertProjectionAsync(rebuilt, ct).ConfigureAwait(false);
        }
        var persistedRecords = await ReadBackProjectionsAsync(rebuiltRecords, ct).ConfigureAwait(false);
        foreach (var persisted in persistedRecords)
        {
            _cache.Upsert(persisted);
        }
        if (readbackWasPending == 0)
            Interlocked.Exchange(ref _cacheReadbackPending, 0);

        await TryRecordConflictsAsync(persistedRecords, ct).ConfigureAwait(false);
        await RetryDeferredConflictDetectionAsync(ct).ConfigureAwait(false);

        _logger.LogInformation(
            "Security master scoped rebuild refreshed {Count} projection(s) for asset class {AssetClass}",
            rebuiltRecords.Count,
            assetClass);
        return rebuiltRecords.Count;
    }

    private async Task<IReadOnlyList<SecurityProjectionRecord>> ReadBackProjectionsAsync(
        IReadOnlyList<SecurityProjectionRecord> preparedRecords, CancellationToken ct)
    {
        var securityIds = preparedRecords.Select(record => record.SecurityId).Distinct().ToArray();
        if (_store is ISecurityProjectionBatchReader batch)
        {
            var current = await batch.GetProjectionsAsync(securityIds, ct).ConfigureAwait(false);
            foreach (var missing in securityIds.Except(current.Select(record => record.SecurityId)))
                _cache.Remove(missing);
            return current;
        }

        var persistedRecords = new List<SecurityProjectionRecord>(preparedRecords.Count);
        foreach (var securityId in securityIds)
        {
            var persisted = await _store.GetProjectionAsync(securityId, ct).ConfigureAwait(false);
            if (persisted is null)
                _cache.Remove(securityId);
            else
                persistedRecords.Add(persisted);
        }
        return persistedRecords;
    }

    // Register the committed population before the cancellable call. A stale
    // checkpoint cannot tell us whether conflict detection actually completed.
    private async Task TryRecordConflictsAsync(IReadOnlyList<SecurityProjectionRecord> records, CancellationToken ct)
    {
        if (_conflictService is null || records.Count == 0)
            return;
        _pendingConflictChecks.UnionWith(records.Select(row => row.SecurityId));
        Volatile.Write(ref _pendingCount, _pendingConflictChecks.Count);
        try
        {
            await _conflictService.RecordConflictsForProjectionsAsync(records, ct).ConfigureAwait(false);
            CompleteChecks(records);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Conflict detection deferred for {SecurityCount} rebuilt securities", records.Count);
        }
    }

    private void CompleteChecks(IReadOnlyList<SecurityProjectionRecord> records)
    {
        _pendingConflictChecks.ExceptWith(records.Select(row => row.SecurityId));
        Volatile.Write(ref _pendingCount, _pendingConflictChecks.Count);
    }

    // Retry once per invocation, even when the checkpoint is current. Always reload
    // the latest committed version and bound memory by the configured replay batch.
    private async Task RetryDeferredConflictDetectionAsync(CancellationToken ct)
    {
        if (_conflictService is null || _pendingConflictChecks.Count == 0)
            return;

        foreach (var ids in _pendingConflictChecks.ToArray().Chunk(Math.Max(1, _options.ProjectionReplayBatchSize)))
        {
            var records = new List<SecurityProjectionRecord>(ids.Length);
            foreach (var id in ids)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var current = await _store.GetProjectionAsync(id, ct).ConfigureAwait(false);
                    if (current is not null)
                    {
                        if (Volatile.Read(ref _cacheReadbackPending) != 0)
                            _cache.Upsert(current);
                        records.Add(current);
                    }
                    else
                    {
                        _pendingConflictChecks.Remove(id);
                        Volatile.Write(ref _pendingCount, _pendingConflictChecks.Count);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "Conflict detection still pending for security {SecurityId}. Retry rebuild or refresh conflicts.", id);
                }
            }

            if (records.Count == 0)
                continue;
            try
            {
                await _conflictService.RecordConflictsForProjectionsAsync(records, ct).ConfigureAwait(false);
                CompleteChecks(records);
                _logger.LogInformation("Deferred conflict detection completed for {SecurityCount} securities", records.Count);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Conflict detection still pending for {SecurityCount} rebuilt securities. Retry rebuild or refresh conflicts.", records.Count);
            }
        }
    }
}
