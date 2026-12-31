using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.PortfolioRecords.Accounts;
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
        if (timeline.Count >= 2 && holdingsTransferred is null)
        {
            var proof = await ReadStatementProofAsync(fundAccountId, from, to, timeline, ct).ConfigureAwait(false);
            if (proof is { } source)
            {
                if (source.Evidence.Issues.Count > 0)
                    return new([], [], source.Evidence.Issues, []);
                return ProjectHistory(fundAccountId, source.Currency, timeline, entries, performance.Coverage!, source.Evidence);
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
        { Currency = performance.Currency };
    }

    public async Task<IReadOnlyList<AccountCapitalFlow>> ReadCapitalFlowsAsync(
        Guid fundAccountId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var projection = await LoadProjectionAsync(fundAccountId, ct).ConfigureAwait(false);
        var cash = await ReadCashEntriesAsync(projection, from == DateOnly.MinValue ? null : from,
            to == DateOnly.MaxValue ? null : to, [], ct).ConfigureAwait(false);
        var observed = CapitalFlows(fundAccountId, cash.Entries, cash.Coverage);
        var opening = from == DateOnly.MinValue ? from : from.AddDays(-1);
        var proof = await ReadStatementProofAsync(fundAccountId, opening, to, null, ct).ConfigureAwait(false);
        if (proof is not { } source)
            return observed;

        var (movements, issues) = ProjectMovements(source.Currency, opening, to, cash.Entries,
            cash.Coverage, source.Evidence, requireCoverage: false);
        if (issues.Count == 0)
            return [.. movements.Where(m => m.Capital).Select(m => m.CapitalFlow(fundAccountId))];

        // An incomplete outside account can raise a conflict, but cannot clear one.
        return [.. observed.Where(row => row.IsTransfer).Select(row => row with { TransferUnconfirmed = true }),
            .. movements.Where(m => m.Category == "Transfer").Select(m => m.CapitalFlow(fundAccountId) with { TransferUnconfirmed = true })];
    }

    private async Task<(string Currency, StatementReturnEvidence Evidence)?> ReadStatementProofAsync(
        Guid accountId, DateOnly from, DateOnly to, IReadOnlyList<AccountBalanceSnapshotDto>? selected, CancellationToken ct)
    {
        if (_services.GetService<IWorkstationTenantContextAccessor>()?.TryGetCurrent(out var context) != true
            || context.TenantId is not { Length: > 0 } tenant || context.CompanyId is not { Length: > 0 } company
            || _services.GetService<IStatementReturnEvidenceReader>() is not { } reader
            || await ResolveFundAccountAsync(accountId, ct).ConfigureAwait(false) is not { EntityId: { } entity } account)
            return null;

        var currency = CashCurrency(account.BaseCurrency) ?? string.Empty;
        (string, StatementReturnEvidence) Unverified(string issue) => (currency, new([], [], [issue]));
        try
        {
            var history = await GetBalanceHistoryAsync(accountId, from, to, ct).ConfigureAwait(false);
            if (selected is not null && !selected.SequenceEqual(ClosingBalances(history)))
                return Unverified("Balances changed during measurement. Refresh returns.");

            // A later sync on the statement date still needs the accepted statement's
            // activity checked for overlap. Never accept a source label alone.
            var accepted = new HashSet<string>(StringComparer.Ordinal);
            foreach (var day in history.Where(row => StatementBalanceSource.IsStatement(row.Source))
                .GroupBy(row => row.AsOfDate))
            {
                var balance = day.MaxBy(row => row.RecordedAt)!;
                if (string.IsNullOrEmpty(balance.ExternalReference) && selected is not null && !selected.Contains(balance))
                    continue;
                var query = _services.GetService<IAccountQueryService>();
                var snapshot = query is not null
                    ? await query.GetCustodianSnapshotAsync(accountId, balance.AsOfDate, ct: ct).ConfigureAwait(false)
                    : _services.GetService<IFundAccountService>() is { } store
                        ? await store.GetCustodianSnapshotAsync(accountId, balance.AsOfDate, ct: ct).ConfigureAwait(false)
                        : null;
                if (balance.ExternalReference is not { Length: > 0 } run || balance.AccountId != accountId
                    || day.Count(row => row.RecordedAt == balance.RecordedAt) != 1
                    || snapshot?.Batch?.AsOfDate != balance.AsOfDate
                    || snapshot.Batch.Authority?.SourceEvidenceId != StatementBalanceSource.EvidenceFor(run))
                    return Unverified($"Verify the accepted statement revision for {balance.AsOfDate:yyyy-MM-dd}.");
                var chosen = selected?.FirstOrDefault(point => point.AsOfDate == balance.AsOfDate);
                if (chosen is not null && (CashCurrency(chosen.Currency) != CashCurrency(balance.Currency)
                    || chosen.CashBalance != balance.CashBalance || chosen.SecuritiesMarketValue != balance.SecuritiesMarketValue
                    || ReturnEquity(chosen) != ReturnEquity(balance) || chosen.PendingSettlement.GetValueOrDefault() != balance.PendingSettlement.GetValueOrDefault()))
                    return Unverified($"Reconcile the accepted statement and the selected balance on {balance.AsOfDate:yyyy-MM-dd}.");
                accepted.Add(run);
            }

            var evidence = await reader.ReadAsync(tenant, company, accountId, entity, from, to, accepted, ct).ConfigureAwait(false);
            return evidence.Windows.Count > 0 || evidence.Decisions.Count > 0 || evidence.Issues.Count > 0
                ? (currency, evidence) : null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or IOException or FormatException or System.Text.Json.JsonException)
        {
            return Unverified("Verify statement ownership, revision and accounting evidence, then refresh returns.");
        }
    }

    private static AccountCapitalFlow[] CapitalFlows(
        Guid fundAccountId, IEnumerable<BrokerageCashFlowEntryDto> entries, BrokerageActivityCoverageReportDto? coverage = null)
        => [.. entries.Where(PerformanceReturnFigures.IsExternalCapital)
            .Select(entry => new AccountCapitalFlow(fundAccountId, entry.TransactionId,
                DateOnly.FromDateTime(entry.PostedAt.UtcDateTime), entry.Amount, entry.Category == PerformanceReturnFigures.TransferCategory)
            {
                Currency = CashCurrency(entry.Currency) ?? string.Empty,
                TransferUnconfirmed = UnconfirmedTransfer(entry, coverage)
            })];

    private static bool UnconfirmedTransfer(BrokerageCashFlowEntryDto entry, BrokerageActivityCoverageReportDto? coverage)
        => entry.Category == PerformanceReturnFigures.TransferCategory
            && ((entry.CategoryInferredFromText && !string.Equals(entry.TransactionType?.Trim(), "TRANSFER", StringComparison.OrdinalIgnoreCase))
                || (coverage is not null && (coverage.Status is not ("Covered" or "Gaps" or "NoWindow")
                    || !coverage.CoveredIntervals.Any(interval => interval.FromInclusive <= entry.PostedAt && entry.PostedAt < interval.UntilExclusive))));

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
