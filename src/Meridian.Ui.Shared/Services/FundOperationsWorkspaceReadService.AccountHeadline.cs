using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Shared.Services;

public sealed partial class FundOperationsWorkspaceReadService
{
    private async Task<FundAccountHeadlineDto> BuildAccountHeadlineAsync(
        FundOperationsWorkspaceQuery query,
        string fundProfileId,
        int selectedLedgerCount,
        string currency,
        DateTimeOffset asOf,
        IReadOnlyList<AccountWorkspaceProjection> accounts,
        TreasuryAccountScopeResult currentScope,
        CancellationToken ct)
    {
        const int interpretationVersion = 1;
        const string accountSource = "AccountBalanceSnapshot";
        var headline = new FundAccountHeadlineDto(
            interpretationVersion, accountSource, fundProfileId, query.ScopeKind, query.ScopeId,
            asOf, currency, Amount: null, UnavailableReason: null, Observations: []);

        if (selectedLedgerCount > 0 || query.ScopeKind != FundLedgerScope.Consolidated)
        {
            return headline with
            {
                Source = "Unestablished",
                UnavailableReason = "This ledger selection has no declared financial-account balance scope."
            };
        }

        var date = DateOnly.FromDateTime(asOf.UtcDateTime);
        var rows = new List<(FundAccountSummary Account, AccountBalanceSnapshotDto? Snapshot)>(accounts.Count);
        foreach (var account in accounts.DistinctBy(static projection => projection.Summary.AccountId))
        {
            ct.ThrowIfCancellationRequested();
            var snapshot = account.LatestSnapshot;
            if (snapshot is not null && snapshot.AsOfDate > date)
            {
                var history = await _fundAccountService
                    .GetBalanceHistoryAsync(account.Summary.AccountId, toDate: date, ct: ct)
                    .ConfigureAwait(false);
                snapshot = LatestOf(history);
            }

            // An account opened after the date held nothing on it.
            if (snapshot is null && DateOnly.FromDateTime(account.EffectiveFrom.UtcDateTime) > date)
                continue;

            // Without a balance on the date, the latest one still says whether the account is a test account.
            var isTest = snapshot is null ? account.Summary.IsTestBalance : IsTestBalance(snapshot);
            rows.Add((account.Summary with { LastSnapshotDate = snapshot?.AsOfDate, IsTestBalance = isTest }, snapshot));
        }

        var scope = currentScope;
        if (date < DateOnly.FromDateTime(DateTime.UtcNow))
        {
            // Links and balances of today can leave out an account whose money was its own on that date.
            rows.AddRange(await ReadAccountsClosedSinceAsync(TranslateFundProfileId(fundProfileId), date, ct).ConfigureAwait(false));
            var balances = rows.Where(static row => row.Snapshot is not null)
                .ToDictionary(static row => row.Account.AccountId, static row => row.Snapshot!);
            var pastAccounts = rows.Select(static row => row.Account).ToArray();
            scope = TreasuryAccountScope.Resolve(pastAccounts, await TreasuryAccountScope
                .ReadEvidenceAsync(pastAccounts, _brokerageSync, ct, new TreasuryPastBalances(date, balances)).ConfigureAwait(false));
        }

        var observations = new List<FundAccountHeadlineObservationDto>();
        var amount = 0m;
        var missingRequiredComponent = false;
        foreach (var (account, snapshot) in rows.Where(row => !scope.LeftOut.ContainsKey(row.Account.AccountId)))
        {
            var observedCurrency = snapshot?.Currency ?? account.BaseCurrency;
            if (!string.Equals(observedCurrency, currency, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (snapshot is null ||
                (snapshot.SecuritiesMarketValue is null && account.AccountType != AccountTypeDto.Bank))
            {
                missingRequiredComponent = true;
            }

            if (snapshot is not null)
            {
                observations.Add(new FundAccountHeadlineObservationDto(
                    snapshot.AccountId, snapshot.SnapshotId, snapshot.AsOfDate, snapshot.Source));
                amount += snapshot.CashBalance + snapshot.SecuritiesMarketValue.GetValueOrDefault();
            }
        }

        var reason = missingRequiredComponent
            ? $"A linked {currency} account lacks a balance observation or required securities value as of the requested date."
            : observations.Count == 0
                ? $"No linked accounts have a retained {currency} balance observation as of the requested date."
                : null;

        return headline with
        {
            Amount = reason is null ? amount : null,
            UnavailableReason = reason,
            Observations = observations.ToArray(),
            Notes = scope.Notes.Count == 0 ? null : scope.Notes
        };
    }

    private static AccountBalanceSnapshotDto? LatestOf(IEnumerable<AccountBalanceSnapshotDto> history)
        => history
            .OrderByDescending(static balance => balance.AsOfDate)
            .ThenByDescending(static balance => balance.RecordedAt)
            .FirstOrDefault();

    // An account deactivated after the date still held its money on it.
    private async Task<IReadOnlyList<(FundAccountSummary Account, AccountBalanceSnapshotDto? Snapshot)>> ReadAccountsClosedSinceAsync(
        Guid fundId, DateOnly date, CancellationToken ct)
    {
        var all = await _fundAccountService
            .QueryAccountsAsync(new AccountStructureQuery(FundId: fundId, ActiveOnly: false), ct)
            .ConfigureAwait(false);
        var rows = new List<(FundAccountSummary Account, AccountBalanceSnapshotDto? Snapshot)>();
        foreach (var account in all.Where(account => !account.IsActive
            && account.EffectiveTo is { } closed && DateOnly.FromDateTime(closed.UtcDateTime) > date))
        {
            var history = await _fundAccountService
                .GetBalanceHistoryAsync(account.AccountId, toDate: date, ct: ct)
                .ConfigureAwait(false);
            if (LatestOf(history) is { } snapshot)
                rows.Add((ToScopeRow(account, snapshot), snapshot));
        }

        return rows;
    }
}
