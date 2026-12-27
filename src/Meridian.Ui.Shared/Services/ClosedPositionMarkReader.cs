using System.Globalization;
using Meridian.Application.Accounting;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.Ui.Shared.Services;

/// <summary>Fair-value marks to release for sold holdings, and those left for an operator to review.</summary>
internal sealed record ClosedPositionMarks(IReadOnlyList<MarkToMarketPosition> Positions, IReadOnlyList<string> Notes);

/// <summary>
/// Finds holdings that the position snapshot no longer lists but whose earlier marks are still in the
/// ledger. A sale removes the holding's cost, not the unrealized gain or loss posted on top of it, so
/// each one is returned as a zero-quantity position whose valuation takes the remaining mark out. A
/// mark is released only when the ledger agrees that no cost is left; otherwise releasing it would
/// write a missing or late fill off as an unrealized loss.
/// </summary>
internal static class ClosedPositionMarkReader
{
    public static async Task<ClosedPositionMarks> ReadAsync(
        ILedgerJournalStore store,
        DailyValuationScheduleWorkItem item,
        IReadOnlyList<MarkToMarketPosition> held,
        DateTimeOffset asOfUtc,
        CancellationToken ct)
    {
        var entityId = item.EntityId!.Trim();
        var accountIds = item.PositionSnapshotScopes.Select(static scope => scope.AccountId.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var heldKeys = held.Select(static position => (position.SecurityId, Account: position.FinancialAccountId?.Trim().ToUpperInvariant()))
            .ToHashSet();
        var accounts = (await EntitySecuritiesLines.ReadAsync(store, item.LedgerBookId, entityId, asOfUtc, ct).ConfigureAwait(false))
            .Where(pair => pair.Key.FinancialAccountId is { } id && accountIds.Contains(id.Trim()))
            .ToArray();
        // A holding that predates SecurityId keying still has cost on a ticker-keyed account, which
        // the carrying value merges. Its marks alone cannot then prove that the position is closed.
        var accountsWithLegacyCost = accounts
            .Where(static pair => !pair.Key.IsSecurityKeyed && Rounded(pair.Value.Attributed, currency: null) != 0m)
            .Select(static pair => pair.Key.FinancialAccountId!.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var positions = new List<MarkToMarketPosition>();
        var notes = new List<string>();
        foreach (var (account, lines) in accounts
                     .Where(static pair => pair.Key.IsSecurityKeyed)
                     .OrderBy(static pair => pair.Key.FinancialAccountId, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(static pair => pair.Key.SecurityId))
        {
            var accountId = account.FinancialAccountId!.Trim();
            if (heldKeys.Contains((account.SecurityId, accountId.ToUpperInvariant())))
                continue;

            var attributed = lines.Attributed.ToArray();
            var marks = attributed.Where(static row => ValuationJournalClassifier.IsFairValueOnly(row.Entry)).ToArray();
            var markBalance = Rounded(marks, item.Currency);
            if (markBalance == 0m)
                continue;

            var symbol = marks.OrderByDescending(static row => row.Entry.Timestamp)
                .Select(static row => row.Line.Account.Symbol ?? row.Entry.Metadata.Symbol)
                .FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value)) ?? account.SecurityId!.Value.ToString("D");
            var cost = Rounded(attributed.Where(static row => !ValuationJournalClassifier.IsFairValueOnly(row.Entry)), item.Currency);
            var reason = cost != 0m
                ? string.Create(CultureInfo.InvariantCulture, $"the ledger still carries {cost} of cost for it")
                : lines is { HasOtherEntities: true, HasUnscopedLines: true }
                    ? "other entities post to the same account and some journals do not name an entity"
                    : accountsWithLegacyCost.Contains(accountId)
                        ? "the account still has ticker-keyed holdings that must be reclassed first"
                        : null;
            if (reason is null)
            {
                positions.Add(new MarkToMarketPosition(symbol, 0m, 0m, accountId, SecurityId: account.SecurityId));
                continue;
            }

            notes.Add(string.Create(CultureInfo.InvariantCulture,
                $"{symbol}: account '{accountId}' no longer holds it, but a mark of {markBalance} was not released because {reason}."));
        }

        return new ClosedPositionMarks(positions, notes);
    }

    private static decimal Rounded(IEnumerable<(JournalEntry Entry, LedgerEntry Line)> rows, string? currency)
    {
        var total = rows.Sum(static row => row.Line.Debit - row.Line.Credit);
        return currency is null ? LedgerCurrencyRounding.RoundCurrency(total) : LedgerCurrencyRounding.RoundCurrency(total, currency);
    }
}
