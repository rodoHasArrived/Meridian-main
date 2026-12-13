using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.PrivateCapital;
using Meridian.Ledger;
using Xunit;

namespace Meridian.Tests.FinancialOperations.PrivateCapital;

/// <summary>
/// Holds <see cref="PrivateCapitalReportPackEventIndex"/> to the pairwise rule it replaced. The
/// oracle below is the previous per-event, per-line test, kept verbatim.
/// </summary>
public sealed class PrivateCapitalReportPackEventIndexTests
{
    private static readonly string[] Words =
    [
        "fund-event:a", "fund-event:A:1", "fe", "FE-1", "call 1", "dist/2", "ı-call", "ſ-dist", "été", "x%y", "fund-event:a:1", "k"
    ];

    [Fact]
    public void Fold_GivesEveryOrdinalIgnoreCaseEqualPairTheSameValue()
    {
        // Non-ASCII characters all fold to zero, so only an ASCII character can disagree with
        // another character it is equal to.
        for (var ascii = 0; ascii < 0x80; ascii++)
        {
            var asciiText = ((char)ascii).ToString();
            for (var other = 0; other <= char.MaxValue; other++)
            {
                if (string.Equals(asciiText, ((char)other).ToString(), StringComparison.OrdinalIgnoreCase))
                {
                    PrivateCapitalReportPackEventIndex.Fold((char)other)
                        .Should().Be(PrivateCapitalReportPackEventIndex.Fold((char)ascii), $"U+{other:X4} equals U+{ascii:X4} ignoring case");
                }
            }
        }
    }

    [Fact]
    public void Match_FindsTheSameEventsAndLinesAsThePairwiseRule()
    {
        var linked = 0;
        for (var seed = 0; seed < 1_500; seed++)
        {
            var (events, records) = CreatePopulation(seed);
            var index = PrivateCapitalReportPackEventIndex.Create(events);
            foreach (var record in records)
            {
                var match = index.Match(record);
                for (var eventIndex = 0; eventIndex < events.Count; eventIndex++)
                {
                    var fundEvent = events[eventIndex];
                    var expectedLines = (record.LineProvenance ?? [])
                        .Where(line => Oracle.MatchesPostedFundEventLine(line, fundEvent))
                        .ToArray();
                    var expected = Oracle.MatchesPostedFundEventReport(record, fundEvent);

                    match.Cites(eventIndex).Should().Be(expected, $"seed {seed}, report {record.ReportId}, event {eventIndex}");
                    match.LinesFor(eventIndex).Should().Equal(expectedLines, (left, right) => ReferenceEquals(left, right), $"seed {seed}");
                    match.EventIndices.Contains(eventIndex).Should().Be(expected);
                    linked += expected ? 1 : 0;
                }
            }
        }

        linked.Should().BeGreaterThan(1_000, "the populations must exercise linked as well as unlinked pairs");
    }

    [Fact]
    public void Match_LinksUpperCaseGuidsEscapedIdsAndScopedDeclarations()
    {
        var ledgerEntryId = Guid.Parse("6f9619ff-8b86-d011-b42d-00cf4fc964ff");
        var journalEntryId = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");
        PrivateCapitalFundEventLedgerEvent[] events =
        [
            CreateEvent("fund-event:alpha:call 1", "capital-account:1", [ledgerEntryId], [journalEntryId]),
            CreateEvent("fund-event:alpha:call 2", "capital-account:2", [], []) with { DeclarationFundEventId = "declaration:7" },
            CreateEvent("fund-event:alpha:call 3", "capital-account:3", [], [])
        ];
        var lines = new[]
        {
            new ReportPackLineProvenanceDto("a", "ledger", "source", "evidence", LedgerEntryId: ledgerEntryId.ToString("N").ToUpperInvariant()),
            new ReportPackLineProvenanceDto("b", "ledger", "journal:" + journalEntryId.ToString("D").ToUpperInvariant(), "evidence"),
            new ReportPackLineProvenanceDto("c", "ledger", "source", "/evidence/" + Uri.EscapeDataString("fund-event:alpha:call 3"))
        };
        var publication = new ReportPackPublicationManifestDto(
            "manifest", "/evidence/manifest.json", "hash", "controller", DateTimeOffset.UnixEpoch,
            [new ReportPackEvidenceLinkDto("declaration:7", "Declaration", null, "Ledger")]);

        var index = PrivateCapitalReportPackEventIndex.Create(events);
        var fundLevel = index.Match(CreateRecord(lines, publication, fundAccountId: ""));
        var otherAccount = index.Match(CreateRecord(lines, publication, fundAccountId: "capital-account:9"));

        fundLevel.LinesFor(0).Select(line => line.LineKey).Should().Equal("a", "b");
        fundLevel.LinesFor(2).Select(line => line.LineKey).Should().Equal("c");
        fundLevel.Cites(1).Should().BeTrue("a fund-level pack may cite the distribution declaration");
        fundLevel.LinesFor(1).Should().BeEmpty();
        otherAccount.Cites(1).Should().BeFalse("a pack scoped to another capital account does not cite the declaration");
        otherAccount.Cites(0).Should().BeTrue();
    }

    private static (IReadOnlyList<PrivateCapitalFundEventLedgerEvent> Events, IReadOnlyList<ReportPackWorkflowRecordDto> Records) CreatePopulation(int seed)
    {
        var random = new Random(seed);
        Guid NextGuid()
        {
            Span<byte> bytes = stackalloc byte[16];
            random.NextBytes(bytes);
            return new Guid(bytes);
        }

        string Pick(string[] values) => values[random.Next(values.Length)];
        string VaryCase(string value) => random.Next(3) switch
        {
            0 => value.ToUpperInvariant(),
            1 => value.ToLowerInvariant(),
            _ => value
        };

        var eventCount = random.Next(1, 25);
        var guids = Enumerable.Range(0, eventCount * 3 + 3).Select(_ => NextGuid()).ToArray();
        string GuidText(Guid id) => random.Next(6) switch
        {
            0 => id.ToString("D"),
            1 => id.ToString("N").ToUpperInvariant(),
            2 => id.ToString("B"),
            3 => "ledger-entry:" + id.ToString("D").ToUpperInvariant(),
            4 => "x" + id.ToString("N") + "y",
            _ => Uri.EscapeDataString("journal:" + id.ToString("D"))
        };

        var events = new List<PrivateCapitalFundEventLedgerEvent>(eventCount);
        var ids = new List<string>(eventCount);
        for (var i = 0; i < eventCount; i++)
        {
            var id = random.Next(4) switch
            {
                0 => Pick(Words),
                1 => Pick(Words) + ":" + random.Next(12),
                2 => "journal-entry:" + guids[random.Next(guids.Length)].ToString("D"),
                _ => Pick(Words) + " " + Pick(Words)
            };
            ids.Add(id);
            var ledgerEntryIds = Enumerable.Range(0, random.Next(0, 3)).Select(_ => guids[random.Next(guids.Length)]).ToArray();
            var journalEntryIds = Enumerable.Range(0, random.Next(0, 2)).Select(_ => guids[random.Next(guids.Length)]).ToArray();
            var capitalAccountId = random.Next(3) == 0 ? null : "capital-account:" + random.Next(3);
            events.Add(CreateEvent(id, capitalAccountId, ledgerEntryIds, journalEntryIds) with
            {
                DeclarationFundEventId = random.Next(3) == 0 ? (random.Next(5) == 0 ? string.Empty : Pick(Words)) : null
            });
        }

        string Pointer() => random.Next(9) switch
        {
            0 => VaryCase(ids[random.Next(ids.Count)]),
            1 => "/evidence/" + Uri.EscapeDataString(ids[random.Next(ids.Count)]),
            2 => GuidText(guids[random.Next(guids.Length)]),
            3 => Uri.EscapeDataString(Uri.EscapeDataString(ids[random.Next(ids.Count)])),
            4 => "  " + Pick(Words) + "  ",
            5 => "%ZZ" + Pick(Words),
            6 => string.Empty,
            7 => "approval-" + random.Next(4),
            _ => "unrelated-" + random.Next(100)
        };

        ReportPackEvidenceLinkDto Link() => new(Pointer(), Pointer(), random.Next(2) == 0 ? null : Pointer(), Pointer());

        var records = new List<ReportPackWorkflowRecordDto>();
        var recordCount = random.Next(1, 6);
        for (var k = 0; k < recordCount; k++)
        {
            var lines = Enumerable.Range(0, random.Next(0, 12))
                .Select(j => new ReportPackLineProvenanceDto(
                    "line-" + j,
                    "ledger",
                    Pointer(),
                    Pointer(),
                    LedgerEntryId: random.Next(3) == 0 ? null : Pointer(),
                    ApprovalId: random.Next(2) == 0 ? null : Pointer()))
                .ToArray();
            var restatement = random.Next(4) == 0
                ? new ReportPackRestatementMetadataDto("restated", "approver", NextGuid(), [], random.Next(2) == 0 ? null : [Link()])
                : null;
            var publication = random.Next(2) == 0
                ? new ReportPackPublicationManifestDto(Pointer(), Pointer(), "hash", "controller", DateTimeOffset.UnixEpoch,
                    Enumerable.Range(0, random.Next(0, 3)).Select(_ => Link()).ToArray())
                : null;
            var rejection = random.Next(5) == 0
                ? new ReportPackRejectionMetadataDto("rejected", "reviewer", "reviewer", DateTimeOffset.UnixEpoch, [Link()])
                : null;
            var fundAccountId = random.Next(3) switch
            {
                0 => string.Empty,
                1 => " capital-account:" + random.Next(3) + " ",
                _ => "capital-account:9"
            };
            records.Add(CreateRecord(random.Next(5) == 0 ? null : lines, publication, fundAccountId) with
            {
                Restatement = restatement,
                Rejection = rejection
            });
        }

        return (events, records);
    }

    private static PrivateCapitalFundEventLedgerEvent CreateEvent(
        string fundEventId,
        string? capitalAccountId,
        IReadOnlyList<Guid> ledgerEntryIds,
        IReadOnlyList<Guid> journalEntryIds)
        => new(
            fundEventId,
            "CapitalCall",
            new DateOnly(2026, 6, 30),
            capitalAccountId,
            null,
            null,
            null,
            null,
            DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch,
            PrivateCapitalFundEventApprovalState.Posted,
            null,
            null,
            journalEntryIds,
            ledgerEntryIds,
            [],
            [],
            [],
            [],
            []);

    private static ReportPackWorkflowRecordDto CreateRecord(
        IReadOnlyList<ReportPackLineProvenanceDto>? lines,
        ReportPackPublicationManifestDto? publication,
        string fundAccountId)
        => new(
            Guid.NewGuid(),
            "fund-alpha",
            fundAccountId,
            "2026-Q2",
            new VersionedReportTemplateIdDto("capital-account-statement", 1),
            ReportPackWorkflowStateDto.Published,
            1,
            DateTimeOffset.UnixEpoch,
            "controller",
            DateTimeOffset.UnixEpoch,
            [],
            null,
            lines,
            publication);

    /// <summary>The pairwise rule as it stood before the index.</summary>
    private static class Oracle
    {
        public static bool MatchesPostedFundEventReport(
            ReportPackWorkflowRecordDto record,
            PrivateCapitalFundEventLedgerEvent fundEvent)
        {
            if ((record.LineProvenance ?? []).Any(line => MatchesPostedFundEventLine(line, fundEvent)))
            {
                return true;
            }

            var evidencePointers = EnumerateReportPackEvidencePointers(record);
            var declarationId = fundEvent.DeclarationFundEventId;
            var canUseDeclarationEvidence = declarationId is not null &&
                (string.IsNullOrWhiteSpace(record.FundAccountId) ||
                 string.Equals(record.FundAccountId.Trim(), fundEvent.CapitalAccountId, StringComparison.OrdinalIgnoreCase));
            return evidencePointers.Any(pointer => MatchesPostedFundEventPointer(pointer, fundEvent) ||
                (canUseDeclarationEvidence && MatchesFundEventIdPointer(pointer, declarationId!)));
        }

        public static bool MatchesPostedFundEventLine(
            ReportPackLineProvenanceDto line,
            PrivateCapitalFundEventLedgerEvent fundEvent)
        {
            if (MatchesPostedFundEventPointer(line.SourceId, fundEvent))
            {
                return true;
            }

            if (MatchesPostedFundEventPointer(line.EvidenceId, fundEvent) ||
                MatchesPostedFundEventPointer(line.ApprovalId, fundEvent))
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(line.LedgerEntryId) &&
                MatchesAnyGuid(line.LedgerEntryId, fundEvent.LedgerEntryIds))
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(line.SourceId) &&
                (MatchesAnyGuid(line.SourceId, fundEvent.LedgerEntryIds) ||
                 MatchesAnyGuid(line.SourceId, fundEvent.JournalEntryIds)))
            {
                return true;
            }

            return false;
        }

        private static IEnumerable<string> EnumerateReportPackEvidencePointers(ReportPackWorkflowRecordDto record)
        {
            foreach (var pointer in EnumerateReportPackEvidenceLinks(record.Publication?.EvidenceLinks))
            {
                yield return pointer;
            }

            foreach (var pointer in EnumerateReportPackEvidenceLinks(record.Restatement?.EvidenceLinks))
            {
                yield return pointer;
            }

            foreach (var pointer in EnumerateReportPackEvidenceLinks(record.Rejection?.EvidenceLinks))
            {
                yield return pointer;
            }

            if (!string.IsNullOrWhiteSpace(record.Publication?.ManifestId))
            {
                yield return record.Publication.ManifestId;
            }

            if (!string.IsNullOrWhiteSpace(record.Publication?.RetainedManifestPath))
            {
                yield return record.Publication.RetainedManifestPath;
            }
        }

        private static IEnumerable<string> EnumerateReportPackEvidenceLinks(
            IReadOnlyList<ReportPackEvidenceLinkDto>? evidenceLinks)
        {
            foreach (var link in evidenceLinks ?? [])
            {
                if (!string.IsNullOrWhiteSpace(link.EvidenceId))
                {
                    yield return link.EvidenceId;
                }

                if (!string.IsNullOrWhiteSpace(link.Label))
                {
                    yield return link.Label;
                }

                if (!string.IsNullOrWhiteSpace(link.Route))
                {
                    yield return link.Route;
                }

                if (!string.IsNullOrWhiteSpace(link.Source))
                {
                    yield return link.Source;
                }
            }
        }

        private static bool MatchesPostedFundEventPointer(
            string? value,
            PrivateCapitalFundEventLedgerEvent fundEvent)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            var pointer = value.Trim();
            if (MatchesFundEventIdPointer(pointer, fundEvent.FundEventId) ||
                MatchesAnyGuid(pointer, fundEvent.LedgerEntryIds) ||
                MatchesAnyGuid(pointer, fundEvent.JournalEntryIds))
            {
                return true;
            }

            try
            {
                var unescaped = Uri.UnescapeDataString(pointer);
                return !string.Equals(unescaped, pointer, StringComparison.Ordinal) &&
                    (MatchesFundEventIdPointer(unescaped, fundEvent.FundEventId) ||
                     MatchesAnyGuid(unescaped, fundEvent.LedgerEntryIds) ||
                     MatchesAnyGuid(unescaped, fundEvent.JournalEntryIds));
            }
            catch (UriFormatException)
            {
                return false;
            }
        }

        private static bool MatchesFundEventIdPointer(string pointer, string fundEventId) =>
            pointer.Contains(fundEventId, StringComparison.OrdinalIgnoreCase) ||
            pointer.Contains(Uri.EscapeDataString(fundEventId), StringComparison.OrdinalIgnoreCase);

        private static bool MatchesAnyGuid(string value, IReadOnlyList<Guid> ids)
        {
            if (ids.Count == 0 || string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            return ids.Any(id => value.Contains(id.ToString("D"), StringComparison.OrdinalIgnoreCase) ||
                value.Contains(id.ToString("N"), StringComparison.OrdinalIgnoreCase));
        }
    }
}
