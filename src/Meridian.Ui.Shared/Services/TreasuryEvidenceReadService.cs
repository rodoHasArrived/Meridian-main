using System.Globalization;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;
using Meridian.PortfolioRecords.Accounts;

namespace Meridian.Ui.Shared.Services;

/// <summary>Projects the same single read per authorized account into both totals and drill-down.</summary>
internal static class TreasuryEvidenceReadService
{
    internal static async Task<TreasuryEvidenceDto> ReadAsync(
        IAccountQueryService query, string profile, IReadOnlyList<AccountSummaryDto> accounts, CancellationToken ct)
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

        // Base currency places only missing observations. A blank observed currency cannot
        // establish economic comparability, even if an account has a default currency.
        var currencies = rows.GroupBy(row => TreasuryCashBasis.NormalizeCurrency(
                row.Snapshot is null ? row.Account.BaseCurrency : row.Snapshot.Currency))
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group =>
            {
                var observations = group.Select(row => new TreasuryCashBasis.Observation(
                    row.Snapshot?.AsOfDate, row.Snapshot?.CashBalance ?? 0m, TreasuryCashBasis.ReportedSettlement(row.Snapshot))).ToArray();
                var position = TreasuryCashBasis.BuildPosition(group.Key, observations, string.Empty);
                var settlement = observations.Where(row => row.ReportedPendingSettlement.HasValue).ToArray();
                var details = group.OrderBy(row => row.Account.AccountCode, StringComparer.Ordinal)
                    .ThenBy(row => row.Account.AccountId)
                    .Select(row => new TreasuryAccountEvidenceDto(
                        row.Account.AccountCode, FundOperationsWorkspaceReadService.BuildStructureLabel(row.Account),
                        Amount(row.Snapshot?.CashBalance), Amount(TreasuryCashBasis.ReportedSettlement(row.Snapshot)),
                        row.Snapshot?.AsOfDate, row.Snapshot?.SnapshotId, row.Snapshot?.RecordedAt, row.Snapshot?.Source))
                    .ToArray();

                return new TreasuryCurrencyEvidenceDto(group.Key,
                    Amount(position.ReportedCash),
                    Amount(position.ReportedPendingSettlement),
                    position.AccountCount - position.AccountsWithoutObservation, settlement.Length,
                    position.OldestObservationDate, position.LatestObservationDate,
                    settlement.Min(row => row.LastSnapshotDate), settlement.Max(row => row.LastSnapshotDate), details);
            }).ToArray();

        return new TreasuryEvidenceDto(profile, currencies);
    }

    private static string? Amount(decimal? value) => value?.ToString(CultureInfo.InvariantCulture);
}
