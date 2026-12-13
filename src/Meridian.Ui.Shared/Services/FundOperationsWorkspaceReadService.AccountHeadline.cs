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
        var observations = new List<FundAccountHeadlineObservationDto>();
        var amount = 0m;
        var missingRequiredComponent = false;
        foreach (var account in accounts.DistinctBy(static projection => projection.Summary.AccountId))
        {
            ct.ThrowIfCancellationRequested();
            var snapshot = account.LatestSnapshot;
            if (snapshot is not null && snapshot.AsOfDate > date)
            {
                var history = await _fundAccountService
                    .GetBalanceHistoryAsync(account.Summary.AccountId, toDate: date, ct: ct)
                    .ConfigureAwait(false);
                snapshot = history
                    .OrderByDescending(static balance => balance.AsOfDate)
                    .ThenByDescending(static balance => balance.RecordedAt)
                    .FirstOrDefault();
            }

            var observedCurrency = snapshot?.Currency ?? account.Summary.BaseCurrency;
            if (!string.Equals(observedCurrency, currency, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (snapshot is null ||
                (snapshot.SecuritiesMarketValue is null && account.Summary.AccountType != AccountTypeDto.Bank))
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
            Observations = observations.ToArray()
        };
    }
}
