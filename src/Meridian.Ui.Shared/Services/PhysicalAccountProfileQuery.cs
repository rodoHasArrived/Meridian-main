using System.Globalization;
using System.Text.Json;
using Meridian.Contracts.FundStructure;
using Meridian.PortfolioRecords.Accounts;

namespace Meridian.Ui.Shared.Services;

/// <summary>Composes one authorized account. No provider refresh, account amendment or posting.</summary>
internal static class PhysicalAccountProfileQuery
{
    internal delegate Task<ProfileBrokerDto?> BrokerRead(AccountBalanceSnapshotDto? balance, List<string> notices, CancellationToken ct);
    internal delegate Task<ProfileBankLinkDto?> BankRead(AccountBalanceSnapshotDto? balance, CancellationToken ct);

    internal static bool Supports(AccountTypeDto type) => type is AccountTypeDto.Bank or AccountTypeDto.Brokerage
        or AccountTypeDto.Margin or AccountTypeDto.PrimeBroker or AccountTypeDto.Custody;

    // PostgreSQL pads to the column's scale. Preserve every significant decimal place and
    // never switch to exponent notation for small amounts.
    internal static string? Amount(decimal? value) =>
        value?.ToString("0.############################", CultureInfo.InvariantCulture);

    internal static async Task<PhysicalAccountProfileDto> ReadAsync(string profile, AccountSummaryDto account,
        IAccountQueryService query, DateTimeOffset now, bool canSeeTrades, BrokerRead? readBroker,
        BankRead? readBank, CancellationToken ct)
    {
        var id = account.AccountId;
        var notices = new List<string>();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var balance = await query.GetLatestBalanceSnapshotAsync(id, ct).ConfigureAwait(false);
        if (balance?.AsOfDate > today)
        {
            var history = await query.GetBalanceTimelineAsync(id, toDate: today, ct: ct).ConfigureAwait(false);
            balance = BankBalanceEvidence.LatestEligibleSnapshot(history, today);
        }

        var readiness = await query.GetReadinessAsync(id, ct).ConfigureAwait(false);
        var sync = await query.GetLatestSyncHistoryAsync(id, ct: ct).ConfigureAwait(false);
        var breaks = await query.ListOpenBreaksAsync(id, ct).ConfigureAwait(false);
        var margin = canSeeTrades ? await query.GetLatestMarginSnapshotAsync(id, ct).ConfigureAwait(false) : null;
        if (balance is not null && (balance.AccountId != id || balance.FundId != account.FundId || balance.SnapshotId == Guid.Empty)
            || readiness is not null && (readiness.AccountId != id || readiness.Issues.Any(i => i.AccountId != id))
            || sync is not null && sync.AccountId != id || breaks.Any(row => row.AccountId != id)
            || margin is not null && margin.AccountId != id)
            throw new InvalidDataException("Inconsistent account evidence.");

        var readinessMargin = margin;
        if (margin?.EffectiveAt > now)
        {
            var history = await query.GetMarginSnapshotsAsync(id, ct).ConfigureAwait(false);
            if (history.Any(row => row.AccountId != id))
                throw new InvalidDataException("Inconsistent margin history.");
            margin = MarginSnapshotSelection.LatestEffective(history, now);
            if (readiness is not null)
                readinessMargin = MarginSnapshotSelection.LatestEffective(history, readiness.EvaluatedAt);
            notices.Add("A scheduled margin snapshot is excluded until it takes effect.");
        }

        // A snapshot can take effect between the start of the review and the store's
        // readiness check. Never pair one snapshot's readiness with another's figures.
        if (readiness is not null && (readinessMargin?.MarginSnapshotId != margin?.MarginSnapshotId ||
            margin?.EffectiveAt > readiness.EvaluatedAt || margin?.RecordedAt > readiness.EvaluatedAt))
        {
            readiness = null;
            notices.Add("Margin evidence changed during the review. Refresh the profile to check readiness.");
        }

        if (margin?.FreshUntil < now)
            notices.Add("The retained margin snapshot has expired.");
        if (sync?.FreshUntil < now)
            notices.Add("The latest account sync is stale.");

        ProfileBrokerDto? broker = null;
        ProfileBankLinkDto? bank = null;
        if (account.AccountType != AccountTypeDto.Bank || readBroker is not null)
        {
            if (!canSeeTrades)
                notices.Add("Broker permissions and margin figures require trade viewing access for this account.");
            else if (readBroker is null)
                notices.Add("Broker reports are unavailable on this host.");
            else
                broker = await OptionalAsync(() => readBroker(balance, notices, ct),
                    "The retained broker link or report could not be verified.", notices, ct).ConfigureAwait(false);
        }
        if (readBank is not null)
        {
            bank = await OptionalAsync(() => readBank(balance, ct),
                "The retained bank link could not be verified.", notices, ct).ConfigureAwait(false);
        }

        if (balance is not null && !SameCurrency(balance.Currency, account.BaseCurrency) ||
            margin is not null && !SameCurrency(margin.Currency, account.BaseCurrency) ||
            broker?.Report?.Currency is { } reported && !SameCurrency(reported, account.BaseCurrency))
            notices.Add("An observation differs from the account currency. Amounts are shown without conversion.");

        var unverified = TreasuryOverview.FromPlaid(balance) && bank?.BalanceMatchesLink != true ||
            TreasuryOverview.FromBroker(balance) && broker?.BalanceMatchesLink != true;
        if (unverified)
            notices.Add("The retained balance cannot be attributed to a verified current link. Review its source before use.");

        ct.ThrowIfCancellationRequested();
        return new PhysicalAccountProfileDto(profile, account.FundId!.Value, id, account.AccountCode, account.DisplayName,
            account.AccountType, account.OperationalStatus, account.IsActive, account.EffectiveFrom, account.EffectiveTo,
            account.BaseCurrency, account.Institution ?? account.BankDetails?.BankName, account.EntityId, account.VehicleId,
            account.SleeveId, account.PortfolioId, account.LedgerReference, account.StrategyId, account.RunId,
            Mask(account.BankDetails?.AccountNumber ?? account.BankDetails?.Iban), Mask(account.CustodianDetails?.SubAccountNumber),
            now, balance is null ? null : DescribeBalance(balance, now, unverified),
            readiness is null ? null : new(readiness.EvaluatedAt, readiness.IsReady, readiness.LastSuccessfulSyncAt,
                readiness.Issues.Where(i => canSeeTrades || !i.Code.StartsWith("account.margin.", StringComparison.Ordinal))
                    .Select(i => new ProfileIssueDto(i.Code, i.Severity, i.Title)).ToArray()),
            breaks.Count, sync is null ? null : new(sync.SyncHistoryId, sync.Status, sync.ProviderLinkStatus, sync.AttemptedAt,
                sync.CompletedAt, sync.FreshUntil),
            margin is null ? null : new(margin.MarginSnapshotId, margin.EffectiveAt, margin.RecordedAt, margin.FreshUntil,
                margin.Currency, margin.MarginType, margin.MarginCallStatus, Amount(margin.InitialMargin),
                Amount(margin.MaintenanceMargin), Amount(margin.ExcessLiquidity), Amount(margin.BuyingPower),
                Amount(margin.LoanBalance), Amount(margin.CollateralValue)), broker, bank, notices);
    }

    private static ProfileBalanceDto DescribeBalance(AccountBalanceSnapshotDto balance, DateTimeOffset now, bool unverified)
    {
        // Source is user-supplied on imported snapshots and can include an external identifier.
        var source = balance.Source switch
        {
            BankBalanceEvidence.ValidatedPlaidSource => "Plaid deposit (production)",
            BankBalanceEvidence.ValidatedPlaidTestSource => "Plaid deposit (test)",
            "PlaidCachedBalance" => "Plaid cached balance",
            _ when TreasuryOverview.FromBroker(balance) => "Broker sync",
            _ when TreasuryOverview.FromPlaid(balance) => "Plaid",
            _ => "Account balance record"
        };
        var age = balance.ProviderBalanceAt > now || balance.FetchedAt > now || balance.RecordedAt > now
            ? "Future timestamp" : BankBalanceEvidence.ObservationStatus(balance, DateOnly.FromDateTime(now.UtcDateTime));
        return new(TreasuryOverview.Cash(balance, Amount) with { Source = source }, Amount(balance.SecuritiesMarketValue),
            Amount(balance.AccruedInterest), unverified && age == "Current" ? "Link unverified" : age);
    }

    // Optional evidence outages must not turn the registry into a 500 or expose paths or provider errors.
    private static async Task<T?> OptionalAsync<T>(Func<Task<T?>> read, string notice, List<string> notices,
        CancellationToken ct) where T : class
    {
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or InvalidOperationException
            or UnauthorizedAccessException or TimeoutException or ArgumentException or NotSupportedException or System.Data.Common.DbException)
        {
            ct.ThrowIfCancellationRequested();
            notices.Add(notice);
            return null;
        }
    }

    private static string? Mask(string? value) => string.IsNullOrWhiteSpace(value) ? null :
        value.Trim().Length <= 4 ? "****" : FundOperationsWorkspaceReadService.MaskAccountNumber(value);

    private static bool SameCurrency(string left, string right) =>
        string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);
}
