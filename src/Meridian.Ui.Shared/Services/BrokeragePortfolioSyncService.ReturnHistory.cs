using Meridian.Contracts.FundStructure;
using Meridian.FinancialOperations.AccountingClassification;
using Meridian.PortfolioRecords.FundAccounts;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.Extensions.DependencyInjection;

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
        var (performance, entries, timeline, holdingsTransferred, validBalances) = await ReadPerformanceAsync(
            fundAccountId, from, to, ct, closingBalances: true).ConfigureAwait(false);
        if (!validBalances || (holdingsTransferred is not null && !performance.HasSufficientHistory))
            return new([], [], performance.Warnings, []);
        if (timeline.Count >= 2 && holdingsTransferred is null
            && (!performance.HasSufficientHistory || entries.Any(e => e.Category == PerformanceReturnFigures.TransferCategory)
                || timeline.Any(b => StatementBalanceSource.IsStatement(b.Source)))
            && _services.GetService<IWorkstationTenantContextAccessor>()?.TryGetCurrent(out var context) == true
            && context.TenantId is { Length: > 0 } tenant && context.CompanyId is { Length: > 0 } company
            && await ResolveFundAccountAsync(fundAccountId, ct).ConfigureAwait(false) is { EntityId: { } entity } account
            && _services.GetService<StatementReturnEvidenceReader>() is { } reader)
        {
            try
            {
                var accepted = new HashSet<string>(StringComparer.Ordinal);
                var history = await GetBalanceHistoryAsync(fundAccountId, from, to, ct).ConfigureAwait(false);
                if (!timeline.SequenceEqual(ClosingBalances(history)))
                    return new([], [], ["Balances changed during measurement. Refresh returns."], []);
                foreach (var balance in history.Where(row => StatementBalanceSource.IsStatement(row.Source))
                    .GroupBy(row => row.AsOfDate).Select(group => group.MaxBy(row => row.RecordedAt)!))
                {
                    if (performance.HasSufficientHistory && string.IsNullOrEmpty(balance.ExternalReference) &&
                        !timeline.Contains(balance))
                        continue;
                    var store = _services.GetService<IFundAccountService>();
                    if (store is null || balance.ExternalReference is not { Length: > 0 } run ||
                        (await store.GetCustodianSnapshotAsync(fundAccountId, balance.AsOfDate, ct: ct).ConfigureAwait(false))
                            ?.Batch?.Authority?.SourceEvidenceId != StatementBalanceSource.EvidenceFor(run))
                        return new([], [], [$"Verify the accepted statement revision for {balance.AsOfDate:yyyy-MM-dd}."], []);
                    accepted.Add(run);
                }

                var evidence = await reader.ReadAsync(tenant, company, fundAccountId, entity, from, to, accepted, ct)
                    .ConfigureAwait(false);
                if (evidence.Windows.Count > 0 || evidence.Decisions.Count > 0 || evidence.Issues.Count > 0)
                    return ProjectHistory(fundAccountId, account.BaseCurrency, timeline, entries, performance.Coverage!, evidence);
            }
            catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or UnauthorizedAccessException or ArgumentException or IOException)
            {
                return new([], [], ["Verify statement ownership, revision and accounting evidence, then refresh returns."], []);
            }
        }
        if (performance.LinkId is null && performance.ProviderId is null && timeline.Count > 0)
        {
            if (timeline.All(static row => StatementBalanceSource.IsStatement(row.Source)))
                return new([], [], [$"Its balances come from statements. Enroll and review statement activity for {from.AddDays(1):yyyy-MM-dd} through {to:yyyy-MM-dd}. Balances alone cannot establish deposits and withdrawals."], []);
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
            [.. performance.Warnings.Where(warning => warning != holdingsTransferred)])
        { Currency = timeline[0].Currency };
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
