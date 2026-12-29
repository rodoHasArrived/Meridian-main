using Meridian.Contracts.FundStructure;

namespace Meridian.Ui.Shared.Services;

// Balances and confirmed deposits for one account, in the form a return over several accounts needs.
public sealed partial class BrokeragePortfolioSyncService : IAccountReturnHistorySource
{
    public async Task<IReadOnlyList<DateOnly>> ReadValuationDatesAsync(
        Guid fundAccountId, DateOnly? from, DateOnly? to, CancellationToken ct)
        => [.. ClosingBalances(await GetBalanceHistoryAsync(fundAccountId, from, to, ct).ConfigureAwait(false))
            .Select(static row => row.AsOfDate).Order()];

    public async Task<AccountReturnHistory> ReadReturnHistoryAsync(
        Guid fundAccountId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var (performance, entries, timeline, holdingsTransferred) = await ReadPerformanceAsync(
            fundAccountId, from, to, ct, closingBalances: true).ConfigureAwait(false);
        if (performance.LinkId is null && performance.ProviderId is null && timeline.Count > 0)
        {
            if (timeline.All(static row => StatementBalanceSource.IsStatement(row.Source)))
                return new([], [], ["Its balances come from statements. Deposits and withdrawals on statements are not read for returns yet, so they cannot be told apart from gains."], []);
            if (timeline.Any(static row => ObservedBalanceSource.IsObserved(row.Source)))
                return new([], [], ["Some of its balances come from a read-only connection, which reports no deposits or withdrawals, so they cannot be told apart from gains."], []);
        }

        if (!performance.HasSufficientHistory)
            return new([], [], performance.Warnings, []);

        var unclassified = entries.Count(static entry => entry.Category == PerformanceReturnFigures.UnclassifiedCategory);
        string[] blockers = [.. new[]
        {
            holdingsTransferred,
            unclassified == 0 ? null : $"{unclassified} cash row(s) could not be classified as money paid in or as income."
        }.OfType<string>()];
        return new(
            [.. performance.Points.Select(static point => new AccountValuation(point.Date, point.Equity))],
            CapitalFlows(fundAccountId, entries), blockers,
            [.. performance.Warnings.Where(warning => warning != holdingsTransferred)]);
    }

    public async Task<IReadOnlyList<AccountCapitalFlow>> ReadCapitalFlowsAsync(
        Guid fundAccountId, DateOnly from, DateOnly to, CancellationToken ct)
        => CapitalFlows(fundAccountId, (await GetCashFlowAsync(fundAccountId, from, to, ct).ConfigureAwait(false)).Entries);

    private static AccountCapitalFlow[] CapitalFlows(
        Guid fundAccountId, IEnumerable<Meridian.Contracts.Workstation.BrokerageCashFlowEntryDto> entries)
        => [.. entries.Where(PerformanceReturnFigures.IsExternalCapital)
            .Select(entry => new AccountCapitalFlow(fundAccountId, entry.TransactionId,
                DateOnly.FromDateTime(entry.PostedAt.UtcDateTime), entry.Amount, entry.Category == PerformanceReturnFigures.TransferCategory))];

    /// <summary>
    /// The balance nearest the end of each day. An account can sync several times a day and also have an
    /// accepted statement for it; cash is dated by day, so the last synced balance is the one that fits.
    /// A balance without a securities value does not value the account.
    /// </summary>
    private static IReadOnlyList<AccountBalanceSnapshotDto> ClosingBalances(IReadOnlyList<AccountBalanceSnapshotDto> timeline)
        => [.. timeline.Where(static row => row.SecuritiesMarketValue.HasValue)
            .GroupBy(static row => row.AsOfDate)
            .Select(static day => day
                .OrderByDescending(static row => row.Source?.StartsWith(BrokerageBalanceSourcePrefix, StringComparison.OrdinalIgnoreCase) == true)
                .ThenBy(static row => StatementBalanceSource.IsStatement(row.Source))
                .ThenByDescending(static row => row.RecordedAt)
                .First())
            .OrderByDescending(static row => row.AsOfDate)];
}
