using System.Globalization;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Decides which fund accounts a money total may add. One broker account linked to two fund accounts
/// is one balance, paper or test money is never added to real money, and a balance read through an
/// earlier broker link is not taken for the new link's.
/// </summary>
/// <remarks>
/// Only the totals are narrowed: every account stays listed, and each one left out is named or counted
/// in a note. Any account type can be linked to a broker, so every type is checked.
/// What counts as the same broker account is <see cref="BrokerFinancingCapacity"/>'s rule. The row that
/// stands for it here is the one with the latest balance, because a row without one would drop the money
/// and a row with an older one would put it back in time. Between balances of the same day, one read
/// through the account's current link comes first, then the latest report.
/// </remarks>
public static class TreasuryAccountScope
{
    public static async Task<TreasuryAccountScopeResult> ResolveAsync(
        IReadOnlyList<FundAccountSummary> accounts,
        BrokeragePortfolioSyncService? brokerageSync,
        CancellationToken ct = default)
        => Resolve(accounts, await ReadEvidenceAsync(accounts, brokerageSync, ct).ConfigureAwait(false));

    /// <summary>Reads what is retained about each broker account, once for every total built from it.</summary>
    /// <param name="accounts">Fund accounts visible to this operator.</param>
    /// <param name="brokerageSync">Source of retained broker links and reports, when available.</param>
    /// <param name="ct">Cancels the evidence read.</param>
    /// <param name="selected">Exact balance snapshots displayed by the current treasury review.</param>
    /// <param name="past">
    /// The date the total is for and each account's balance on it, when that is not now. Links are then
    /// read as of that date, and a balance whose link is not retained stays counted and is noted. An
    /// account without a balance on the date is only described by its nearest link.
    /// </param>
    internal static async Task<TreasuryAccountEvidence> ReadEvidenceAsync(
        IReadOnlyList<FundAccountSummary> accounts,
        BrokeragePortfolioSyncService? brokerageSync,
        CancellationToken ct = default,
        TreasuryPastBalances? past = null,
        IReadOnlyDictionary<Guid, AccountBalanceSnapshotDto?>? selected = null)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        var states = new Dictionary<Guid, BrokerReportedAccountStateDto>();
        var balances = new Dictionary<Guid, BrokerReportedAccountStateDto>();
        var verifiedOrigins = new HashSet<Guid>();
        var unsynced = new HashSet<Guid>();
        var unreadable = new HashSet<Guid>();
        var earlierLink = new HashSet<Guid>();
        var notRetained = new HashSet<Guid>();
        if (brokerageSync is not null)
        {
            foreach (var account in accounts)
            {
                ct.ThrowIfCancellationRequested();
                var pastBalance = past?.Balances.GetValueOrDefault(account.AccountId);
                if (past is not null && pastBalance is null)
                {
                    if (await brokerageSync.GetNearestLinkAsync(account.AccountId, past.Date, ct).ConfigureAwait(false) is { } nearest)
                        balances[account.AccountId] = BrokerReportedAccountState.NotReported(account.AccountId, nearest, nearest.LinkedAt);
                    continue;
                }

                var state = await brokerageSync.GetReportedAccountStateAsync(account.AccountId, ct).ConfigureAwait(false);
                // A link made after the date says nothing about the account on it.
                if (state is not null && past is not null
                    && !await brokerageSync.WasLinkedByAsync(account.AccountId, past.Date, ct).ConfigureAwait(false))
                    state = null;
                if (state is not null)
                    states[account.AccountId] = balances[account.AccountId] = state;

                // After a relink the retained balance can still be the earlier link's, so the balance is
                // classified by the link it was read through and not by the one in force.
                var found = past is not null
                    ? await brokerageSync.GetBalanceOriginAsync(account.AccountId, pastBalance, past.Date, ct).ConfigureAwait(false)
                    : selected is not null
                        ? await brokerageSync.GetBalanceOriginAsync(account.AccountId, selected[account.AccountId], null, ct).ConfigureAwait(false)
                        : await brokerageSync.GetBalanceOriginAsync(account.AccountId, ct).ConfigureAwait(false);
                if (found is not { } origin)
                    continue;
                if (origin.IsEarlierLink)
                    earlierLink.Add(account.AccountId);
                else if (origin.Link is { LinkId: { } id } current && id != Guid.Empty &&
                    state?.LinkId == id && current.FundAccountId == account.AccountId &&
                    state.FundAccountId == account.AccountId && state.ProviderId == current.ProviderId &&
                    state.ExternalAccountId == current.ExternalAccountId && state.Environment == current.Environment &&
                    state.ConnectionId == current.ConnectionId)
                    verifiedOrigins.Add(account.AccountId);
                if (origin.Link is not { } link)
                {
                    balances.Remove(account.AccountId);
                    (past is not null ? notRetained : origin.IsUnreadable ? unreadable : unsynced).Add(account.AccountId);
                }
                else if (state is null || state.LinkId != link.LinkId || state.ExternalAccountId != link.ExternalAccountId)
                {
                    balances[account.AccountId] = BrokerReportedAccountState.NotReported(account.AccountId, link, link.LinkedAt);
                }
            }
        }

        return new TreasuryAccountEvidence(states, balances, unsynced)
        {
            Unreadable = unreadable,
            EarlierLink = earlierLink,
            NotRetained = notRetained,
            VerifiedOrigins = verifiedOrigins
        };
    }

    /// <param name="named">
    /// Whether notes give account codes. False gives counts only, for a reader who may not see these accounts.
    /// </param>
    internal static TreasuryAccountScopeResult Resolve(
        IReadOnlyList<FundAccountSummary> accounts,
        TreasuryAccountEvidence evidence,
        bool named = true)
    {
        var groups = new List<(FundAccountSummary StandsFor, BrokerLink[] Links)>();
        var countedAs = new Dictionary<Guid, FundAccountSummary>();
        foreach (var links in GroupByBrokerAccount(accounts, evidence))
        {
            // A link without a balance has no snapshot date, so it only stands when none has one.
            var latest = links.Max(static link => link.Account.LastSnapshotDate);
            var candidates = links.Where(link => link.Account.LastSnapshotDate == latest).ToArray();
            var current = candidates.Where(link => !evidence.EarlierLink.Contains(link.Account.AccountId)).ToArray();
            var stands = BrokerFinancingCapacity.Representative((current.Length > 0 ? current : candidates).Select(static link => link.State));
            var standsFor = links.First(link => ReferenceEquals(link.State, stands)).Account;
            groups.Add((standsFor, links));
            foreach (var link in links.Where(link => !ReferenceEquals(link.State, stands)))
                countedAs[link.Account.AccountId] = standsFor;
        }

        var distinct = accounts
            .Where(account => !evidence.Unsynced.Contains(account.AccountId) && !evidence.Unreadable.Contains(account.AccountId)
                && !countedAs.ContainsKey(account.AccountId))
            .ToArray();
        var hasRealBalance = distinct.Any(account => TreasuryCashBasis.HasObservation(account) && !IsTest(account));
        var counted = hasRealBalance ? distinct.Where(account => !IsTest(account)).ToArray() : distinct;

        // A borrowing figure belongs to an account that can carry one. When another type of account stands
        // for the balance, the broker account's own margin-capable link still gives its margin debit.
        var countedIds = counted.Select(static account => account.AccountId).ToHashSet();
        var marginAccounts = counted.Where(static account => TreasuryMarginBasis.CanCarryMargin(account.AccountType)).ToList();
        foreach (var (standsFor, links) in groups)
        {
            var capable = links.Where(static link => TreasuryMarginBasis.CanCarryMargin(link.Account.AccountType)).ToArray();
            if (capable.Length == 0 || !countedIds.Contains(standsFor.AccountId) || TreasuryMarginBasis.CanCarryMargin(standsFor.AccountType))
                continue;
            var reported = BrokerFinancingCapacity.Representative(capable.Select(static link => link.State));
            marginAccounts.Add(capable.First(link => ReferenceEquals(link.State, reported)).Account);
        }

        var leftOut = new Dictionary<Guid, string>();
        var unsynced = new List<string>();
        var unreadable = new List<string>();
        var duplicates = new List<string>();
        var test = new List<string>();
        foreach (var account in accounts)
        {
            if (evidence.Unsynced.Contains(account.AccountId))
            {
                leftOut[account.AccountId] = "Balance read through an earlier broker link. The new link has not synced yet.";
                unsynced.Add(account.AccountCode);
            }
            else if (evidence.Unreadable.Contains(account.AccountId))
            {
                leftOut[account.AccountId] = "The saved broker link records could not be read, so the link behind this balance is unknown.";
                unreadable.Add(account.AccountCode);
            }
            else if (hasRealBalance && IsTest(account))
            {
                leftOut[account.AccountId] = "Paper or test balance, kept apart from real money.";
                test.Add(account.AccountCode);
            }
            else if (countedAs.TryGetValue(account.AccountId, out var standsFor))
            {
                leftOut[account.AccountId] = $"Same broker account as {(named ? standsFor.AccountCode : "another account")}, which is counted.";
                duplicates.Add($"{account.AccountCode} (counted as {standsFor.AccountCode})");
            }
        }

        var notes = new List<string>(4);
        if (duplicates.Count > 0)
            notes.Add($"{Number(duplicates.Count)} account(s) repeat a broker account that is already counted and are left out of the totals{Names(duplicates)}.");
        if (unsynced.Count > 0)
            notes.Add($"{Number(unsynced.Count)} account(s) hold a balance from an earlier broker link and are left out of the totals, because the new link has not synced yet{Names(unsynced)}.");
        if (unreadable.Count > 0)
            notes.Add($"{Number(unreadable.Count)} account(s) are left out of the totals, because their saved broker link records could not be read{Names(unreadable)}.");
        if (test.Count > 0)
            notes.Add($"{Number(test.Count)} paper or test account(s) are left out of the totals{Names(test)}.");
        else if (!hasRealBalance && distinct.Any(account => TreasuryCashBasis.HasObservation(account)))
            notes.Add("Every balance here comes from a paper or test account.");

        var notRetained = accounts.Where(account => evidence.NotRetained.Contains(account.AccountId)).Select(static account => account.AccountCode).ToArray();
        if (notRetained.Length > 0)
            notes.Add($"{Number(notRetained.Length)} account(s) are counted although the broker link behind their balance on this date is not retained, so the total can include a repeated or paper balance{Names(notRetained)}.");

        return new TreasuryAccountScopeResult(counted, evidence.States, notes, leftOut) { MarginAccounts = marginAccounts };

        string Names(IReadOnlyCollection<string> codes) => named ? $": {string.Join(", ", codes)}" : string.Empty;

        // Links to one broker account are all paper or all real, as the link that stands for it says.
        // Otherwise a repeat could be reported as counted elsewhere when nothing is counted.
        bool IsTest(FundAccountSummary account)
        {
            var standsFor = countedAs.GetValueOrDefault(account.AccountId, account);
            return standsFor.IsTestBalance || evidence.Balances.TryGetValue(standsFor.AccountId, out var state) && IsTestEnvironment(state.Environment);
        }
    }

    /// <summary>
    /// Describes the counted accounts whose broker account is also linked to an account outside
    /// <paramref name="row"/>, or null when there is none. Each such row counts its own link.
    /// </summary>
    /// <param name="nameOf">
    /// The account code the reader may see, or null for an account in another fund, which is then only
    /// counted. Null altogether gives counts only.
    /// </param>
    internal static string? DescribeShared(
        IReadOnlyList<FundAccountSummary> row,
        IReadOnlyList<FundAccountSummary> counted,
        IReadOnlyList<FundAccountSummary> all,
        TreasuryAccountEvidence evidence,
        Func<FundAccountSummary, string?>? nameOf)
    {
        var inRow = row.Select(static account => account.AccountId).ToHashSet();
        var countedIds = counted.Select(static account => account.AccountId).ToHashSet();
        var shared = 0;
        var details = new List<string>();
        foreach (var links in GroupByBrokerAccount(all, evidence))
        {
            var elsewhere = links.Where(link => !inRow.Contains(link.Account.AccountId)).Select(static link => link.Account).ToArray();
            if (elsewhere.Length == 0 || links.FirstOrDefault(link => countedIds.Contains(link.Account.AccountId)) is not { } mine)
                continue;
            shared++;
            if (nameOf is null || nameOf(mine.Account) is not { } name)
                continue;
            var others = elsewhere.Select(nameOf).OfType<string>().ToList();
            var unnamed = elsewhere.Length - others.Count;
            if (unnamed > 0)
                others.Add(unnamed == 1 ? "1 account in another fund" : $"{Number(unnamed)} accounts in other funds");
            details.Add($"{name} (shared with {string.Join(", ", others)})");
        }

        return shared == 0
            ? null
            : $"{Number(shared)} account(s) share a broker account with a link outside this row{(details.Count == 0 ? string.Empty : $": {string.Join(", ", details)}")}. Each row counts its own link, so these rows can add up to more than the company row.";
    }

    private static IEnumerable<BrokerLink[]> GroupByBrokerAccount(IReadOnlyList<FundAccountSummary> accounts, TreasuryAccountEvidence evidence)
    {
        var linked = accounts.Where(account => evidence.Balances.ContainsKey(account.AccountId))
            .ToDictionary(static account => account.AccountId);
        return BrokerFinancingCapacity.GroupSameAccount(linked.Keys.Select(id => evidence.Balances[id]))
            .Select(states => states.Select(state => new BrokerLink(linked[state.FundAccountId], state)).ToArray());
    }

    // An environment that is not stated is not proof of either, so it stays counted.
    internal static bool IsTestEnvironment(string? environment)
        => environment?.Trim().ToLowerInvariant() is "paper" or "sandbox" or "test";

    private static string Number(int count) => count.ToString(CultureInfo.InvariantCulture);

    private sealed record BrokerLink(FundAccountSummary Account, BrokerReportedAccountStateDto State);
}

/// <param name="States">Each broker account's retained report, for every account that has one.</param>
/// <param name="Balances">The broker account and environment each account's balance was read from.</param>
/// <param name="Unsynced">Accounts whose balance is an earlier link's that retained history cannot classify.</param>
internal sealed record TreasuryAccountEvidence(
    IReadOnlyDictionary<Guid, BrokerReportedAccountStateDto> States,
    IReadOnlyDictionary<Guid, BrokerReportedAccountStateDto> Balances,
    IReadOnlySet<Guid> Unsynced)
{
    /// <summary>Accounts whose link records could not be read, so their balance cannot be classified.</summary>
    public IReadOnlySet<Guid> Unreadable { get; init; } = new HashSet<Guid>();

    /// <summary>Accounts whose balance was read through a link that has since been replaced.</summary>
    public IReadOnlySet<Guid> EarlierLink { get; init; } = new HashSet<Guid>();

    /// <summary>
    /// Accounts whose link on a past date is not retained. They stay counted, because leaving one out
    /// could drop real money.
    /// </summary>
    public IReadOnlySet<Guid> NotRetained { get; init; } = new HashSet<Guid>();

    /// <summary>The selected balance belongs to the exact current broker link used for institution review.</summary>
    public IReadOnlySet<Guid> VerifiedOrigins { get; init; } = new HashSet<Guid>();
}

/// <param name="Date">The past date a total is for.</param>
/// <param name="Balances">Each account's latest balance on or before that date, for every account that has one.</param>
internal sealed record TreasuryPastBalances(DateOnly Date, IReadOnlyDictionary<Guid, AccountBalanceSnapshotDto> Balances);

/// <param name="Counted">Accounts whose money may be added.</param>
/// <param name="States">Each broker account's retained report, for every account that has one.</param>
/// <param name="Notes">What the totals leave out.</param>
/// <param name="LeftOut">Why each account that is not counted is left out.</param>
public sealed record TreasuryAccountScopeResult(
    IReadOnlyList<FundAccountSummary> Counted,
    IReadOnlyDictionary<Guid, BrokerReportedAccountStateDto> States,
    IReadOnlyList<string> Notes,
    IReadOnlyDictionary<Guid, string> LeftOut)
{
    /// <summary>
    /// The accounts whose reported margin debit may be added: one for each broker account counted, and only
    /// types that can borrow.
    /// </summary>
    public IReadOnlyList<FundAccountSummary> MarginAccounts { get; init; } = [];
}
