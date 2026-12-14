using FluentAssertions;
using Meridian.Contracts.Workstation;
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
    private static readonly LedgerAmountScopeDto Scope = new("tenant", "company", "fund", Guid.NewGuid(), Guid.NewGuid());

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

        var index = ReportLedgerAmountProvenanceService.IndexContributingJournals(journals, requested, Scope, default);

        foreach (var entryId in requested)
        {
            var scanned = journals.Where(record => record.Entry.Lines.Any(line => line.EntryId == entryId)).ToArray();
            if (scanned.Length == 0)
            {
                index.Should().NotContainKey(entryId);
                continue;
            }
            index[entryId].Count.Should().Be(scanned.Length);
            index[entryId].Posting.Record.Should().BeSameAs(scanned[0]);
            index[entryId].Posting.Line.Should().BeSameAs(scanned[0].Entry.Lines.Single(line => line.EntryId == entryId));
            index[entryId].Posting.Scope.Should().Be(Scope with { PeriodId = scanned[0].PeriodId });
        }
        index.Keys.Should().BeSubsetOf(requested);
        index.Values.Should().Contain(match => match.Count > 1, "the fixture must exercise ambiguous support");
    }

    [Fact]
    public void Index_PreservesReferenceOrderAndOmitsOnlyExactSiblingSubjects()
    {
        var scope = Scope with { FundProfileId = "fund / café" };
        var record = Record(0, (Guid.NewGuid(), Cash, 10m, 0m), (Guid.NewGuid(), Cash, 5m, 0m),
            (Guid.NewGuid(), Revenue, 0m, 15m));
        var entry = record.Entry;
        var historical = scope with { PeriodId = record.PeriodId };
        var subjects = entry.Lines.Select(line => PostedLedgerAmountProvenanceService.BuildRetainedSubjectId(
            $"{entry.JournalEntryId:D}:{line.EntryId:D}:{(line.Debit > 0m ? "debit" : "credit")}", historical)).ToArray();
        JournalEvidenceReference Reference(string id, string? subject, string? kind = "ledger-amount") =>
            new(id, "vault:test", "document", "bank", Posted, "test", subject, SubjectType: kind);
        JournalEvidenceReference[] references =
        [
            Reference("missing", null),
            Reference("shared-id", subjects[0]),
            Reference("wrong-period", subjects[1].Replace(record.PeriodId.ToString("D"), scope.PeriodId.ToString("D"), StringComparison.Ordinal)),
            Reference("shared-id", subjects[1]),
            Reference("wrong-kind", subjects[0], "Ledger-Amount"),
            Reference("unselected", subjects[2]),
            Reference("wrong-side", subjects[2].Replace("credit", "debit", StringComparison.Ordinal)),
            Reference("duplicate", subjects[0]),
            Reference("duplicate", subjects[0]),
            Reference("foreign", "foreign")
        ];
        record = record with
        {
            Entry = new JournalEntry(entry.JournalEntryId, entry.Timestamp, entry.Description, entry.Lines,
                new JournalEntryMetadata(EvidenceReferences: references))
        };
        var requested = entry.Lines.Take(2).Select(line => line.EntryId).Reverse().ToArray();

        var index = ReportLedgerAmountProvenanceService.IndexContributingJournals([record], requested, scope, default);

        index.Keys.Should().BeEquivalentTo(requested);
        foreach (var entryId in requested)
        {
            var posting = index[entryId].Posting;
            var siblings = subjects.Where(subject => subject != posting.RetainedSubjectId).ToHashSet(StringComparer.Ordinal);
            var expected = references.Where(reference => reference.SubjectType != "ledger-amount"
                || reference.SubjectId is null || !siblings.Contains(reference.SubjectId));
            posting.References().Should().Equal(expected);
            posting.References().Should().ContainSingle(item => item.EvidenceId == "shared-id");
        }
    }

    [Fact]
    public void Index_WithNoRequestedLines_IsEmpty()
        => ReportLedgerAmountProvenanceService.IndexContributingJournals([Record(0, (Guid.NewGuid(), Cash, 1m, 0m),
            (Guid.NewGuid(), Revenue, 0m, 1m))], [], Scope, default).Should().BeEmpty();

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
