using Meridian.FinancialOperations.Reconciliation.Connectors;

namespace Meridian.FinancialOperations.Reconciliation;

internal sealed record FinancialSourceRow(string SegmentId, int Number, string EconomicId, string RevisionId,
    StatementCanonicalRecord Record, string? PriorRevision = null, string? Reverses = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string[]? ReconciledImports { get; init; }
}

internal sealed record FinancialExcludedRow(string SegmentId, int Number, string Reason, string? MatchedId);

internal sealed record FinancialPopulation(FinancialSourceRow[] Rows, FinancialExcludedRow[] Exclusions)
{
    public string Identity() => FinancialImportJournal.Hash(Rows.Select(r => new
    {
        r.EconomicId,
        r.RevisionId,
        r.Record.Description,
        r.Record.ProviderActivityCode,
        r.Record.ReceiptAllocations,
        r.Record.ObligationKey,
        r.Record.ProjectedCashFlowId
    }));
}

internal sealed record FinancialPriorActivity(string Id, string Revision, StatementCanonicalRecord Record,
    bool SamePeriod, bool MustCarry, string? ImportId = null, string[]? ReconciledImports = null);

/// <summary>
/// Selects one canonical period population. A repeated provider id only collapses with equal
/// economics. A weak match only opens a decision. Independent source rows are never deleted.
/// </summary>
internal static class FinancialTransactionResolver
{
    public static FinancialPopulation Select(FinancialImportBatch batch, StagedFinancialSegment[] segments,
        FinancialPriorActivity[] prior, List<FinancialImportFinding> findings, CancellationToken ct)
    {
        var subject = batch.Subject;
        var account = subject.Scope.FundAccountId!.Value;
        var institution = subject.Institution.ToUpperInvariant();
        var current = new Dictionary<string, FinancialSourceRow>(StringComparer.Ordinal);
        var known = prior.GroupBy(p => p.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.LastOrDefault(p => !p.SamePeriod) ?? g.Last(), StringComparer.Ordinal);
        var files = prior.Where(p => p.SamePeriod && p.ImportId is not null).ToLookup(p => p.Id, StringComparer.Ordinal);
        var decisions = batch.Reviews.ToDictionary(r => r.CandidateId, StringComparer.Ordinal);
        var exclusions = new List<FinancialExcludedRow>();
        var serial = new Dictionary<string, int>(StringComparer.Ordinal);
        var economics = new Dictionary<string, FinancialSourceRow>(StringComparer.Ordinal);

        foreach (var (segment, evidence) in segments)
        {
            for (var index = 0; index < evidence.Parse.Records.Count; index++)
            {
                ct.ThrowIfCancellationRequested();
                var row = evidence.Parse.Records[index];
                var number = evidence.SourceRows[index];
                var revision = FinancialEventIdentity.Revision(row);
                if (!StatementTransactionLineage.IsActivity(row.Kind))
                {
                    Snapshot(segment, number, revision, row);
                    continue;
                }

                var providerId = FinancialEventIdentity.ProviderKey(subject.TenantId, subject.CompanyId,
                    account, institution, row);
                var economicKey = FinancialEventIdentity.EconomicKey(row);
                var identity = providerId ?? FinancialImportJournal.Hash(new
                {
                    subject.AccountKey,
                    institution,
                    ExternalAccount = subject.ExternalAccountId.ToUpperInvariant(),
                    revision = economicKey,
                    Occurrence = serial.GetValueOrDefault(economicKey)
                });
                var candidate = new FinancialSourceRow(segment.Id, number, identity, revision, row);

                if (current.TryGetValue(identity, out var first))
                {
                    if (first.RevisionId == revision)
                    {
                        exclusions.Add(new(segment.Id, number, "Repeat", first.EconomicId));
                        continue;
                    }
                    var resolution = Review("Conflict", candidate, first.EconomicId, first.RevisionId, first.Record,
                        "The same provider ID carries different values in this batch.", "KeepFirst", "UseIncoming");
                    if (resolution != "UseIncoming")
                    {
                        exclusions.Add(new(segment.Id, number, "Conflict", first.EconomicId));
                        continue;
                    }
                    exclusions.Add(new(first.SegmentId, first.Number, "Replaced", identity));
                    current.Remove(identity);
                    var replacedKey = FinancialEventIdentity.EconomicKey(first.Record);
                    if (economics.GetValueOrDefault(replacedKey)?.EconomicId == identity)
                        economics.Remove(replacedKey);
                    candidate = candidate with { PriorRevision = first.RevisionId };
                }

                if (known.TryGetValue(identity, out var previous))
                {
                    if (!previous.SamePeriod)
                    {
                        findings.Add(new("OutsidePeriod", "Another period already contains this activity. Resolve the original booking before moving it.",
                            SegmentId: segment.Id, SourceRow: number, Incoming: row, Prior: previous.Record));
                        exclusions.Add(new(segment.Id, number, "AnotherPeriod", identity));
                        continue;
                    }
                    if (previous.ImportId is null && previous.Revision != revision)
                    {
                        Review("Correction", candidate, previous.Id, previous.Revision, previous.Record,
                            "This provider ID changes retained economics. Review the amendment before preparing a correction.", "UseIncoming");
                        candidate = candidate with { PriorRevision = previous.Revision };
                    }

                    // Bind the supersession to the exact immutable imports seen at assessment.
                    // An accepted batch is appended after the single files in PriorAsync.
                    var reviewed = previous.ReconciledImports?.ToHashSet(StringComparer.Ordinal) ?? [];
                    foreach (var file in files[identity].DistinctBy(f => (f.ImportId, f.Revision))
                                 .OrderBy(f => f.ImportId, StringComparer.Ordinal))
                    {
                        if (file.Revision != revision && previous.ReconciledImports?.Contains(file.ImportId!, StringComparer.Ordinal) != true)
                        {
                            Review("Correction", candidate, file.ImportId!, file.Revision, file.Record,
                                "This selection changes a retained standalone import. Review the exact amendment.", "UseIncoming");
                            candidate = candidate with { PriorRevision = file.Revision };
                        }
                        reviewed.Add(file.ImportId!);
                    }
                    if (reviewed.Count != 0)
                        candidate = candidate with { ReconciledImports = reviewed.Order(StringComparer.Ordinal).ToArray() };
                }

                if (economics.TryGetValue(economicKey, out var similar) && similar.EconomicId != identity)
                {
                    var resolution = Review("PossibleDuplicate", candidate, similar.EconomicId, similar.RevisionId,
                        similar.Record, "The amount, date and economic fields match another row. Confirm whether both occurred.",
                        "KeepBoth", "Duplicate");
                    if (resolution == "Duplicate")
                    {
                        exclusions.Add(new(segment.Id, number, "ReviewedDuplicate", similar.EconomicId));
                        continue;
                    }
                }

                if (providerId is null)
                    serial[economicKey] = checked(serial.GetValueOrDefault(economicKey) + 1);
                current.Add(identity, candidate);
                economics.TryAdd(economicKey, candidate);
            }
        }

        // Reversal links are resolved after the full sort, allowing the original to be
        // delivered in a later segment. Related orders without a reversal code are untouched.
        var reversed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var earlier in known.Values.Where(p => !p.SamePeriod && IsReversalRow(p.Record)))
        {
            var original = OriginalKey(earlier.Record);
            if (original is null)
                continue;
            reversed.Add(original);
            if (current.TryGetValue(original, out var changed) && !Offsets(changed.Record, earlier.Record))
                findings.Add(new("Reversal", "The amendment no longer matches a reversal in another period.",
                    SegmentId: changed.SegmentId, SourceRow: changed.Number, Incoming: changed.Record, Prior: earlier.Record));
        }
        foreach (var candidate in current.Values.ToArray())
        {
            var row = candidate.Record;
            if (!IsReversalRow(row))
                continue;
            var original = OriginalKey(row);
            var priorRow = original is null ? null : current.GetValueOrDefault(original)?.Record ?? known.GetValueOrDefault(original)?.Record;
            if (original is null || priorRow is null || original == candidate.EconomicId
                || !Offsets(priorRow, row) || !reversed.Add(original))
                findings.Add(new("Reversal", "Check the original transaction ID, amount, currency and quantity for this reversal.",
                    SegmentId: candidate.SegmentId, SourceRow: candidate.Number, Incoming: row, Prior: priorRow));
            else
                current[candidate.EconomicId] = candidate with { Reverses = original };
        }

        string? OriginalKey(StatementCanonicalRecord row) => FinancialEventIdentity.ProviderKey(
            subject.TenantId, subject.CompanyId, account, institution, row with { ExternalTransactionId = row.RelatedTransactionId });

        foreach (var previous in prior.Where(p => p.MustCarry && !current.ContainsKey(p.Id)))
            findings.Add(new("MissingPrior", "The replacement omits previously accepted activity. Include the original and any reversal.",
                Prior: previous.Record));

        return new(current.Values.OrderBy(r => r.Record.TradeDate).ThenBy(r => r.EconomicId, StringComparer.Ordinal).ToArray(),
            exclusions.ToArray());

        void Snapshot(FinancialImportSegment segment, int number, string revision, StatementCanonicalRecord row)
        {
            if (row.TradeDate != subject.End)
            {
                exclusions.Add(new(segment.Id, number, "InterimSnapshot", null));
                return;
            }
            var key = FinancialImportJournal.Hash(new
            {
                row.Kind,
                Symbol = (row.Symbol ?? string.Empty).Trim().ToUpperInvariant(),
                Currency = row.Currency!.Trim().ToUpperInvariant(),
                row.SecurityId
            });
            if (current.TryGetValue(key, out var existing))
            {
                if (existing.RevisionId != revision)
                    findings.Add(new("SnapshotConflict", "Conflicting closing observations. Replace the incorrect segment.",
                        SegmentId: segment.Id, SourceRow: number, Incoming: row, Prior: existing.Record));
                exclusions.Add(new(segment.Id, number, "RepeatedSnapshot", key));
                return;
            }
            current.Add(key, new(segment.Id, number, key, revision, row));
        }

        string? Review(string code, FinancialSourceRow candidate, string priorId, string priorRevision,
            StatementCanonicalRecord priorRow, string message, params string[] choices)
        {
            var key = FinancialImportJournal.Hash(new
            {
                code,
                candidate.SegmentId,
                candidate.Number,
                candidate.EconomicId,
                candidate.RevisionId,
                priorId,
                priorRevision
            });
            if (decisions.TryGetValue(key, out var answer) && choices.Contains(answer.Decision, StringComparer.Ordinal))
                return answer.Decision;
            findings.Add(new(code, message, key, candidate.SegmentId, candidate.Number, candidate.Record, priorRow));
            return null;
        }
    }

    private static bool IsReversalRow(StatementCanonicalRecord row) => StatementTransactionLineage.IsActivity(row.Kind)
        && (IsReversal(row.ActivityType) || IsReversal(row.ActivitySubtype) || IsReversal(row.ProviderActivityCode));

    private static bool Offsets(StatementCanonicalRecord original, StatementCanonicalRecord reversal) =>
        string.Equals(original.Currency, reversal.Currency, StringComparison.OrdinalIgnoreCase)
        && string.Equals(original.Symbol, reversal.Symbol, StringComparison.OrdinalIgnoreCase)
        && original.SecurityId == reversal.SecurityId && original.TradeDate <= reversal.TradeDate
        && original.CashAmount == -reversal.CashAmount && original.Quantity == -reversal.Quantity;

    private static bool IsReversal(string? code) =>
        code?.Trim().ToLowerInvariant() is "reversal" or "reversed" or "cancel" or "cancellation";
}
