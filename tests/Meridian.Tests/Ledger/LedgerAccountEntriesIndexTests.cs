using FluentAssertions;
using Meridian.Ledger;
using Xunit;

namespace Meridian.Tests.Ledger;

/// <summary>
/// <see cref="Meridian.Ledger.Ledger.GetEntries(LedgerAccount, DateTimeOffset?, DateTimeOffset?)"/>
/// reads an account's lines from its per-account index. It must return exactly the lines, in
/// exactly the order, that filtering the timestamp-ordered journal returns.
/// </summary>
public sealed class LedgerAccountEntriesIndexTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 2, 14, 30, 0, TimeSpan.Zero);

    [Fact]
    public void GetEntries_MatchesAJournalScan_ForBackDatedTiedAndRepeatedLines()
    {
        var ledger = new Meridian.Ledger.Ledger();
        var cash = LedgerAccounts.Cash;
        var capital = LedgerAccounts.CapitalAccount;
        var fees = new LedgerAccount("Fees", LedgerAccountType.Expense);
        var random = new Random(20261207);

        for (var index = 0; index < 400; index++)
        {
            // Mostly chronological, with back-dated posts, repeated timestamps (including the
            // same instant at another offset) and journals that touch one account twice.
            var minutes = index - (random.Next(5) == 0 ? random.Next(60) : 0);
            var timestamp = Start.AddMinutes(minutes / 3);
            if (random.Next(7) == 0)
                timestamp = timestamp.ToOffset(TimeSpan.FromHours(-5));
            var amount = 10m + index;

            List<(LedgerAccount account, decimal debit, decimal credit)> lines = random.Next(4) == 0
                ? [(cash, amount, 0m), (cash, 1m, 0m), (fees, 2m, 0m), (capital, 0m, amount + 3m)]
                : [(cash, amount, 0m), (capital, 0m, amount)];
            ledger.PostLines(timestamp, $"Journal {index}", lines);
        }

        DateTimeOffset?[] bounds =
        [
            null,
            Start.AddMinutes(-1),
            Start,
            Start.AddMinutes(40),
            Start.AddMinutes(40).ToOffset(TimeSpan.FromHours(9)),
            Start.AddMinutes(90).AddTicks(1),
            Start.AddMinutes(500)
        ];

        foreach (var account in new[] { cash, capital, fees, new LedgerAccount("Never posted", LedgerAccountType.Asset) })
        {
            ledger.GetEntries(account).Should().Equal(Scan(ledger, account, null, null));
            foreach (var from in bounds)
            {
                foreach (var to in bounds)
                {
                    if (from is not null && to is not null && from > to)
                        continue;

                    ledger.GetEntries(account, from, to).Should().Equal(Scan(ledger, account, from, to),
                        $"{account.Name} from {from:O} to {to:O} must match the journal scan");
                }
            }
        }
    }

    [Fact]
    public void GetEntries_RejectsAnInvertedRange()
    {
        var ledger = new Meridian.Ledger.Ledger();

        var act = () => ledger.GetEntries(LedgerAccounts.Cash, Start.AddMinutes(1), Start);

        act.Should().Throw<ArgumentException>();
    }

    // The behaviour the index replaced: filter the timestamp-ordered journal, then its lines.
    private static List<LedgerEntry> Scan(Meridian.Ledger.Ledger ledger, LedgerAccount account,
        DateTimeOffset? from, DateTimeOffset? to)
        => ledger.Journal
            .Where(journal => (!from.HasValue || journal.Timestamp >= from.Value) && (!to.HasValue || journal.Timestamp <= to.Value))
            .SelectMany(static journal => journal.Lines)
            .Where(line => line.Account == account)
            .ToList();
}
