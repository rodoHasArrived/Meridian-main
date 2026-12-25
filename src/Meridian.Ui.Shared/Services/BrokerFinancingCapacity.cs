using System.Globalization;
using Meridian.Application.ProviderRouting;
using Meridian.Contracts.Workstation;
using Meridian.Infrastructure.Adapters.Core;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Sets each linked broker account's reported borrowing beside its reported margin room, and totals
/// borrowing per environment and currency.
/// </summary>
/// <remarks>
/// A pure join over retained broker observations. It converts no currency, adds no paper account to
/// a live one, counts one broker account number linked twice once, never reads an unreported figure as zero
/// and never uses buying power as cash or as a debt. Headroom is calculated only from two figures
/// the broker reported and is labelled as calculated. It decides nothing: order admission, risk
/// rules and the ledger are unchanged by it.
/// </remarks>
public static class BrokerFinancingCapacity
{
    public const string UnknownEnvironment = "Unknown";

    public static BrokerFinancingCapacityDto Build(
        IReadOnlyList<BrokerReportedAccountStateDto> states,
        DateTimeOffset generatedAt,
        TimeSpan staleAfter)
    {
        ArgumentNullException.ThrowIfNull(states);
        if (staleAfter <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(staleAfter), "The staleness limit must be positive.");

        var represented = ChooseRepresentatives(states);

        var accounts = states
            .Select(state => BuildAccount(state, generatedAt, staleAfter, represented[state.FundAccountId]))
            .OrderBy(static account => account.Environment, StringComparer.Ordinal)
            .ThenBy(static account => account.ProviderId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static account => account.ExternalAccountId, StringComparer.Ordinal)
            .ThenBy(static account => account.FundAccountId)
            .ToArray();

        var counted = accounts.Where(static account => account.CountedInTotals).ToArray();
        var currencies = counted
            .Where(static account => account.Freshness != BrokerObservationFreshnessDto.NotReported)
            .GroupBy(static account => (account.Environment, Currency: account.Currency!))
            .Select(static group => BuildCurrency(group.Key.Environment, group.Key.Currency, group.ToArray()))
            .OrderBy(static total => total.Environment, StringComparer.Ordinal)
            .ThenBy(static total => total.Currency, StringComparer.Ordinal)
            .ToArray();

        var notReported = counted.Count(static account => account.Freshness == BrokerObservationFreshnessDto.NotReported);
        var notes = new List<string>(4);
        if (notReported > 0)
            notes.Add($"{Count(notReported, "account has", "accounts have")} no retained broker report with a currency and {(notReported == 1 ? "is" : "are")} in no total. Unknown borrowing is not zero.");
        var stale = currencies.Sum(static total => total.StaleAccountCount);
        if (stale > 0)
            notes.Add($"{Count(stale, "account's report is", "accounts' reports are")} older than {Minutes(staleAfter).ToString(CultureInfo.InvariantCulture)} minutes, or dated in the future. Totals include those last-known figures.");
        var below = currencies.Sum(static total => total.AccountsBelowMaintenance);
        if (below > 0)
            notes.Add($"{Count(below, "account is", "accounts are")} below the maintenance requirement on the reported figures.");
        var duplicates = accounts.Length - counted.Length;
        if (duplicates > 0)
            notes.Add($"{Count(duplicates, "row repeats", "rows repeat")} a broker account that is linked more than once and {(duplicates == 1 ? "is" : "are")} counted once.");
        if (currencies.Select(static total => total.Environment).Distinct(StringComparer.Ordinal).Count() > 1)
            notes.Add("Accounts in different environments are totalled separately and never added together.");

        return new BrokerFinancingCapacityDto(
            generatedAt, Minutes(staleAfter), currencies, accounts, notReported, notes);
    }

    /// <summary>
    /// For each fund account, whether its row stands for the broker account it is linked to. Exactly
    /// one of several links to the same broker account does.
    /// </summary>
    internal static IReadOnlyDictionary<Guid, bool> ChooseRepresentatives(IEnumerable<BrokerReportedAccountStateDto> states)
    {
        // One broker account linked to two fund accounts is one debt. The most recent report that
        // can enter a total stands for it; the others stay visible and are left out of the totals.
        var represented = new Dictionary<Guid, bool>();
        foreach (var set in GroupSameAccount(states))
        {
            var representative = Representative(set);
            foreach (var state in set)
                represented[state.FundAccountId] = ReferenceEquals(state, representative);
        }

        return represented;
    }

    /// <summary>The links that name the same broker account, one array per account.</summary>
    internal static IEnumerable<BrokerReportedAccountStateDto[]> GroupSameAccount(IEnumerable<BrokerReportedAccountStateDto> states)
    {
        // A link that states no environment cannot prove it is a different account from another
        // link to the same number, so it is taken as the same one.
        foreach (var sameNumber in states.GroupBy(static state => (Provider: NormalizeProvider(state.ProviderId), state.ExternalAccountId)))
        {
            var rows = sameNumber.ToArray();
            var sets = rows.Any(static state => NormalizeEnvironment(state.Environment) == UnknownEnvironment)
                ? [rows]
                : rows.GroupBy(static state => NormalizeEnvironment(state.Environment), StringComparer.Ordinal)
                    .Select(static group => group.ToArray());
            foreach (var set in sets)
                yield return set;
        }
    }

    /// <summary>The most recent of several reports on one account that can enter a total.</summary>
    internal static BrokerReportedAccountStateDto Representative(IEnumerable<BrokerReportedAccountStateDto> sameAccount)
        => sameAccount
            .OrderByDescending(static state => state.ReportedAt.HasValue && !string.IsNullOrWhiteSpace(state.Currency))
            .ThenByDescending(static state => state.ReportedAt)
            .ThenBy(static state => state.FundAccountId)
            .First();

    /// <summary>
    /// Equity above the maintenance requirement on one report's own figures, and where the figure
    /// came from: the excess-liquidity figure the sync supplied, or reported equity less reported
    /// maintenance margin. Null without a report time and a currency, or when neither basis is reported.
    /// </summary>
    public static (decimal? Headroom, BrokerHeadroomBasisDto Basis) MaintenanceHeadroom(BrokerReportedAccountStateDto state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.ReportedAt is null || string.IsNullOrWhiteSpace(state.Currency))
            return (null, BrokerHeadroomBasisDto.NotAvailable);
        if (state.ExcessLiquidity is { } excess)
            return (excess, BrokerHeadroomBasisDto.ExcessLiquidityFromSync);
        return state.Equity is { } equity && state.MaintenanceMargin is { } maintenance
            ? (equity - maintenance, BrokerHeadroomBasisDto.EquityLessMaintenanceMargin)
            : (null, BrokerHeadroomBasisDto.NotAvailable);
    }

    private static BrokerFinancingAccountDto BuildAccount(
        BrokerReportedAccountStateDto state, DateTimeOffset generatedAt, TimeSpan staleAfter, bool counted)
    {
        var currency = string.IsNullOrWhiteSpace(state.Currency) ? null : state.Currency.Trim().ToUpperInvariant();
        // Without a report time or a denomination no amount can be placed in time or in a currency.
        var reported = state.ReportedAt is not null && currency is not null;
        // A report dated further ahead than clocks differ cannot be placed in time, so it is not current.
        var futureDated = reported && BrokerObservationFreshness.IsFutureDated(state.ReportedAt!.Value, generatedAt);
        var freshness = reported
            ? BrokerObservationFreshness.Classify(state.ReportedAt, generatedAt, staleAfter)
            : BrokerObservationFreshnessDto.NotReported;

        decimal? Amount(decimal? value) => reported ? value : null;
        var equity = Amount(state.Equity);
        var maintenance = Amount(state.MaintenanceMargin);
        var (headroom, basis) = MaintenanceHeadroom(state);
        var borrowed = Amount(state.MarginDebit);

        var notes = new List<string>(4);
        if (!reported)
            notes.Add(state.ReportedAt is null
                ? "No account report is retained for this link."
                : "The broker reported no currency, so no amount is shown.");
        if (futureDated)
            notes.Add("This report is dated in the future, so its age is unknown; sync the account for present figures.");
        else if (freshness == BrokerObservationFreshnessDto.Stale)
            notes.Add("This report is older than the staleness limit; sync the account for present figures.");
        if (reported && borrowed is null)
            notes.Add("The broker's figures do not show whether there is a loan.");
        if (headroom < 0m)
            notes.Add("The reported figures put this account below its maintenance requirement.");
        if (reported && !state.IsComplete)
            notes.Add("The broker did not certify this read as complete.");
        if (!counted)
            notes.Add("This broker account is linked more than once; another row stands for it.");

        return new BrokerFinancingAccountDto(
            state.FundAccountId, state.ProviderId, state.ExternalAccountId, state.ConnectionId,
            NormalizeEnvironment(state.Environment),
            state.ReportedAt, freshness, reported ? currency : null,
            reported ? state.MarginRegime : null,
            borrowed, equity, Amount(state.Cash), Amount(state.SettledCash), Amount(state.UnsettledCash),
            Amount(state.InitialMargin), maintenance, headroom, basis,
            Share(headroom, equity), Share(borrowed, equity),
            Amount(state.BuyingPower), Amount(state.RegTBuyingPower), Amount(state.SpecialMemorandumAccount),
            state.IsComplete, counted, notes);
    }

    private static BrokerFinancingCurrencyDto BuildCurrency(
        string environment, string currency, IReadOnlyList<BrokerFinancingAccountDto> accounts)
    {
        var headrooms = accounts.Where(static account => account.MaintenanceHeadroom is not null)
            .Select(static account => account.MaintenanceHeadroom!.Value).ToArray();
        return new BrokerFinancingCurrencyDto(
            environment, currency,
            AccountCount: accounts.Count,
            StaleAccountCount: accounts.Count(static account => account.Freshness == BrokerObservationFreshnessDto.Stale),
            Borrowed: Sum(accounts, static account => account.Borrowed),
            AccountsWithoutBorrowed: accounts.Count(static account => account.Borrowed is null),
            Equity: Sum(accounts, static account => account.Equity),
            AccountsWithoutEquity: accounts.Count(static account => account.Equity is null),
            SettledCash: Sum(accounts, static account => account.SettledCash),
            AccountsWithoutSettledCash: accounts.Count(static account => account.SettledCash is null),
            SmallestMaintenanceHeadroom: headrooms.Length == 0 ? null : headrooms.Min(),
            AccountsWithoutHeadroom: accounts.Count - headrooms.Length,
            AccountsBelowMaintenance: headrooms.Count(static headroom => headroom < 0m),
            OldestObservationAt: accounts.Min(static account => account.ReportedAt),
            LatestObservationAt: accounts.Max(static account => account.ReportedAt));
    }

    private static decimal? Sum(IReadOnlyList<BrokerFinancingAccountDto> accounts, Func<BrokerFinancingAccountDto, decimal?> amount)
    {
        var reported = accounts.Select(amount).Where(static value => value is not null).ToArray();
        return reported.Length == 0 ? null : reported.Sum(static value => value!.Value);
    }

    // A share of a zero or negative equity has no reading.
    private static decimal? Share(decimal? amount, decimal? equity)
        => amount is null || equity is not > 0m ? null : Math.Round(amount.Value / equity.Value, 6, MidpointRounding.AwayFromZero);

    // A limit under a minute is still a limit; it is never shown as zero.
    private static int Minutes(TimeSpan staleAfter) => Math.Max(1, (int)Math.Ceiling(staleAfter.TotalMinutes));

    private static string NormalizeProvider(string? providerId)
        => string.IsNullOrWhiteSpace(providerId) ? string.Empty : ProviderIdentity.NormalizeId(providerId);

    private static string NormalizeEnvironment(string? environment)
    {
        if (string.IsNullOrWhiteSpace(environment) || string.Equals(environment.Trim(), "unknown", StringComparison.OrdinalIgnoreCase))
            return UnknownEnvironment;
        var trimmed = environment.Trim();
        return char.ToUpperInvariant(trimmed[0]) + trimmed[1..].ToLowerInvariant();
    }

    private static string Count(int count, string singular, string plural)
        => $"{count.ToString(CultureInfo.InvariantCulture)} {(count == 1 ? singular : plural)}";
}
