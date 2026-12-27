using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Plaid;
using Meridian.Core.ReferenceData;
using Meridian.PortfolioRecords.FundAccounts;

namespace Meridian.Ui.Shared.Services;

public sealed partial class PlaidWorkstationService
{
    /// <summary>How far an institution's clock may run ahead of this host's before its time is not believed.</summary>
    private static readonly TimeSpan ProviderClockTolerance = TimeSpan.FromMinutes(5);

    private async Task<IReadOnlyList<PlaidBalanceOutcomeDto>> RecordBalancesAsync(
        PlaidItemDto item,
        IReadOnlyList<PlaidAccountDto> accounts,
        IReadOnlyList<PlaidBalanceDto> balances,
        string actor,
        List<string> warnings,
        CancellationToken ct,
        List<AccountBalanceSnapshotDto>? prepared = null)
    {
        // The bank states one consent end for the item and repeats it on each balance response. A
        // response that states none leaves the retained date alone.
        if (balances.Select(static balance => balance.ItemConsentExpiresAt).FirstOrDefault(static at => at is not null) is { } consentExpiresAt
            && consentExpiresAt != item.ConsentExpiresAt)
        {
            await _repository.UpdateConsentExpiryAsync(item.ItemId, consentExpiresAt, ct).ConfigureAwait(false);
        }

        if (_fundAccountService is null)
        {
            warnings.Add("Fund account service is not registered; Plaid balances were not persisted.");
            return [];
        }

        var bindings = accounts.Where(account => account.ItemId == item.ItemId && account.MeridianAccountId.HasValue)
            .GroupBy(account => account.MeridianAccountId!.Value).ToArray();
        if (bindings.Length == 0)
        {
            warnings.Add("No Plaid accounts on this item are mapped to Meridian accounts.");
            return [];
        }

        var now = DateTimeOffset.UtcNow;
        var otherItems = (await _repository.ListItemsAsync(ct).ConfigureAwait(false))
            .Where(other => other.ItemId != item.ItemId && other.Status == PlaidItemStatusDto.Linked
                && !(other.ConsentExpiresAt <= now))
            .Select(other => other.ItemId).ToHashSet(StringComparer.Ordinal);
        var competingTargets = otherItems.Count == 0 ? [] : (await _repository.ListAccountsAsync(ct: ct).ConfigureAwait(false))
            .Where(other => otherItems.Contains(other.ItemId) && other.MeridianAccountId.HasValue)
            .Select(other => other.MeridianAccountId!.Value).ToHashSet();
        var observations = balances.ToLookup(balance => balance.PlaidAccountId, StringComparer.Ordinal);
        var outcomes = new List<PlaidBalanceOutcomeDto>();
        foreach (var binding in bindings)
        {
            ct.ThrowIfCancellationRequested();
            var status = PlaidBalanceOutcomeStatusDto.AmbiguousMapping;
            if (binding.Count() == 1 && !competingTargets.Contains(binding.Key))
            {
                var link = binding.Single();
                var matches = observations[link.PlaidAccountId].ToArray();
                status = matches.Length switch
                {
                    0 => PlaidBalanceOutcomeStatusDto.NoObservation,
                    1 => await RecordBalanceAsync(_fundAccountService, link, binding.Key, matches[0], item.Environment, actor, ct, prepared).ConfigureAwait(false),
                    _ => PlaidBalanceOutcomeStatusDto.DuplicateObservation
                };
            }
            outcomes.Add(new PlaidBalanceOutcomeDto(binding.Key, status));
        }

        if (outcomes.Any(outcome => outcome.Status != PlaidBalanceOutcomeStatusDto.Recorded))
            warnings.Add("Some mapped accounts did not receive Plaid balance evidence. Review the balance outcomes.");

        return outcomes;
    }

    private static async Task<PlaidBalanceOutcomeStatusDto> RecordBalanceAsync(
        IFundAccountService fundAccounts,
        PlaidAccountDto link,
        Guid accountId,
        PlaidBalanceDto balance,
        PlaidEnvironmentDto environment,
        string actor,
        CancellationToken ct,
        List<AccountBalanceSnapshotDto>? prepared)
    {
        if (balance.AccountType != "depository")
            return PlaidBalanceOutcomeStatusDto.UnsupportedAccountType;
        if (balance.Current is not decimal current)
            return PlaidBalanceOutcomeStatusDto.MissingCurrentBalance;
        if (!CurrencyCodeCatalog.TryNormalizeRecognized(balance.Currency, out var currency))
            return PlaidBalanceOutcomeStatusDto.MissingOrUnsupportedCurrency;

        var account = await fundAccounts.GetAccountAsync(accountId, ct).ConfigureAwait(false);
        if (account is null || !account.IsActive || account.OperationalStatus != AccountOperationalStatusDto.Active
            || (link.EntityId.HasValue && link.EntityId != account.EntityId))
            return PlaidBalanceOutcomeStatusDto.AccountUnavailable;
        if (account.AccountType != AccountTypeDto.Bank)
            return PlaidBalanceOutcomeStatusDto.UnsupportedAccountType;
        if (!string.Equals(currency, account.BaseCurrency, StringComparison.OrdinalIgnoreCase))
            return PlaidBalanceOutcomeStatusDto.CurrencyMismatch;

        // The fund-account balance store retains numeric(24,6). Never round an observation on ingress.
        if (current is <= -1_000_000_000_000_000_000m or >= 1_000_000_000_000_000_000m || decimal.Round(current, 6) != current)
            return PlaidBalanceOutcomeStatusDto.UnrepresentableBalance;

        var source = (balance.IsFresh, environment) switch
        {
            (false, _) => "PlaidCachedBalance",
            (true, PlaidEnvironmentDto.Production) => BankBalanceEvidence.ValidatedPlaidSource,
            _ => BankBalanceEvidence.ValidatedPlaidTestSource
        };
        // A bank time later than the read cannot be right, so it counts as not supplied and the retained
        // null keeps the balance's age unknown.
        var balanceAt = balance.ProviderUpdatedAt is { } updatedAt && updatedAt <= balance.AsOf + ProviderClockTolerance
            ? updatedAt
            : (DateTimeOffset?)null;
        // The read date files the snapshot, so a newer read is always the latest one.
        var snapshot = new AccountBalanceSnapshotDto(Guid.NewGuid(), accountId, account.FundId,
            DateOnly.FromDateTime(balance.AsOf.UtcDateTime), currency, current, null, null, null, source,
            DateTimeOffset.UtcNow, balance.PlaidAccountId, ProviderBalanceAt: balanceAt, FetchedAt: balance.AsOf);
        if (prepared is not null)
            prepared.Add(await FindSameAnswerAsync(fundAccounts, snapshot, ct).ConfigureAwait(false) ?? snapshot);
        else
            await RecordUnlessStoredAsync(fundAccounts, snapshot, actor, ct).ConfigureAwait(false);
        return PlaidBalanceOutcomeStatusDto.Recorded;
    }

    private static async Task RecordUnlessStoredAsync(
        IFundAccountService fundAccounts, AccountBalanceSnapshotDto snapshot, string actor, CancellationToken ct)
    {
        if (await FindSameAnswerAsync(fundAccounts, snapshot, ct).ConfigureAwait(false) is not null)
            return;
        await fundAccounts.RecordBalanceSnapshotAsync(
            new RecordAccountBalanceSnapshotRequest(
                snapshot.AccountId,
                snapshot.AsOfDate,
                snapshot.Currency,
                snapshot.CashBalance,
                snapshot.Source,
                actor,
                ExternalReference: snapshot.ExternalReference,
                ProviderBalanceAt: snapshot.ProviderBalanceAt,
                FetchedAt: snapshot.FetchedAt),
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The day's latest stored balance when it is the same bank answer, or null. As in brokerage sync,
    /// reading an unchanged answer again adds no second balance for the day.
    /// </summary>
    private static async Task<AccountBalanceSnapshotDto?> FindSameAnswerAsync(
        IFundAccountService fundAccounts, AccountBalanceSnapshotDto snapshot, CancellationToken ct)
    {
        var latest = (await fundAccounts.GetBalanceHistoryAsync(snapshot.AccountId, snapshot.AsOfDate, snapshot.AsOfDate, ct)
            .ConfigureAwait(false)).MaxBy(static stored => stored.RecordedAt);
        return latest is not null
            && latest.Source == snapshot.Source
            && latest.ExternalReference == snapshot.ExternalReference
            && latest.Currency == snapshot.Currency
            && latest.CashBalance == snapshot.CashBalance
            // PostgreSQL keeps microseconds.
            && latest.ProviderBalanceAt?.UtcTicks / TimeSpan.TicksPerMicrosecond
                == snapshot.ProviderBalanceAt?.UtcTicks / TimeSpan.TicksPerMicrosecond
            ? latest
            : null;
    }
}
