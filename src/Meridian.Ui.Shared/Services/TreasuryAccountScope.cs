using System.Globalization;
using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Decides which fund accounts a money total may add. One broker account linked to two fund accounts
/// is one balance, paper or test money is never added to real money, and a balance read through an
/// earlier broker link is not taken for the new link's.
/// </summary>
/// <remarks>
/// Only the totals are narrowed: every account stays listed, and each one left out is named in a note.
/// What counts as the same broker account is <see cref="BrokerFinancingCapacity"/>'s rule. The row that
/// stands for it here is the latest report among the links that have a balance, because a row without
/// one would drop the money.
/// </remarks>
public static class TreasuryAccountScope
{
    public static async Task<TreasuryAccountScopeResult> ResolveAsync(
        IReadOnlyList<FundAccountSummary> accounts,
        BrokeragePortfolioSyncService? brokerageSync,
        CancellationToken ct = default)
        => Resolve(accounts, await ReadEvidenceAsync(accounts, brokerageSync, ct).ConfigureAwait(false));

    /// <summary>Reads what is retained about each broker account, once for every total built from it.</summary>
    internal static async Task<TreasuryAccountEvidence> ReadEvidenceAsync(
        IReadOnlyList<FundAccountSummary> accounts,
        BrokeragePortfolioSyncService? brokerageSync,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        var states = new Dictionary<Guid, BrokerReportedAccountStateDto>();
        var balances = new Dictionary<Guid, BrokerReportedAccountStateDto>();
        var unsynced = new HashSet<Guid>();
        if (brokerageSync is not null)
        {
            foreach (var account in accounts.Where(static account => TreasuryMarginBasis.CanCarryMargin(account.AccountType)))
            {
                ct.ThrowIfCancellationRequested();
                var state = await brokerageSync.GetReportedAccountStateAsync(account.AccountId, ct).ConfigureAwait(false);
                if (state is not null)
                    states[account.AccountId] = balances[account.AccountId] = state;

                // After a relink the retained balance can still be the earlier link's, so the balance is
                // classified by the link it was read through and not by the one in force.
                if (await brokerageSync.GetBalanceOriginAsync(account.AccountId, ct).ConfigureAwait(false) is not { } origin)
                    continue;
                if (origin.Link is not { } link)
                {
                    balances.Remove(account.AccountId);
                    unsynced.Add(account.AccountId);
                }
                else if (state is null || state.LinkId != link.LinkId || state.ExternalAccountId != link.ExternalAccountId)
                {
                    balances[account.AccountId] = BrokerReportedAccountState.NotReported(account.AccountId, link, link.LinkedAt);
                }
            }
        }

        return new TreasuryAccountEvidence(states, balances, unsynced);
    }

    /// <param name="nameOf">How a note names an account; its account code by default.</param>
    internal static TreasuryAccountScopeResult Resolve(
        IReadOnlyList<FundAccountSummary> accounts,
        TreasuryAccountEvidence evidence,
        Func<FundAccountSummary, string>? nameOf = null)
    {
        nameOf ??= static account => account.AccountCode;
        var countedAs = new Dictionary<Guid, FundAccountSummary>();
        foreach (var links in GroupByBrokerAccount(accounts, evidence))
        {
            var observed = links.Where(static link => TreasuryCashBasis.HasObservation(link.Account)).ToArray();
            var candidates = observed.Length > 0 ? observed : links;
            var stands = BrokerFinancingCapacity.Representative(candidates.Select(static link => link.State));
            var standsFor = links.First(link => ReferenceEquals(link.State, stands)).Account;
            foreach (var link in links.Where(link => !ReferenceEquals(link.State, stands)))
                countedAs[link.Account.AccountId] = standsFor;
        }

        var distinct = accounts
            .Where(account => !evidence.Unsynced.Contains(account.AccountId) && !countedAs.ContainsKey(account.AccountId))
            .ToArray();
        var hasRealBalance = distinct.Any(account => TreasuryCashBasis.HasObservation(account) && !IsTest(account));
        var counted = hasRealBalance ? distinct.Where(account => !IsTest(account)).ToArray() : distinct;

        var leftOut = new Dictionary<Guid, string>();
        var unsynced = new List<string>();
        var duplicates = new List<string>();
        var test = new List<string>();
        foreach (var account in accounts)
        {
            if (evidence.Unsynced.Contains(account.AccountId))
            {
                leftOut[account.AccountId] = "Balance read through an earlier broker link. The new link has not synced yet.";
                unsynced.Add(nameOf(account));
            }
            else if (hasRealBalance && IsTest(account))
            {
                leftOut[account.AccountId] = "Paper or test balance, kept apart from real money.";
                test.Add(nameOf(account));
            }
            else if (countedAs.TryGetValue(account.AccountId, out var standsFor))
            {
                leftOut[account.AccountId] = $"Same broker account as {nameOf(standsFor)}, which is counted.";
                duplicates.Add($"{nameOf(account)} (counted as {nameOf(standsFor)})");
            }
        }

        var notes = new List<string>(3);
        if (duplicates.Count > 0)
            notes.Add($"{Number(duplicates.Count)} account(s) repeat a broker account that is already counted and are left out of the totals: {string.Join(", ", duplicates)}.");
        if (unsynced.Count > 0)
            notes.Add($"{Number(unsynced.Count)} account(s) hold a balance from an earlier broker link and are left out of the totals, because the new link has not synced yet: {string.Join(", ", unsynced)}.");
        if (test.Count > 0)
            notes.Add($"{Number(test.Count)} paper or test account(s) are left out of the totals: {string.Join(", ", test)}.");
        else if (!hasRealBalance && distinct.Any(account => TreasuryCashBasis.HasObservation(account)))
            notes.Add("Every balance here comes from a paper or test account.");

        return new TreasuryAccountScopeResult(counted, evidence.States, notes, leftOut);

        bool IsTest(FundAccountSummary account)
            => account.IsTestBalance || evidence.Balances.TryGetValue(account.AccountId, out var state) && IsTestEnvironment(state.Environment);
    }

    /// <summary>
    /// Names the counted accounts whose broker account is also linked to an account outside
    /// <paramref name="row"/>, or null when there is none. Each such row counts its own link.
    /// </summary>
    internal static string? DescribeShared(
        IReadOnlyList<FundAccountSummary> row,
        IReadOnlyList<FundAccountSummary> counted,
        IReadOnlyList<FundAccountSummary> all,
        TreasuryAccountEvidence evidence,
        Func<FundAccountSummary, string> nameOf)
    {
        var inRow = row.Select(static account => account.AccountId).ToHashSet();
        var countedIds = counted.Select(static account => account.AccountId).ToHashSet();
        var shared = new List<string>();
        foreach (var links in GroupByBrokerAccount(all, evidence))
        {
            var elsewhere = links.Where(link => !inRow.Contains(link.Account.AccountId)).Select(link => nameOf(link.Account)).ToArray();
            if (elsewhere.Length > 0 && links.FirstOrDefault(link => countedIds.Contains(link.Account.AccountId)) is { } mine)
                shared.Add($"{nameOf(mine.Account)} (also linked as {string.Join(", ", elsewhere)})");
        }

        return shared.Count == 0
            ? null
            : $"{Number(shared.Count)} account(s) share a broker account with a link outside this row: {string.Join(", ", shared)}. Each row counts its own link, so these rows can add up to more than the company row.";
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
    IReadOnlySet<Guid> Unsynced);

/// <param name="Counted">Accounts whose money may be added.</param>
/// <param name="States">Each broker account's retained report, for every account that has one.</param>
/// <param name="Notes">What the totals leave out.</param>
/// <param name="LeftOut">Why each account that is not counted is left out.</param>
public sealed record TreasuryAccountScopeResult(
    IReadOnlyList<FundAccountSummary> Counted,
    IReadOnlyDictionary<Guid, BrokerReportedAccountStateDto> States,
    IReadOnlyList<string> Notes,
    IReadOnlyDictionary<Guid, string> LeftOut);
