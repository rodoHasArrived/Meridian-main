using FluentAssertions;
using Meridian.Ledger;
using Xunit;

namespace Meridian.Tests.Ledger;

/// <summary>
/// Per-account reads (<see cref="Meridian.Ledger.Ledger.GetEntries(LedgerAccount, DateTimeOffset?, DateTimeOffset?)"/>
/// and <see cref="Meridian.Ledger.Ledger.GetRunningBalance"/>) are served from the account's balance
/// snapshots instead of a journal scan. These tests pin them to the journal-scan definition they replaced: every line of the account, in
/// journal order (posting timestamp, then posting order, then line order), filtered by journal timestamp.
/// </summary>
public sealed class LedgerAccountLineIndexTests
{
    private static readonly DateTimeOffset Start = new(2026, 3, 2, 14, 30, 0, TimeSpan.Zero);

    private static readonly LedgerAccount Cash = LedgerAccounts.Cash;
    private static readonly LedgerAccount Fees = LedgerAccounts.CommissionExpense;
    private static readonly LedgerAccount Revenue = new("Fee Revenue", LedgerAccountType.Revenue);
    private static readonly LedgerAccount BrokerCash = new("Cash", LedgerAccountType.Asset, FinancialAccountId: "Broker-1");
    private static readonly LedgerAccount BrokerCashOtherCase = new("Cash", LedgerAccountType.Asset, FinancialAccountId: "BROKER-1");

    private static readonly LedgerAccount[] Securities = Enumerable.Range(0, 6)
        .Select(index => LedgerAccounts.Securities(LedgerSecurityKey.Unresolved($"SYM{index}")))
        .ToArray();

    [Fact]
    public void GetEntries_MatchesJournalScan_ForEveryAccountAndRange()
    {
        var ledger = BuildRandomLedger(seed: 7, journalCount: 600);
        var bounds = RangeBounds(ledger);

        foreach (var account in ledger.Accounts)
        {
            ledger.GetEntries(account).Select(static line => line.EntryId)
                .Should().Equal(ScanEntries(ledger, account, null, null).Select(static line => line.EntryId));

            foreach (var from in bounds)
            {
                foreach (var to in bounds.Where(to => from is null || to is null || to >= from))
                {
                    ledger.GetEntries(account, from, to).Select(static line => line.EntryId)
                        .Should().Equal(ScanEntries(ledger, account, from, to).Select(static line => line.EntryId),
                            "account {0} in [{1}, {2}] must keep journal order", account, from, to);
                }
            }
        }
    }

    [Fact]
    public void GetRunningBalance_MatchesJournalScan_ForEveryAccountAndRange()
    {
        var ledger = BuildRandomLedger(seed: 11, journalCount: 600);
        var bounds = RangeBounds(ledger);

        foreach (var account in ledger.Accounts)
        {
            foreach (var from in bounds)
            {
                foreach (var to in bounds.Where(to => from is null || to is null || to >= from))
                {
                    ledger.GetRunningBalance(account, from, to)
                        .Should().Equal(ScanRunningBalance(ledger, account, from, to),
                            "account {0} in [{1}, {2}] must keep per-journal running balances", account, from, to);
                }
            }
        }
    }

    [Fact]
    public void GetRunningBalance_NetsRepeatedAccountLinesOfOneJournalIntoOnePoint()
    {
        var ledger = new Meridian.Ledger.Ledger();
        ledger.PostLines(Start, "fill and fee", [(Securities[0], 1_000m, 0m), (Cash, 0m, 1_000m), (Fees, 1.25m, 0m), (Cash, 0m, 1.25m)]);

        var points = ledger.GetRunningBalance(Cash);

        points.Should().ContainSingle();
        points[0].Credit.Should().Be(1_001.25m);
        points[0].Balance.Should().Be(-1_001.25m);
        ledger.GetEntries(Cash).Select(static line => line.Credit).Should().Equal(1_000m, 1.25m);
    }

    [Fact]
    public void GetEntries_CaseVariantFinancialAccountIds_ShareOneAccountsLines()
    {
        var ledger = new Meridian.Ledger.Ledger();
        ledger.PostLines(Start, "fund", [(BrokerCash, 500m, 0m), (Revenue, 0m, 500m)]);
        ledger.PostLines(Start.AddMinutes(1), "fund again", [(BrokerCashOtherCase, 250m, 0m), (Revenue, 0m, 250m)]);

        ledger.GetEntries(BrokerCash).Select(static line => line.Debit).Should().Equal(500m, 250m);
        ledger.GetEntries(BrokerCashOtherCase).Should().HaveCount(2);
        ledger.GetRunningBalance(BrokerCashOtherCase).Select(static point => point.Balance).Should().Equal(500m, 750m);
    }

    [Fact]
    public void GetEntries_UnpostedAccount_ReturnsEmptyAndDoesNotExposeTheIndex()
    {
        var ledger = new Meridian.Ledger.Ledger();
        ledger.PostLines(Start, "fund", [(Cash, 500m, 0m), (Revenue, 0m, 500m)]);

        ledger.GetEntries(Fees).Should().BeEmpty();
        ledger.GetRunningBalance(Fees).Should().BeEmpty();

        var first = (List<LedgerEntry>)ledger.GetEntries(Cash);
        first.Clear();
        ledger.GetEntries(Cash).Should().ContainSingle("callers receive a copy, not the account's snapshots");
    }

    [Fact]
    public void GetEntries_InvertedRange_Throws()
    {
        var ledger = BuildRandomLedger(seed: 3, journalCount: 10);

        var act = () => ledger.GetEntries(Cash, Start.AddDays(1), Start);

        act.Should().Throw<ArgumentException>();
    }

    private static Meridian.Ledger.Ledger BuildRandomLedger(int seed, int journalCount)
    {
        var random = new Random(seed);
        var ledger = new Meridian.Ledger.Ledger();
        for (var index = 0; index < journalCount; index++)
        {
            // Coarse timestamps force many equal-timestamp journals; some posts are back-dated.
            var timestamp = Start.AddMinutes(random.Next(0, journalCount / 4));
            var amount = random.Next(1, 10_000) / 100m;
            var security = Securities[random.Next(Securities.Length)];
            switch (random.Next(4))
            {
                case 0:
                    ledger.PostLines(timestamp, "buy", [(security, amount, 0m), (Cash, 0m, amount)]);
                    break;
                case 1:
                    ledger.PostLines(timestamp, "sell with fee",
                        [(Cash, amount, 0m), (security, 0m, amount), (Fees, 0.5m, 0m), (Cash, 0m, 0.5m)]);
                    break;
                case 2:
                    ledger.PostLines(timestamp, "broker fee income",
                        [(random.Next(2) == 0 ? BrokerCash : BrokerCashOtherCase, amount, 0m), (Revenue, 0m, amount)]);
                    break;
                default:
                    // Debit and credit on one account in one journal.
                    ledger.PostLines(timestamp, "round trip", [(Cash, amount, 0m), (Cash, 0m, amount)]);
                    break;
            }
        }

        return ledger;
    }

    private static DateTimeOffset?[] RangeBounds(Meridian.Ledger.Ledger ledger)
    {
        var first = ledger.Journal[0].Timestamp;
        var last = ledger.Journal[^1].Timestamp;
        var middle = ledger.Journal[ledger.Journal.Count / 2].Timestamp;
        return [null, first.AddTicks(-1), first, middle, middle.AddTicks(1), last, last.AddDays(1)];
    }

    private static List<LedgerEntry> ScanEntries(
        Meridian.Ledger.Ledger ledger, LedgerAccount account, DateTimeOffset? from, DateTimeOffset? to)
        => ledger.Journal
            .Where(journal => (from is null || journal.Timestamp >= from) && (to is null || journal.Timestamp <= to))
            .SelectMany(static journal => journal.Lines)
            .Where(line => line.Account == account)
            .ToList();

    private static List<LedgerBalancePoint> ScanRunningBalance(
        Meridian.Ledger.Ledger ledger, LedgerAccount account, DateTimeOffset? from, DateTimeOffset? to)
    {
        var points = new List<LedgerBalancePoint>();
        var running = from is { } lower ? ledger.GetBalanceAsOf(account, lower.AddTicks(-1)) : 0m;
        foreach (var journal in ledger.Journal)
        {
            if ((from is not null && journal.Timestamp < from) || (to is not null && journal.Timestamp > to))
                continue;

            var lines = journal.Lines.Where(line => line.Account == account).ToList();
            var debit = lines.Sum(static line => line.Debit);
            var credit = lines.Sum(static line => line.Credit);
            if (debit == 0m && credit == 0m)
                continue;

            running += Meridian.Ledger.Ledger.CalculateNetBalance(account, debit, credit);
            points.Add(new LedgerBalancePoint(journal.Timestamp, journal.JournalEntryId, journal.Description,
                debit, credit, running, journal.Metadata));
        }

        return points;
    }
}
