using FluentAssertions;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using Meridian.Ui.Shared.Services;

namespace Meridian.Tests.Ui;

/// <summary>
/// A generated report amount resolves each contributing line to the one retained journal that
/// holds it. The single-pass index must agree with scanning every journal per line, including
/// lines that are missing and lines that more than one retained journal claims.
/// </summary>
public sealed class ReportLedgerAmountContributingJournalIndexTests
{
    private static readonly LedgerAccount Cash = new("Assets:Cash", LedgerAccountType.Asset);
    private static readonly LedgerAccount Revenue = new("Revenue:Fees", LedgerAccountType.Revenue);
    private static readonly DateTimeOffset Posted = new(2026, 11, 30, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Index_AgreesWithAPerLineScanOfEveryJournal()
    {
        var random = new Random(7);
        var sharedLineIds = Enumerable.Range(0, 20).Select(_ => Guid.NewGuid()).ToArray();
        var journals = new List<LedgerJournalEntryRecord>();
        for (var i = 0; i < 300; i++)
        {
            // Draw some line ids from a small shared pool, so some lines appear in several journals.
            var debitId = random.Next(4) == 0 ? sharedLineIds[random.Next(sharedLineIds.Length)] : Guid.NewGuid();
            var creditId = Guid.NewGuid();
            journals.Add(Record(i, (debitId, Cash, 10m + i, 0m), (creditId, Revenue, 0m, 10m + i)));
        }
        var postedLineIds = journals.SelectMany(record => record.Entry.Lines.Select(line => line.EntryId)).Distinct().ToArray();
        var requested = postedLineIds.OrderBy(_ => random.Next()).Take(150)
            .Concat(sharedLineIds)
            .Append(Guid.NewGuid())          // never posted
            .Append(postedLineIds[3])        // requested twice
            .ToArray();

        var index = ReportLedgerAmountProvenanceService.IndexContributingJournals(journals, requested);

        foreach (var entryId in requested)
        {
            var scanned = journals.Where(record => record.Entry.Lines.Any(line => line.EntryId == entryId)).ToArray();
            if (scanned.Length == 0)
            {
                index.Should().NotContainKey(entryId);
                continue;
            }
            index[entryId].Count.Should().Be(scanned.Length);
            index[entryId].Record.Should().BeSameAs(scanned[0]);
        }
        index.Keys.Should().BeSubsetOf(requested);
        index.Values.Should().Contain(match => match.Count > 1, "the fixture must exercise ambiguous support");
    }

    [Fact]
    public void Index_WithNoRequestedLines_IsEmpty()
        => ReportLedgerAmountProvenanceService.IndexContributingJournals([Record(0, (Guid.NewGuid(), Cash, 1m, 0m),
            (Guid.NewGuid(), Revenue, 0m, 1m))], []).Should().BeEmpty();

    private static LedgerJournalEntryRecord Record(int sequence,
        params (Guid EntryId, LedgerAccount Account, decimal Debit, decimal Credit)[] lines)
    {
        var journalEntryId = Guid.NewGuid();
        var timestamp = Posted.AddMinutes(sequence);
        var description = $"Journal {sequence}";
        var entry = new JournalEntry(journalEntryId, timestamp, description,
            lines.Select(line => new LedgerEntry(line.EntryId, journalEntryId, timestamp, line.Account, line.Debit,
                line.Credit, description)).ToArray());
        return new LedgerJournalEntryRecord(entry, Guid.NewGuid(), Guid.NewGuid(), null, null, sequence, timestamp);
    }
}
