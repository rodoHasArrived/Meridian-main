using Meridian.Application.SecurityMaster.Rebuild;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Treasury;
using Meridian.Instruments.MoneyMarketFunds;
using Meridian.Storage.SecurityMaster;

namespace Meridian.Application.SecurityMaster;

/// <summary>Keep fund reference data with the securities that own the terms. Treasury owns liquidity overrides.</summary>
internal sealed class SecurityMasterMoneyMarketFundDirectory(
    ISecurityMasterStore store, ISecurityMasterEventStore events,
    SecurityMasterRebuildOrchestrator rebuild, TimeProvider? clock = null) : IMoneyMarketFundDirectory
{
    private readonly IMoneyMarketFundProjectionReader _rows = store as IMoneyMarketFundProjectionReader
        ?? throw new ArgumentException("The configured store cannot read money market fund projections.", nameof(store));

    public async Task<IReadOnlyList<MmfDetailDto>> ReadMoneyMarketFundsAsync(Guid? securityId, CancellationToken ct)
    {
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var rows = await _rows.ReadMoneyMarketFundRowsAsync(securityId, ct).ConfigureAwait(false);
        if (rows.Count == 0)
            return [];

        // Current projection versions can already include a scheduled change. Use one batched
        // history read and the master valid-time rule, bounded by the version we actually read.
        var ids = rows.Where(row => row.EffectiveFrom <= now && row.Status == "Active")
            .ToDictionary(row => row.SecurityId, _ => (long?)null);
        var histories = ids.Count > 0 && events is ISecurityEventTailBatchReader batch
            ? await batch.LoadTailsAsync(ids, ct).ConfigureAwait(false) : null;
        var results = new List<MmfDetailDto>(rows.Count);
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (row.EffectiveFrom > now)
                continue;
            if (row.Status != "Active" || row.EffectiveTo <= now)
            {
                results.Add(row with { Status = "Inactive", IsSweepEligible = false });
                continue;
            }

            var history = histories is null ? await events.LoadAsync(row.SecurityId, ct).ConfigureAwait(false)
                : histories[row.SecurityId].ToArray();
            if (history.Count == 0)
            {
                // Legacy projection-only securities have no scheduled event history.
                results.Add(row);
                continue;
            }
            var current = SecurityMasterValidTimeQuery.SelectAsOf(row.SecurityId,
                history.Where(item => item.StreamVersion <= row.Version).ToArray(), now, now);
            if (current is null || current.Definition.Status != SecurityStatusDto.Active)
                continue;
            // A dated DTO always describes the start of its governing economic segment.
            results.Add(current.StreamVersion == row.Version
                ? row with { EffectiveFrom = current.AssertedValidFrom }
                : SecurityMasterMapping.ToFundDetail(row, current));
        }
        return results;
    }

    public async Task<long?> RebuildFundAsync(Guid securityId, CancellationToken ct)
    {
        if (!await rebuild.RebuildSecurityAsync(securityId, "MoneyMarketFund", ct).ConfigureAwait(false))
            return null;
        var persisted = await _rows.ReadMoneyMarketFundRowsAsync(securityId, ct).ConfigureAwait(false);
        return persisted.SingleOrDefault()?.Version;
    }
}

internal static partial class SecurityMasterMapping
{
    internal static MmfDetailDto ToFundDetail(MmfDetailDto row, SecurityTermsAsOf current)
    {
        var detail = SecurityMasterValidTimeQuery.ToDetail(current.Definition);
        var terms = new SchemaBoundTerms("MoneyMarketFund", detail.AssetSpecificTerms, SecurityKindMappingMode.Read);
        return row with
        {
            DisplayName = detail.DisplayName,
            Currency = detail.Currency,
            FundFamily = terms.OptionalString("fundFamily")?.Trim().ToUpperInvariant(),
            IsSweepEligible = terms.OptionalBoolean("sweepEligible") ?? false,
            WeightedAverageMaturityDays = terms.OptionalInt("weightedAverageMaturityDays"),
            HasLiquidityFee = terms.OptionalBoolean("liquidityFeeEligible") ?? false,
            Version = current.StreamVersion,
            EffectiveFrom = current.AssertedValidFrom
        };
    }
}
