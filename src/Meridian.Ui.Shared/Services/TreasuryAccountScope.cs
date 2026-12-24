using System.Globalization;
using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Decides which fund accounts a money total may add. One broker account linked to two fund accounts
/// is one balance, and paper or test money is never added to real money.
/// </summary>
/// <remarks>
/// Only the totals are narrowed: every account stays listed, and each one left out is counted in a
/// note. The duplicate rule is <see cref="BrokerFinancingCapacity"/>'s, so the treasury, borrowing and
/// reporting totals agree on which row stands for a broker account.
/// </remarks>
public static class TreasuryAccountScope
{
    public static async Task<TreasuryAccountScopeResult> ResolveAsync(
        IReadOnlyList<FundAccountSummary> accounts,
        BrokeragePortfolioSyncService? brokerageSync,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        var states = new Dictionary<Guid, BrokerReportedAccountStateDto>();
        if (brokerageSync is not null)
        {
            foreach (var account in accounts.Where(static account => TreasuryMarginBasis.CanCarryMargin(account.AccountType)))
            {
                ct.ThrowIfCancellationRequested();
                if (await brokerageSync.GetReportedAccountStateAsync(account.AccountId, ct).ConfigureAwait(false) is { } state)
                    states[account.AccountId] = state;
            }
        }

        return Resolve(accounts, states);
    }

    internal static TreasuryAccountScopeResult Resolve(
        IReadOnlyList<FundAccountSummary> accounts,
        IReadOnlyDictionary<Guid, BrokerReportedAccountStateDto> states)
    {
        var represented = BrokerFinancingCapacity.ChooseRepresentatives(states.Values);
        var distinct = accounts
            .Where(account => !represented.TryGetValue(account.AccountId, out var stands) || stands)
            .ToArray();
        var hasRealBalance = distinct.Any(account => TreasuryCashBasis.HasObservation(account) && !IsTest(account));
        var counted = hasRealBalance ? distinct.Where(account => !IsTest(account)).ToArray() : distinct;

        var notes = new List<string>(3);
        var duplicates = accounts.Count - distinct.Length;
        if (duplicates > 0)
            notes.Add($"{Number(duplicates)} account(s) repeat a broker account that is already counted and are left out of the totals.");
        var test = distinct.Length - counted.Length;
        if (test > 0)
            notes.Add($"{Number(test)} paper or test account(s) are left out of the totals.");
        else if (!hasRealBalance && distinct.Any(account => TreasuryCashBasis.HasObservation(account)))
            notes.Add("Every balance here comes from a paper or test account.");

        return new TreasuryAccountScopeResult(counted, states, notes);

        bool IsTest(FundAccountSummary account)
            => account.IsTestBalance || states.TryGetValue(account.AccountId, out var state) && IsTestEnvironment(state.Environment);
    }

    // An environment that is not stated is not proof of either, so it stays counted.
    internal static bool IsTestEnvironment(string? environment)
        => environment?.Trim().ToLowerInvariant() is "paper" or "sandbox" or "test";

    private static string Number(int count) => count.ToString(CultureInfo.InvariantCulture);
}

/// <param name="Counted">Accounts whose money may be added.</param>
/// <param name="States">Each broker account's retained report, for every account that has one.</param>
/// <param name="Notes">What the totals leave out.</param>
public sealed record TreasuryAccountScopeResult(
    IReadOnlyList<FundAccountSummary> Counted,
    IReadOnlyDictionary<Guid, BrokerReportedAccountStateDto> States,
    IReadOnlyList<string> Notes);
