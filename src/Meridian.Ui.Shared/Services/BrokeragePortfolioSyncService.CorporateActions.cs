using Meridian.Contracts.Workstation;
using Meridian.Execution.Sdk;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Retains broker-reported corporate actions in the activity history. Adapters report splits, mergers
/// and dividends as typed activities rather than <see cref="BrokerageActivitySnapshotDto.CorporateActions"/>,
/// so both are read. The latest-sync projection is unchanged: its readers already count dividends
/// from the cash rows, and adding them twice would double them.
/// </summary>
public sealed partial class BrokeragePortfolioSyncService
{
    /// <summary>
    /// Every corporate action a sync has observed for the account, deduplicated by provider event id.
    /// Null when the retained history carries no corporate-action evidence at all, which is not the
    /// same as an account that had none.
    /// </summary>
    public async Task<IReadOnlyList<FundAccountBrokerageCorporateActionDto>?> GetCorporateActionHistoryAsync(
        Guid fundAccountId,
        CancellationToken ct = default)
        => (await LoadActivityHistoryForActiveLinkAsync(fundAccountId, ct).ConfigureAwait(false))?.CorporateActions;

    private static FundAccountBrokerageCorporateActionDto[]? MapCorporateActions(
        BrokerageActivitySnapshotDto? current, BrokerageActivitySnapshotDto activity)
    {
        // The retained inbox turns an adapter that reports no typed activity into empty lists. Only the
        // provider's own response says whether it reports corporate actions at all.
        if (current is not { CorporateActions: not null } and not { Activities: not null }
            && activity is { CorporateActions: null or { Count: 0 }, Activities: null or { Count: 0 } })
            return null;
        // A typed activity states the subtype explicitly, so it wins over an untyped copy of the same event.
        return (activity.CorporateActions ?? []).Select(static action => new FundAccountBrokerageCorporateActionDto(
                action.EventId, action.EventType, action.Symbol, action.EffectiveDate, action.ExDate, action.Amount,
                action.Quantity, action.Factor, action.Currency, action.Description))
            .Concat((activity.Activities ?? []).Where(static item => IsCorporateAction(item.Subtype))
                .Select(static item => new FundAccountBrokerageCorporateActionDto(
                    item.EventId, item.Subtype.ToString(), item.Symbol,
                    DateOnly.FromDateTime(item.EffectiveAt.UtcDateTime), ExDate: null, item.NetAmount, item.Quantity,
                    Factor: null, item.Currency, item.Description)))
            .Where(static action => !string.IsNullOrWhiteSpace(action.EventId))
            .GroupBy(static action => action.EventId, StringComparer.Ordinal)
            .Select(static group => group.Last())
            .ToArray();
    }

    private static FundAccountBrokerageCorporateActionDto[]? MergeCorporateActions(
        IReadOnlyList<FundAccountBrokerageCorporateActionDto>? existing,
        IReadOnlyList<FundAccountBrokerageCorporateActionDto>? observed)
        => existing is null && observed is null ? null
            : (existing ?? []).Concat(observed ?? [])
                .GroupBy(static action => action.EventId, StringComparer.Ordinal)
                .Select(static group => group.Last())
                .OrderBy(static action => action.EffectiveDate)
                .ThenBy(static action => action.EventId, StringComparer.Ordinal)
                .ToArray();

    private static bool IsCorporateAction(BrokerageActivitySubtype subtype) => subtype is
        BrokerageActivitySubtype.CashDividend or BrokerageActivitySubtype.StockDividend
        or BrokerageActivitySubtype.CapitalGainDistribution or BrokerageActivitySubtype.ReturnOfCapital
        or BrokerageActivitySubtype.DividendWithholding or BrokerageActivitySubtype.StockSplit
        or BrokerageActivitySubtype.Merger or BrokerageActivitySubtype.Spinoff
        or BrokerageActivitySubtype.SymbolChange or BrokerageActivitySubtype.Reorganization;
}
