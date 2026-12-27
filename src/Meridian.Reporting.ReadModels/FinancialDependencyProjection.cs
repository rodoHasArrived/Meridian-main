using System.Collections.Immutable;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.Integrity;
using Meridian.Ledger;
using Meridian.Reporting;
using Meridian.Storage.Ledger;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Reconstructs a directed graph from the report's retained membership. A security or a rule
/// points to its postings. A posting never fans out to all other uses of the security or rule.
/// </summary>
public static class FinancialDependencyProjection
{
    public static FinancialDependencyKey? Key(ReportingOutputManifest manifest)
    {
        var scope = manifest.OperationalScope;
        var snapshot = manifest.CertifiedSnapshot;
        var population = manifest.AuthoritativeSource?.LedgerPopulation;
        if (scope is not { CompanyId: { } company, FundId: { } fund }
            || snapshot is null || population is null
            || !Sha256Digest.IsCanonical(snapshot.SnapshotHash)
            || !Sha256Digest.IsCanonical(population.ContentHashSha256)
            || !Sha256Digest.FixedEquals(population.ContentHashSha256, Sha256Digest.ComputeUtf8(population.PayloadJson)))
            return null;
        return new(scope.TenantId, scope.OrganizationId, company, fund, scope.BookId,
            manifest.RunId, snapshot.SnapshotHash, population.ContentHashSha256, FinancialDependencyMembership.Version);
    }

    public static FinancialDependencyMembership Build(ReportingOutputManifest manifest, CancellationToken ct = default)
    {
        var key = Key(manifest) ?? throw new InvalidDataException("No verifiable retained population.");
        var retained = ReportingLedgerPopulationSnapshot.ReadCertified(manifest);
        var source = manifest.AuthoritativeSource!;
        if (!ReportAmountBindingBuilder.TryReplayRetained(retained, out var pack))
            throw new InvalidDataException("The retained amount memberships no longer reproduce.");
        var links = new HashSet<FinancialDependencyLinkDto>();
        var gaps = new HashSet<string>(StringComparer.Ordinal);
        var report = new FinancialReferenceDto("Report", manifest.RunId);
        var checkpoint = new FinancialReferenceDto("Checkpoint", source.CheckpointId);
        var reconciliation = new FinancialReferenceDto("Reconciliation", manifest.CertifiedSnapshot!.ReconciliationCheckpointId);
        Link(checkpoint, report, "Certified input");
        Link(checkpoint, reconciliation, "Reconciled population");
        Link(reconciliation, report, "Reconciliation checkpoint");
        Link(new("Period", source.AccountingPeriodId), report, "Reporting period");
        foreach (var journal in retained.Journals)
        {
            ct.ThrowIfCancellationRequested();
            if (journal.Entry.Lines.Any(line => LedgerDimensionScope.Matches(line.Dimensions, retained.Request.LineDimensions)))
                AddJournal(journal);
        }
        var statementRows = ReportAmountBindingBuilder.DescribeStatementRows(retained, pack);
        foreach (var amount in retained.ReportAmounts)
        {
            ct.ThrowIfCancellationRequested();
            var node = new FinancialReferenceDto("Amount", amount.AmountId);
            foreach (var line in amount.LedgerEntryIds)
                Link(Ref("Line", line), node, "Retained amount support");
            Link(node, report, amount.Label);
            if (!statementRows.TryGetValue(amount.AmountId, out var row))
                continue;
            if (row.ComparisonPeriodId is { } prior)
                Link(new("Period", prior), node, "Comparative support");
            else if (row.Statement == "Balance Sheet" && row.RowKey is "assets" or "liabilities")
            {
                var nav = new FinancialReferenceDto("BookNAV", manifest.RunId);
                Link(node, nav, row.RowKey);
                Link(nav, report, "Net assets");
            }
            else if (row.CapitalInvestorId is { } investor)
            {
                var allocation = new FinancialReferenceDto("Allocation", row.RowKey);
                Link(node, allocation, row.Measure);
                Link(new("Investor", investor), allocation, "Investor account");
                Link(allocation, report, "Capital allocation");
            }
        }
        foreach (var capital in manifest.CertifiedPartnersCapital?.Accounts ?? [])
            if (capital.InvestorId is { } investor)
                Link(new("Investor", investor), report, "Certified partners’ capital");
        for (var i = 0; i < retained.TaxLotReliefProjections.Length; i++)
        {
            var disposal = retained.TaxLotReliefProjections[i];
            var sale = new FinancialReferenceDto("Disposal", $"{source.CheckpointId}/{i}");
            foreach (var lot in disposal.CanonicalOpenLots)
                AddLot(lot);
            var selected = disposal.Selections.Select(item => item.Lot.LotId).ToHashSet(StringComparer.Ordinal);
            foreach (var lot in disposal.Input.OpenLots)
            {
                var subject = new FinancialReferenceDto("Lot", lot.LotId);
                if (lot.SecurityId is { } security)
                    Link(Ref("Security", security), subject, "Open lot");
                Link(subject, sale, selected.Contains(lot.LotId) ? "Relieved lot" : "Relief pool",
                    !selected.Contains(lot.LotId));
            }
            Link(sale, report, FormattableString.Invariant($"Disposal {disposal.Input.SaleDate:yyyy-MM-dd} · {disposal.Input.ReliefMethod}"));
        }
        foreach (var change in retained.CorporateActionLotReports)
        {
            var action = Ref("CorporateAction", change.CorporateActionId);
            AddLot(change.PredecessorBefore);
            Link(new("Lot", change.PredecessorBefore.LotId), action, "Predecessor");
            Link(action, Ref("Journal", change.JournalEntryId), "Corporate action posting");
            foreach (var successor in change.Successors)
            {
                AddLot(successor);
                Link(action, new("Lot", successor.LotId), "Successor");
            }
        }

        return new(key, [.. links.OrderBy(item => item.From.Kind, StringComparer.Ordinal)
            .ThenBy(item => item.From.Id, StringComparer.Ordinal).ThenBy(item => item.To.Kind, StringComparer.Ordinal)
            .ThenBy(item => item.To.Id, StringComparer.Ordinal).ThenBy(item => item.Relationship, StringComparer.Ordinal)],
            [.. gaps.Order(StringComparer.Ordinal)]);

        void AddJournal(LedgerJournalEntryRecord journal)
        {
            var entry = journal.Entry;
            var posting = Ref("Journal", entry.JournalEntryId);
            var metadata = entry.Metadata;
            Link(posting, checkpoint, "Retained posting");
            Link(posting, Ref("Period", journal.PeriodId), "Accounting period");
            if (journal.SourceJournalEntryId is { } prior)
                Link(Ref("Journal", prior), posting, "Adjustment or reversal");
            if (metadata.Tags?.TryGetValue(LedgerJournalReversal.ReversalOfTag, out var reversed) == true
                && Guid.TryParse(reversed, out var original))
                Link(Ref("Journal", original), posting, "Reversal");
            if (journal.SourceEventId is { } eventId)
                Link(Ref("EconomicEvent", eventId), posting, "Source event");
            if (metadata.FundEventId is { } fundEvent)
                Link(new("EconomicEvent", fundEvent), posting, "Fund event");
            if (journal.RuleId is { } rule)
                Link(new("PostingRule", $"{rule}@{journal.RuleVersion}"), posting, "Posting rule");
            if (metadata.SecurityId is { } security)
                Link(Ref("Security", security), posting, "Journal security");
            if (metadata.InvestorId is { } investor)
                Link(new("Investor", investor), posting, "Journal investor");
            var classification = new FinancialReferenceDto("Classification", posting.Id);
            foreach (var evidence in metadata.EvidenceReferences)
            {
                Link(new("Evidence", evidence.EvidenceId), posting, "Journal evidence");
                if (evidence.SubjectId is not { Length: > 0 } id)
                    continue;
                if (evidence.SubjectType is "FinancialTransaction" or "FinancialRevision" or "StatementRun"
                    or "FinancialImportBatch" or "ClassificationRule" or "ClassificationDecision"
                    or "ClassificationEvidence" or "PrimaryAccount" or "JournalEntry" or "TaxLot")
                {
                    var uri = $"meridian://classification/{evidence.SubjectType}/{Uri.EscapeDataString(id)}";
                    if (evidence.EvidenceId != uri || evidence.Uri != uri)
                    {
                        gaps.Add("Some typed classification evidence lacks its canonical posting reference.");
                        continue;
                    }
                    var subject = new FinancialReferenceDto(evidence.SubjectType, id);
                    Link(subject, classification, "Classification evidence");
                    // A manual posting retains its economic transaction identity as a typed
                    // reference even when the native ledger SourceEventId is absent.
                    switch (subject.Kind)
                    {
                        case "FinancialTransaction":
                            var transaction = new FinancialReferenceDto("EconomicEvent", id);
                            Link(classification, transaction, "Classified economic transaction");
                            Link(transaction, posting, "Economic transaction posting");
                            break;
                        case "PrimaryAccount":
                            Link(new("Account", id), subject, "Statement account");
                            break;
                        case "JournalEntry":
                            Link(new("Journal", id), subject, "Related posting", true);
                            break;
                        case "TaxLot":
                            Link(new("LotRecord", id), subject, "Related lot", true);
                            Link(posting, new("LotRecord", id), "Referenced lot", true);
                            break;
                    }
                    if (journal.SourceEventId is { } economic)
                        Link(classification, Ref("EconomicEvent", economic), "Classified event");
                    else
                        Link(classification, posting, "Classified journal");
                }
                if (evidence.SubjectType is "ReconciliationCase" or "Valuation" or "Amortization")
                    Link(new(evidence.SubjectType, id), posting, "Retained evidence subject");
            }
            foreach (var line in entry.Lines)
            {
                if (!LedgerDimensionScope.Matches(line.Dimensions, retained.Request.LineDimensions))
                    continue;
                var leg = Ref("Line", line.EntryId);
                Link(posting, leg, "Journal line");
                var dimensions = line.Dimensions;
                if ((dimensions?.AccountId ?? line.Account.FinancialAccountId) is { } account)
                    Link(new("Account", account), leg, "Financial account");
                if ((dimensions?.InstrumentId ?? line.Account.SecurityId) is { } instrument)
                    Link(Ref("Security", instrument), leg, "Posting instrument");
                if (dimensions?.PositionId is { } position)
                    Link(Ref("Position", position), leg, "Book position");
                if (dimensions?.InvestorId is { } owner)
                    Link(new("Investor", owner), leg, "Posting investor");
                if (dimensions?.TaxLotId is not { } lot)
                    continue;
                var parcel = new FinancialReferenceDto("Lot", lot);
                Link(leg, parcel, "Posting lot");
                // Lot identity alone cannot prove the causal direction of an acquisition,
                // relief or carrying-value adjustment. Keep other touches visible as exposure.
                Link(parcel, posting, "Other lot activity", true);
                if (metadata.ActivityType is "DepreciationAmortization" or "Amortization")
                {
                    var amortization = new FinancialReferenceDto("Amortization", posting.Id);
                    Link(parcel, amortization, "Carrying value");
                    Link(amortization, posting, "Amortization journal");
                }
            }
        }

        void AddLot(OpenLotDto lot)
        {
            if (lot.LedgerBookId != retained.Scope.LedgerBookId)
                throw new InvalidDataException("A retained lot belongs to another ledger book.");
            var subject = new FinancialReferenceDto("Lot", lot.LotId);
            Link(Ref("LotRecord", lot.TaxLotRecordId), subject, FormattableString.Invariant($"Lot version {lot.Version}"));
            Link(Ref("Security", lot.SecurityId), subject, "Lot security");
            Link(Ref("Position", lot.BookPositionId), subject, "Lot position");
            foreach (var evidence in lot.Acquisition.Evidence)
                Link(new("Evidence", evidence.EvidenceId), subject, "Acquisition evidence");
        }

        void Link(FinancialReferenceDto from, FinancialReferenceDto to, string relationship, bool potential = false)
            => links.Add(new(from, to, relationship, potential));
    }

    /// <summary>Cycle-safe traversal. Potential branches stay potential until an exact path also reaches the same node.</summary>
    public static ImmutableArray<FinancialDependencyLinkDto> Trace(
        FinancialReferenceDto source, IEnumerable<FinancialDependencyLinkDto> links, CancellationToken ct = default)
    {
        var outgoing = links.ToLookup(edge => edge.From);
        var visited = new Dictionary<FinancialReferenceDto, bool> { [source] = false };
        var queue = new Queue<FinancialReferenceDto>([source]);
        while (queue.TryDequeue(out var node))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var link in outgoing[node])
            {
                var potential = visited[node] || link.Potential;
                if (visited.TryGetValue(link.To, out var existing) && (!existing || potential))
                    continue;
                visited[link.To] = potential;
                queue.Enqueue(link.To);
            }
        }
        return [.. visited.SelectMany(pair => outgoing[pair.Key]
            .Select(link => pair.Value ? link with { Potential = true } : link))];
    }

    private static FinancialReferenceDto Ref(string kind, Guid id) => new(kind, id.ToString("D"));
}
