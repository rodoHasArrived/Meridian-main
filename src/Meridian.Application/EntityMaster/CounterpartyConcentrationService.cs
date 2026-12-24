using Meridian.Contracts.EntityMaster;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Application.EntityMaster;

/// <summary>
/// ADR-033 stage 1 consumer, the counterparty counterpart of <see cref="IssuerConcentrationService"/>:
/// groups the fund's OTC credit exposure by the ultimate parent of each master agreement's linked
/// counterparty as of the valuation date. Exposure is read from the latest exposure snapshot of each netting
/// set for the date. Agreements without a counterparty entity link are reported as unlinked, never dropped
/// and never blocked; incompletely marked and missing valuations are listed and left out of every total.
/// </summary>
public sealed class CounterpartyConcentrationService
{
    private readonly IOtcContractStore? _contracts;
    private readonly IOtcCollateralStore? _snapshots;
    private readonly IEntityMasterStore? _entityMaster;

    /// <param name="contracts">The OTC contract store; without one no concentration is computed.</param>
    /// <param name="snapshots">The store holding exposure snapshots; without one no concentration is computed.</param>
    /// <param name="entityMaster">The entity master; without one no concentration is computed.</param>
    public CounterpartyConcentrationService(IOtcContractStore? contracts, IOtcCollateralStore? snapshots, IEntityMasterStore? entityMaster)
    {
        _contracts = contracts;
        _snapshots = snapshots;
        _entityMaster = entityMaster;
    }

    /// <summary>The concentration as of <paramref name="asOf"/>, or null when the host lacks a store it needs.</summary>
    public async Task<CounterpartyConcentrationReport?> ComputeAsync(DateOnly asOf, CancellationToken ct = default)
    {
        if (asOf == default)
            throw new ArgumentException("A counterparty concentration states the date it reports.", nameof(asOf));
        if (_contracts is null || _snapshots is null || _entityMaster is null)
            return null;

        var groups = new Dictionary<(Guid Parent, string Currency), GroupAccumulator>();
        var unlinked = new Dictionary<string, GroupAccumulator>(StringComparer.Ordinal);
        var notValued = new SortedSet<Guid>();
        var incomplete = new SortedSet<Guid>();
        var parentCache = new Dictionary<Guid, LegalEntityDto?>();

        var agreements = await _contracts.ListMasterAgreementsAsync(null, ct).ConfigureAwait(false);
        foreach (var agreement in agreements.OrderBy(static item => item.AgreementId))
        {
            ct.ThrowIfCancellationRequested();
            LegalEntityDto? ultimate = null;
            if (agreement.CounterpartyEntityId is { } counterpartyId)
            {
                if (!parentCache.TryGetValue(counterpartyId, out ultimate))
                {
                    ultimate = await _entityMaster.GetUltimateParentAsync(counterpartyId, asOf, ct).ConfigureAwait(false);
                    parentCache[counterpartyId] = ultimate;
                }
            }

            foreach (var nettingSetId in await _contracts.ListNettingSetIdsAsync(agreement.AgreementId, ct).ConfigureAwait(false))
            {
                var snapshot = (await _snapshots.ListExposureSnapshotsAsync(nettingSetId, asOf, latestVersionOnly: true, ct).ConfigureAwait(false))
                    .Where(item => item.AsOfDate == asOf)
                    .MaxBy(static item => item.Version);
                if (snapshot is null)
                {
                    notValued.Add(nettingSetId);
                    continue;
                }

                if (!CounterpartyConcentrationRules.IsFullyMarked(snapshot))
                {
                    incomplete.Add(nettingSetId);
                    continue;
                }

                var exposure = CounterpartyConcentrationRules.CreditExposure(snapshot);
                GroupAccumulator accumulator;
                if (ultimate is null)
                {
                    if (!unlinked.TryGetValue(snapshot.Currency, out accumulator!))
                        unlinked[snapshot.Currency] = accumulator = new GroupAccumulator(null);
                }
                else if (!groups.TryGetValue((ultimate.EntityId, snapshot.Currency), out accumulator!))
                {
                    groups[(ultimate.EntityId, snapshot.Currency)] = accumulator = new GroupAccumulator(ultimate.LegalName);
                }

                accumulator.Add(exposure, agreement.CounterpartyEntityId, agreement.AgreementId, nettingSetId);
            }
        }

        return new CounterpartyConcentrationReport(
            asOf,
            groups
                .Select(static pair => new CounterpartyConcentrationGroupDto(
                    pair.Key.Parent,
                    pair.Value.LegalName!,
                    pair.Key.Currency,
                    pair.Value.Exposure,
                    pair.Value.Counterparties.ToArray(),
                    pair.Value.Agreements.ToArray(),
                    pair.Value.NettingSets.ToArray()))
                .OrderBy(static group => group.Currency, StringComparer.Ordinal)
                .ThenByDescending(static group => group.CreditExposure)
                .ThenBy(static group => group.LegalName, StringComparer.Ordinal)
                .ThenBy(static group => group.UltimateParentEntityId)
                .ToArray(),
            unlinked
                .OrderBy(static pair => pair.Key, StringComparer.Ordinal)
                .Select(static pair => new CounterpartyUnlinkedExposureDto(pair.Key, pair.Value.Exposure, pair.Value.Agreements.ToArray(), pair.Value.NettingSets.ToArray()))
                .ToArray(),
            notValued.ToArray(),
            incomplete.ToArray());
    }

    private sealed class GroupAccumulator(string? legalName)
    {
        public string? LegalName { get; } = legalName;
        public decimal Exposure { get; private set; }
        public SortedSet<Guid> Counterparties { get; } = [];
        public SortedSet<Guid> Agreements { get; } = [];
        public SortedSet<Guid> NettingSets { get; } = [];

        public void Add(decimal exposure, Guid? counterparty, Guid agreement, Guid nettingSet)
        {
            Exposure += exposure;
            if (counterparty is { } id)
                Counterparties.Add(id);
            Agreements.Add(agreement);
            NettingSets.Add(nettingSet);
        }
    }
}
