using Meridian.Ledger;

namespace Meridian.Storage.Ledger;

/// <summary>
/// Reads the posting window (first and last posting instant) of legacy ticker-keyed per-security
/// accounts, so their tickers can be resolved in the era they were posted in
/// (<see cref="LedgerSecurityKeyMigration.ResolveLegacyTickerAsync"/>; Security Master review
/// Priority 2 step 3).
/// </summary>
public static class LedgerLegacyPostingWindows
{
    /// <summary>
    /// Returns the posting window of each account in <paramref name="legacyAccounts"/> from the
    /// journals of <paramref name="ledgerBookId"/> that occurred at or before <paramref name="asOfUtc"/>.
    /// A store that does not support scoped journal queries yields no windows, and callers fall back
    /// to resolving at the report instant.
    /// </summary>
    public static async Task<IReadOnlyDictionary<LedgerAccount, LedgerAccountPostingWindow>> ReadAsync(
        ILedgerJournalStore store,
        Guid ledgerBookId,
        IReadOnlyCollection<LedgerAccount> legacyAccounts,
        DateTimeOffset asOfUtc,
        LedgerLineDimensionSet? lineDimensions = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(legacyAccounts);

        var windows = new Dictionary<LedgerAccount, LedgerAccountPostingWindow>();
        if (legacyAccounts.Count == 0)
            return windows;

        var wanted = legacyAccounts.ToHashSet();
        foreach (var accountName in wanted.Select(static account => account.Name).Distinct(StringComparer.Ordinal))
        {
            IReadOnlyList<LedgerJournalEntryRecord> entries;
            try
            {
                entries = await store.QueryAsync(
                    new LedgerJournalEntryQuery(
                        LedgerBookId: ledgerBookId,
                        LineDimensions: lineDimensions,
                        AccountName: accountName,
                        OccurredTo: asOfUtc),
                    ct).ConfigureAwait(false);
            }
            catch (NotSupportedException)
            {
                return new Dictionary<LedgerAccount, LedgerAccountPostingWindow>();
            }

            foreach (var record in entries)
            {
                var postedAt = record.Entry.Timestamp;
                if (postedAt > asOfUtc)
                    continue;

                foreach (var line in record.Entry.Lines)
                {
                    // A journal is returned whole when any leg matches the scope, so legs of other
                    // entities or sleeves must not widen this scope's posting window.
                    if (!wanted.Contains(line.Account) || !LedgerDimensionScope.Matches(line.Dimensions, lineDimensions))
                        continue;

                    windows[line.Account] = windows.TryGetValue(line.Account, out var window)
                        ? window.Including(postedAt)
                        : new LedgerAccountPostingWindow(postedAt, postedAt);
                }
            }
        }

        return windows;
    }
}
