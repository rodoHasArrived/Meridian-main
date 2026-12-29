using System.Runtime.CompilerServices;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;

namespace Meridian.Application.SecurityMaster.Rebuild;

/// <summary>
/// Reconstructs security economic definitions and corporate actions from retained events.
/// </summary>
public sealed class SecurityMasterAggregateRebuilder
{
    private readonly ISecurityMasterEventStore _eventStore;
    private readonly ISecurityMasterSnapshotStore _snapshotStore;

    /// <summary>
    /// Returns all corporate action events for a security in ascending ex-date order,
    /// folding the separate CorpActEvent stream into the aggregate view for a security.
    /// </summary>
    public Task<IReadOnlyList<CorporateActionDto>> GetCorporateActionsAsync(
        Guid securityId,
        CancellationToken ct = default)
        => _eventStore.LoadCorporateActionsAsync(securityId, ct);

    public SecurityMasterAggregateRebuilder(
        ISecurityMasterEventStore eventStore,
        ISecurityMasterSnapshotStore snapshotStore)
    {
        _eventStore = eventStore ?? throw new ArgumentNullException(nameof(eventStore));
        _snapshotStore = snapshotStore ?? throw new ArgumentNullException(nameof(snapshotStore));
    }

    public async Task<SecurityEconomicDefinitionRecord?> RebuildEconomicDefinitionAsync(
        Guid securityId,
        SecurityProjectionRecord? projectionWithAliases,
        CancellationToken ct = default)
        => (await ReadEconomicStateAsync(securityId, projectionWithAliases, ct).ConfigureAwait(false)).Definition;

    /// <summary>
    /// <see cref="RebuildEconomicDefinitionAsync"/> for many projections, in their order. Stores
    /// that can batch are read once per group for snapshots and once for the events after them;
    /// other stores are read one security at a time. Only one group's history is held at a time.
    /// <paramref name="seeds"/> must hold each security once.
    /// </summary>
    internal async IAsyncEnumerable<(SecurityProjectionRecord Seed, SecurityEconomicDefinitionRecord? Definition)>
        RebuildEconomicDefinitionsAsync(
            IReadOnlyList<SecurityProjectionRecord> seeds,
            [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (_snapshotStore is not ISecuritySnapshotBatchReader snapshotReader
            || _eventStore is not ISecurityEventTailBatchReader eventReader)
        {
            foreach (var seed in seeds)
                yield return (seed, await RebuildEconomicDefinitionAsync(seed.SecurityId, seed, ct).ConfigureAwait(false));
            yield break;
        }

        foreach (var group in seeds.Chunk(ICurrentSecurityBatchReader.MaxBatchSize))
        {
            // Snapshots first: an event committed between the two reads is then still in the tail.
            var ids = group.Select(static seed => seed.SecurityId).ToArray();
            var snapshots = await snapshotReader.LoadManyAsync(ids, ct).ConfigureAwait(false);
            var tails = await eventReader.LoadTailsAsync(
                ids.ToDictionary(static id => id, id => snapshots.GetValueOrDefault(id)?.Version), ct).ConfigureAwait(false);
            foreach (var seed in group)
            {
                ct.ThrowIfCancellationRequested();
                yield return (seed, Replay(snapshots.GetValueOrDefault(seed.SecurityId), tails[seed.SecurityId], seed));
            }
        }
    }

    // An amendment needs the same read of the complete event history to establish whether
    // an approved revision already committed, including events covered by a snapshot.
    internal async Task<(SecurityEconomicDefinitionRecord? Definition, IReadOnlyList<SecurityMasterEventEnvelope> History)>
        ReadEconomicStateAsync(Guid securityId, SecurityProjectionRecord? projectionWithAliases, CancellationToken ct)
    {
        var snapshot = await _snapshotStore.LoadAsync(securityId, ct).ConfigureAwait(false);
        var events = await _eventStore.LoadAsync(securityId, ct).ConfigureAwait(false);
        return (Replay(snapshot, events, projectionWithAliases), events);
    }

    private static SecurityEconomicDefinitionRecord? Replay(
        SecuritySnapshotRecord? snapshot,
        IEnumerable<SecurityMasterEventEnvelope> events,
        SecurityProjectionRecord? projectionWithAliases)
    {
        SecurityEconomicDefinitionRecord? rebuilt = snapshot is null
            ? null
            : SecurityMasterMapping.FromEconomicPayload(snapshot.Payload);
        foreach (var @event in events.Where(e => snapshot is null || e.StreamVersion > snapshot.Version))
        {
            rebuilt = SecurityMasterMapping.FromEventEnvelope(@event);
        }

        if (rebuilt is null && projectionWithAliases is not null)
            rebuilt = SecurityEconomicDefinitionAdapter.ToEconomicRecord(projectionWithAliases);
        return rebuilt;
    }

    /// <summary>
    /// Rebuilds from the last retained stream version whose stored event timestamp is at or before
    /// <paramref name="asOfUtc"/>. Every payload carries the full definition. Returns <c>null</c>
    /// when the stream has no timestamp-eligible event; projection-only securities fall back to
    /// the supplied current projection. Event timestamps may precede lock waits and commit, so this
    /// selects eligible rows read now and does not reconstruct historical transaction visibility.
    /// </summary>
    public async Task<SecurityProjectionRecord?> RebuildAsOfAsync(
        Guid securityId,
        DateTimeOffset asOfUtc,
        SecurityProjectionRecord? projectionWithAliases,
        CancellationToken ct = default)
    {
        var events = await _eventStore.LoadAsync(securityId, ct).ConfigureAwait(false);
        if (events.Count == 0)
        {
            return projectionWithAliases;
        }

        SecurityEconomicDefinitionRecord? rebuilt = null;
        foreach (var @event in events.Where(e => e.EventTimestamp <= asOfUtc))
        {
            rebuilt = SecurityMasterMapping.FromEventEnvelope(@event);
        }

        return rebuilt is null
            ? null
            : SecurityEconomicDefinitionAdapter.ToProjection(rebuilt, projectionWithAliases?.Aliases);
    }

    /// <summary>
    /// Rebuilds only from retained events with stored timestamps at or before <paramref name="asOfUtc"/>,
    /// returning <c>null</c> when no eligible event is read. Projection-only current definitions
    /// are never substituted. Aliases must satisfy their stored recording and valid-time cutoffs;
    /// their enabled state is preserved for downstream resolution policy. Callers supply the
    /// aliases as recorded at the cutoff (<see cref="ISecurityMasterStore.GetAliasesRecordedAsOfAsync"/>)
    /// so current alias rows cannot replace the retained revisions. These timestamps are not commit
    /// receipts: later commits can change repeated results for the same cutoff, and the event/alias
    /// reads do not share a single historical transaction snapshot.
    /// </summary>
    public async Task<SecurityProjectionRecord?> RebuildRecordedAsOfAsync(
        Guid securityId,
        DateTimeOffset asOfUtc,
        SecurityProjectionRecord? projectionWithAliases,
        CancellationToken ct = default,
        IReadOnlyList<SecurityAliasDto>? aliasesRecordedAtCutoff = null)
    {
        var events = await _eventStore.LoadAsync(securityId, ct).ConfigureAwait(false);
        SecurityEconomicDefinitionRecord? rebuilt = null;
        foreach (var @event in events.Where(e => e.EventTimestamp <= asOfUtc))
        {
            rebuilt = SecurityMasterMapping.FromEventEnvelope(@event);
        }

        var aliasesAsOf = (aliasesRecordedAtCutoff ?? projectionWithAliases?.Aliases)
            ?.Where(alias => alias.CreatedAt <= asOfUtc
                            && alias.ValidFrom <= asOfUtc
                            && (!alias.ValidTo.HasValue || alias.ValidTo.Value > asOfUtc))
            .ToArray();

        return rebuilt is null
            ? null
            : SecurityEconomicDefinitionAdapter.ToProjection(rebuilt, aliasesAsOf);
    }

    public async Task<SecurityProjectionRecord?> RebuildAsync(
        Guid securityId,
        SecurityProjectionRecord? projectionWithAliases,
        CancellationToken ct = default)
    {
        var rebuilt = await RebuildEconomicDefinitionAsync(securityId, projectionWithAliases, ct).ConfigureAwait(false);
        return rebuilt is null ? null : ToPersistableProjection(rebuilt, projectionWithAliases);
    }

    /// <summary>
    /// <see cref="RebuildAsync"/> for many projections, in their order, reading history in groups
    /// where the stores can. <paramref name="seeds"/> must hold each security once.
    /// </summary>
    internal async Task<IReadOnlyList<SecurityProjectionRecord>> RebuildManyAsync(
        IReadOnlyList<SecurityProjectionRecord> seeds, CancellationToken ct)
    {
        var results = new List<SecurityProjectionRecord>(seeds.Count);
        await foreach (var (seed, definition) in RebuildEconomicDefinitionsAsync(seeds, ct).ConfigureAwait(false))
        {
            if (definition is not null)
                results.Add(ToPersistableProjection(definition, seed));
        }
        return results;
    }

    private static SecurityProjectionRecord ToPersistableProjection(
        SecurityEconomicDefinitionRecord rebuilt, SecurityProjectionRecord? projectionWithAliases)
    {
        // The rebuild path's last in-memory step before the orchestrator persists the row (ADR-024
        // amendment 2026-11-13). Replayed events already decode with tagged retained terms
        // (SecurityMasterMapping.FromEconomicPayload); this also covers a profile envelope recovered
        // from the economic document and a projection-only security folded back from its stored,
        // possibly untagged row. The terms come from event history, so the frozen legacy classifier
        // decides the family. Only the in-memory row is tagged; no event is rewritten.
        var projection = SecurityEconomicDefinitionAdapter.ToProjection(
            rebuilt,
            projectionWithAliases?.Aliases);
        return projection with
        {
            AssetSpecificTerms = SecurityTermsLegacyEventClassifier.StampDeclaredFormat(projection.AssetSpecificTerms)
        };
    }
}
