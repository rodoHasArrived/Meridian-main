using System.Globalization;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.PortfolioRecords.Accounts;

namespace Meridian.Ui.Shared.Services;

public sealed partial class FundOperationsWorkspaceReadService
{
    /// <summary>
    /// Projects the same single read per authorized account into both totals and drill-down. Every
    /// account is listed; the totals add the ones the workspace's treasury total adds.
    /// </summary>
    internal static async Task<TreasuryEvidenceDto> ReadTreasuryEvidenceAsync(
        IAccountQueryService query, string profile, IReadOnlyList<AccountSummaryDto> accounts,
        BrokeragePortfolioSyncService? brokerageSync, CancellationToken ct)
    {
        var rows = new List<(AccountSummaryDto Account, AccountBalanceSnapshotDto? Snapshot)>(accounts.Count);
        foreach (var account in accounts)
        {
            ct.ThrowIfCancellationRequested();
            var snapshot = await query.GetLatestBalanceSnapshotAsync(account.AccountId, ct).ConfigureAwait(false);
            if (snapshot is not null && (snapshot.AccountId != account.AccountId || snapshot.FundId != account.FundId))
            {
                throw new InvalidOperationException("Balance observation belongs to a different scope.");
            }

            rows.Add((account, snapshot));
        }

        var scope = await TreasuryAccountScope.ResolveAsync(
            rows.Select(static row => ToScopeRow(row.Account, row.Snapshot)).ToArray(), brokerageSync, ct).ConfigureAwait(false);

        // Base currency places only missing observations. A blank observed currency cannot
        // establish economic comparability, even if an account has a default currency.
        var currencies = rows.GroupBy(row => TreasuryCashBasis.NormalizeCurrency(
                row.Snapshot is null ? row.Account.BaseCurrency : row.Snapshot.Currency))
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group =>
            {
                var observations = group.Where(row => !scope.LeftOut.ContainsKey(row.Account.AccountId)).Select(row => new TreasuryCashBasis.Observation(
                    row.Snapshot?.AsOfDate, row.Snapshot?.CashBalance ?? 0m, TreasuryCashBasis.ReportedSettlement(row.Snapshot))).ToArray();
                var position = TreasuryCashBasis.BuildPosition(group.Key, observations, string.Empty);
                var settlement = observations.Where(row => row.ReportedPendingSettlement.HasValue).ToArray();
                var details = group.OrderBy(row => row.Account.AccountCode, StringComparer.Ordinal)
                    .ThenBy(row => row.Account.AccountId)
                    .Select(row => new TreasuryAccountEvidenceDto(
                        row.Account.AccountCode, BuildStructureLabel(row.Account),
                        Amount(row.Snapshot?.CashBalance), Amount(TreasuryCashBasis.ReportedSettlement(row.Snapshot)),
                        row.Snapshot?.AsOfDate, row.Snapshot?.SnapshotId, row.Snapshot?.RecordedAt, row.Snapshot?.Source,
                        scope.LeftOut.GetValueOrDefault(row.Account.AccountId)))
                    .ToArray();

                return new TreasuryCurrencyEvidenceDto(group.Key,
                    Amount(position.ReportedCash),
                    Amount(position.ReportedPendingSettlement),
                    position.AccountCount - position.AccountsWithoutObservation, settlement.Length,
                    position.OldestObservationDate, position.LatestObservationDate,
                    settlement.Min(row => row.LastSnapshotDate), settlement.Max(row => row.LastSnapshotDate), details);
            }).ToArray();

        return new TreasuryEvidenceDto(profile, currencies, scope.Notes);
    }

    // Only what the scope decides on: the account's identity and whether it has a balance.
    internal static FundAccountSummary ToScopeRow(AccountSummaryDto account, AccountBalanceSnapshotDto? snapshot)
        => new(account.AccountId, account.AccountType, account.AccountCode, account.DisplayName, account.BaseCurrency,
            account.Institution, account.IsActive, CashBalance: snapshot?.CashBalance ?? 0m, SecuritiesMarketValue: 0m, NetAssetValue: 0m,
            LastSnapshotDate: snapshot?.AsOfDate, ReconciliationRuns: 0, OpenBreaks: 0, PortfolioId: null, LedgerReference: null,
            BankName: null, AccountNumberMasked: null, IsTestBalance: IsTestBalance(snapshot));

    private static string? Amount(decimal? value) => value?.ToString(CultureInfo.InvariantCulture);
}
