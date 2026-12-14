using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Shared.Services;

// Brokerage performance read: the existing cash-adjusted figure plus W10-PERF-001 return figures
// from the shared kernel. Split from BrokeragePortfolioSyncService.cs to keep that file under the
// no-new-god-file cap.
public sealed partial class BrokeragePortfolioSyncService
{
    public async Task<BrokeragePortfolioPerformanceDto> GetPerformanceAsync(
        Guid fundAccountId,
        DateOnly? from,
        DateOnly? to,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var projection = await LoadProjectionAsync(fundAccountId, ct).ConfigureAwait(false);
        var timeline = await GetBalanceHistoryAsync(fundAccountId, from, to, ct).ConfigureAwait(false);
        var warnings = new List<string>();
        if (projection is null && timeline.Count == 0)
            warnings.Add("No current brokerage sync projection exists for this fund account.");
        if (timeline.Count < 2)
            warnings.Add("At least two balance snapshots are required for cash-adjusted performance.");

        // An unbounded request must not subtract every historical deposit from the change between
        // two recent valuations. Keep the existing inclusive cash-adjusted convention inside the
        // actual snapshot window. The shared return kernel applies its own external-flow rules.
        var (cashEntries, usable) = await ReadCashEntriesAsync(
            projection,
            timeline.Count == 0 ? from : timeline.Min(static point => point.AsOfDate),
            timeline.Count == 0 ? to : timeline.Max(static point => point.AsOfDate),
            warnings, ct).ConfigureAwait(false);

        var currency = CashCurrency(timeline.FirstOrDefault()?.Currency);
        var blocked = projection is not null && !usable;
        if (projection is null && (File.Exists(BuildProjectionPath(fundAccountId)) || File.Exists(BuildCursorPath(fundAccountId))
            || timeline.Any(row => HasDisjointBalanceComponents(row.Source))))
        {
            warnings.Add("A prior sync exists but current brokerage evidence is unavailable. Sync the active link before measuring performance.");
            blocked = true;
        }
        if (projection is not null && (projection.Status.PortfolioReceived == false
            || projection.Balance is not { Cash: not null, Equity: not null }))
        {
            warnings.Add("The latest sync did not supply both cash and equity. Refresh the portfolio before measuring performance.");
            blocked = true;
        }
        if (await HasUnscopedBrokerBalancesAsync(fundAccountId, timeline, ct).ConfigureAwait(false))
        {
            warnings.Add("Balance history cannot be attributed to the current brokerage link. Select a narrower period.");
            blocked = true;
        }
        if (timeline.Count > 0 && (currency is null
            || timeline.Any(point => CashCurrency(point.Currency) != currency)
            || cashEntries.Any(entry => CashCurrency(entry.Currency) != currency)
            || (projection?.Balance is { } balance && CashCurrency(balance.Currency) != currency)))
        {
            warnings.Add("Performance requires one recognized currency across balances and cash activity. Review cash flow by currency.");
            blocked = true;
        }

        if (blocked || currency is null)
        {
            return new BrokeragePortfolioPerformanceDto(
                fundAccountId, projection?.Link.ProviderId, projection?.Link.ExternalAccountId,
                projection?.Link.AccountKind ?? BrokerageAccountKindDto.Unknown, from, to,
                HasSufficientHistory: false, BeginningEquity: null, EndingEquity: null, NetCashFlow: null,
                CashAdjustedReturn: null, CashAdjustedReturnPercent: null, Points: [], Warnings: warnings,
                ReturnFigures: [], SyncedAt: projection?.SyncedAt)
            { LinkId = projection?.Link.LinkId };
        }

        var cashByDate = cashEntries
            .GroupBy(static entry => DateOnly.FromDateTime(entry.PostedAt.UtcDateTime))
            .ToDictionary(static group => group.Key, static group => group.Sum(entry => entry.Amount));
        static decimal Equity(AccountBalanceSnapshotDto snapshot)
            => snapshot.CashBalance + (snapshot.SecuritiesMarketValue ?? 0m)
                + (HasDisjointBalanceComponents(snapshot.Source) ? snapshot.AccruedInterest ?? 0m : 0m);

        var points = timeline
            .OrderBy(static snapshot => snapshot.AsOfDate)
            .Select(snapshot => new BrokeragePortfolioPerformancePointDto(
                snapshot.AsOfDate,
                Equity(snapshot),
                snapshot.CashBalance,
                cashByDate.GetValueOrDefault(snapshot.AsOfDate),
                currency))
            .ToArray();

        var beginningEquity = points.Length >= 2 ? points[0].Equity : (decimal?)null;
        var endingEquity = points.Length >= 2 ? points[^1].Equity : (decimal?)null;
        var netCashFlow = cashEntries.Sum(static entry => entry.Amount);
        var cashAdjustedReturn = beginningEquity.HasValue && endingEquity.HasValue
            ? endingEquity.Value - beginningEquity.Value - netCashFlow
            : (decimal?)null;
        var cashAdjustedReturnPercent = cashAdjustedReturn.HasValue && beginningEquity.GetValueOrDefault() != 0m
            ? cashAdjustedReturn.Value / beginningEquity!.Value
            : (decimal?)null;

        return new BrokeragePortfolioPerformanceDto(
            FundAccountId: fundAccountId,
            ProviderId: projection?.Link.ProviderId,
            ExternalAccountId: projection?.Link.ExternalAccountId,
            AccountKind: projection?.Link.AccountKind ?? BrokerageAccountKindDto.Unknown,
            From: from,
            To: to,
            HasSufficientHistory: points.Length >= 2,
            BeginningEquity: beginningEquity,
            EndingEquity: endingEquity,
            NetCashFlow: netCashFlow,
            CashAdjustedReturn: cashAdjustedReturn,
            CashAdjustedReturnPercent: cashAdjustedReturnPercent,
            Points: points,
            Warnings: warnings,
            ReturnFigures: PerformanceReturnFigures.MeasureBrokerage(
                points.Select(point => (point.Date, point.Equity, currency)),
                cashEntries.Select(entry => entry with { Currency = currency }),
                currency),
            Currency: currency,
            SyncedAt: projection?.SyncedAt)
        { LinkId = projection?.Link.LinkId };
    }
}
