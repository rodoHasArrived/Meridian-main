using System.Collections.Immutable;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Meridian.Reporting;
using Meridian.Storage.Ledger;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Proves a reviewed correction from the immutable preview, predecessor and approved replacement.
/// There is no live-ledger fallback. A later post cannot repair an already captured report.
/// </summary>
public sealed class ReportingFinancialCorrectionProofSource(IReportingRunStore runs, IReportingArtifactStore artifacts)
    : IFinancialCorrectionProofSource
{
    public async ValueTask<FinancialCorrectionProofDto> VerifyAsync(FinancialImpactRevisionDto review,
        GovernedReportingRun source, GovernedReportingRun publication, GovernedReportingRun replacement, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            var tenant = review.Scope.TenantId;
            if (source.RunId != review.SimulationRunId || publication.RunId != review.Publication.RunId ||
                publication.Scope != review.Scope || replacement.Scope != review.Scope ||
                source.Scope != (review.Scope with { PeriodId = source.Scope.PeriodId }) ||
                publication.Snapshot.SnapshotHash != review.Publication.SnapshotHash ||
                replacement.RestatementOfRunId != publication.RunId || replacement.SeriesId != publication.SeriesId ||
                !Sha256Digest.IsCanonical(review.SimulationId))
                throw Invalid();

            var artifact = await artifacts.ReadAsync(new(tenant, review.SimulationId), ct).ConfigureAwait(false);
            if (artifact.Identity.TenantId != tenant || artifact.Identity.ContentHashSha256 != review.SimulationId ||
                artifact.ByteSize != artifact.Content.LongLength ||
                !Sha256Digest.FixedEquals(review.SimulationId, Sha256Digest.Compute(artifact.Content)))
                throw Invalid();
            var retained = JsonSerializer.Deserialize(artifact.Content, ReportingIncomeComparisonJsonContext.Default.RetainedFinancialCorrection);
            if (retained?.Format != FinancialCorrectionSimulator.MethodVersion || retained.Manifest is null ||
                retained.Simulation is not { Proposal: { } proposal, Authority: { } authority, Result: { } result } preview ||
                preview.SimulationId != "" || !Sha256Digest.IsCanonical(preview.PopulationHash) ||
                preview.MethodVersion != retained.Format || preview.PreparedBy != review.PreparedBy ||
                proposal.JournalEntryId != review.JournalEntryId || proposal.RunId != source.RunId ||
                preview.SnapshotHash != source.Snapshot.SnapshotHash || preview.PeriodId != source.Scope.PeriodId ||
                !Bound(retained.Manifest, source) || retained.Manifest.ResolvedParameters?.PresentationCurrency != preview.Currency)
                throw Invalid();

            ReportingLedgerPopulationSnapshot? original = null, scenario = null;
            var replay = FinancialCorrectionSimulator.Reproduce(retained.Manifest, proposal, authority,
                (baseline, projected) => (original, scenario) = (baseline, projected), ct);
            var json = FinancialCorrectionJsonContext.Default.FinancialCorrectionProjectionDto;
            if (original is null || scenario is null || !replay.Issues.IsEmpty ||
                !replay.Effects.Any(e => e.Change != 0m) || replay.Effects.Any(e => e.Confidence != "Exact") ||
                !JsonSerializer.SerializeToUtf8Bytes(result, json).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(replay, json)))
                throw Invalid();

            var prior = Read(publication, preview.Currency);
            var next = Read(replacement, preview.Currency);
            var expected = scenario.Journals.Skip(original.Journals.Length).ToArray();
            var posted = MatchCorrections(original, prior.Population, next.Population, expected, preview.Currency);
            var ids = posted.Select(j => j.Entry.JournalEntryId).Order().ToImmutableArray();
            var effects = VerifyEffects(prior, next, original, scenario, ids, replay, ct);
            return new("certified-correction/v1", review.SimulationId, review.JournalEntryId,
                prior.Hash, next.Hash, ids, effects);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidDataException or InvalidOperationException
            or KeyNotFoundException or LedgerValidationException or OverflowException or UnauthorizedAccessException)
        {
            throw Invalid();
        }
    }

    private static ReportingGovernanceException Invalid() =>
        new("The certified replacement must retain the original journal and reproduce its approved posted correction and financial effects.");

    private static bool Bound(ReportingOutputManifest manifest, GovernedReportingRun run)
        => manifest.RunId == run.RunId && manifest.TemplateId == run.TemplateId && manifest.OperationalScope == run.Scope &&
            manifest.CertifiedSnapshot?.SnapshotHash == run.Snapshot.SnapshotHash &&
            manifest.CertifiedSnapshot?.SnapshotId == run.Snapshot.SnapshotId &&
            manifest.AuthoritativeSource?.CheckpointHash == run.Snapshot.SourceCheckpointHash;

    private sealed record Capture(ReportingLedgerPopulationSnapshot Population, LedgerFinancialStatements Statements, string Hash);

    private Capture Read(GovernedReportingRun run, string currency)
    {
        var manifest = runs.GetManifest(run.Scope.TenantId, run.RunId);
        if (manifest is null || !Bound(manifest, run) || manifest.ResolvedParameters?.PresentationCurrency != currency)
            throw Invalid();
        var population = ReportingLedgerPopulationSnapshot.ReadCertified(manifest);
        if (!ReportAmountBindingBuilder.TryReplayRetained(population, out var pack) ||
            pack.StatementControl is null || pack.Statements.PeriodIncome is null)
            throw Invalid();
        return new(population, pack.Statements, manifest.AuthoritativeSource!.LedgerPopulation!.ContentHashSha256);
    }

    private static LedgerJournalEntryRecord[] MatchCorrections(ReportingLedgerPopulationSnapshot original,
        ReportingLedgerPopulationSnapshot prior, ReportingLedgerPopulationSnapshot next,
        LedgerJournalEntryRecord[] expected, string currency)
    {
        var before = prior.Journals.ToDictionary(j => j.Entry.JournalEntryId);
        var after = next.Journals.ToDictionary(j => j.Entry.JournalEntryId);
        var parents = expected.Select(j => j.SourceJournalEntryId!.Value).ToHashSet();
        // A restatement is append-only. Do not let an unrelated omission or an earlier correction
        // of the same source disappear into the replacement's new checkpoint.
        if (before.Any(pair => !after.TryGetValue(pair.Key, out var row) || !SameRecord(pair.Value, row)) ||
            prior.Journals.Any(j => j.SourceJournalEntryId is { } source && parents.Contains(source) &&
                j.PostingKind == LedgerPostingKindDto.Adjustment))
            throw Invalid();
        foreach (var parent in parents)
        {
            var selected = original.Journals.Single(j => j.Entry.JournalEntryId == parent);
            if (!before.TryGetValue(parent, out var previous) || !SameRecord(selected, previous))
                throw Invalid();
        }

        var posted = next.Journals.Where(j => j.SourceJournalEntryId is { } id && parents.Contains(id)
            && !before.ContainsKey(j.Entry.JournalEntryId)).ToArray();
        var postedIds = posted.Select(j => j.Entry.JournalEntryId).ToHashSet();
        var boundary = prior.Journals.Max(j => j.GlobalSequence);
        if (posted.Length == 0 || posted.Length > expected.Length ||
            next.Journals.Any(j => j.GlobalSequence <= boundary && !before.ContainsKey(j.Entry.JournalEntryId) ||
                j.SourceJournalEntryId is { } id && postedIds.Contains(id) ||
                Guid.TryParse(j.Entry.Metadata.Tags?.GetValueOrDefault(LedgerJournalReversal.ReversalOfTag), out var reversed) &&
                (postedIds.Contains(reversed) || parents.Contains(reversed) && j.SourceJournalEntryId != reversed)))
            throw Invalid();

        foreach (var actual in posted)
        {
            if (actual.GlobalSequence <= boundary || actual.PostingKind != LedgerPostingKindDto.Adjustment ||
                actual.AdjustmentApproval is not { Status: LedgerAdjustmentApprovalStatusDto.Approved } approval ||
                string.IsNullOrWhiteSpace(approval.ApprovalId) || string.IsNullOrWhiteSpace(approval.ApprovedBy) ||
                approval.ApprovedAt == default || approval.ApprovedAt > actual.CreatedAt ||
                string.IsNullOrWhiteSpace(approval.ReasonCode) ||
                approval.GovernanceCaseId?.StartsWith("journal-correction:", StringComparison.OrdinalIgnoreCase) == true &&
                    !string.Equals(approval.GovernanceCaseId, $"journal-correction:{actual.SourceJournalEntryId:D}", StringComparison.OrdinalIgnoreCase) ||
                actual.Entry.Metadata.Tags?.TryGetValue(LedgerJournalReversal.ReversalOfTag, out var source) == true &&
                    (!Guid.TryParse(source, out var reversedId) || reversedId != actual.SourceJournalEntryId))
                throw Invalid();
        }

        foreach (var group in expected.GroupBy(j => j.SourceJournalEntryId))
        {
            var planned = group.ToList();
            var parent = planned[0];
            var actual = posted.Where(j => j.SourceJournalEntryId == group.Key).ToArray();
            if (actual.Any(j => j.PeriodId != parent.PeriodId || j.AccountingBasis != parent.AccountingBasis ||
                j.AccountingPolicyId != parent.AccountingPolicyId || j.AccountingPolicyVersion != parent.AccountingPolicyVersion))
                throw Invalid();

            // The manual workbench commits a rebook as ONE journal containing both the full
            // inverse and the replacement. Other producers may post both journals separately.
            // Never accept a net adjustment, a partial split, or lines borrowed from another source.
            if (actual.Length == 1)
            {
                if (!SameLines(planned.SelectMany(e => e.Entry.Lines), actual[0].Entry, currency))
                    throw Invalid();
                continue;
            }
            if (actual.Length != planned.Count)
                throw Invalid();
            foreach (var journal in actual)
            {
                var index = planned.FindIndex(e => SameLines(e.Entry.Lines, journal.Entry, currency));
                if (index < 0)
                    throw Invalid();
                planned.RemoveAt(index);
            }
        }
        return posted;
    }

    private static bool SameRecord(LedgerJournalEntryRecord left, LedgerJournalEntryRecord right)
        => JsonSerializer.SerializeToUtf8Bytes(left).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(right));

    private static bool SameLines(IEnumerable<LedgerEntry> expected, JournalEntry actual, string currency)
    {
        // Compare the multiset, including splits, stable security and chart IDs, dimensions and original FX amounts.
        static string Dimensions(LedgerLineDimensionSet? value) => JsonSerializer.Serialize(
            (value ?? new LedgerLineDimensionSet()) with
            {
                ExternalGlDimensions = value?.ExternalGlDimensions.OrderBy(p => p.Key, StringComparer.Ordinal).ToDictionary() ?? new Dictionary<string, string>()
            });
        LedgerEntryCurrency Amounts(LedgerEntry line) => line.Currency ?? new(currency, currency, line.Debit, line.Credit, 1m);
        var remaining = expected.ToList();
        foreach (var line in actual.Lines)
        {
            var index = remaining.FindIndex(e => e.Account == line.Account && e.ChartAccount == line.ChartAccount &&
                e.Debit == line.Debit && e.Credit == line.Credit && Amounts(e) == Amounts(line) &&
                Dimensions(e.Dimensions) == Dimensions(line.Dimensions));
            if (index < 0)
                return false;
            remaining.RemoveAt(index);
        }
        return remaining.Count == 0;
    }

    private static readonly JsonSerializerOptions ScheduleOptions = new() { IncludeFields = true };

    private static string VerifyEffects(Capture prior, Capture next, ReportingLedgerPopulationSnapshot original,
        ReportingLedgerPopulationSnapshot scenario, ImmutableArray<Guid> posted, FinancialCorrectionProjectionDto preview,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var observed = FinancialCorrectionSimulator.ChangedMeasures(prior.Statements, next.Statements);
        var ids = posted.ToHashSet();
        var control = next.Population.Request.StatementControl ?? throw Invalid();
        var without = next.Population with
        {
            Journals = [.. next.Population.Journals.Where(j => !ids.Contains(j.Entry.JournalEntryId))],
            Request = next.Population.Request with
            {
                StatementControl = control with
                {
                    CashFxRevaluationJournalIds = control.CashFxRevaluationJournalIds.Where(id => !ids.Contains(id)).ToArray()
                }
            }
        };
        var isolated = FinancialCorrectionSimulator.ChangedMeasures(without.Replay().Statements, next.Statements);
        // An exact economic reversal that another, unlinked journal cancels or pushes in the
        // opposite direction cannot by itself demonstrate a corrected published result.
        if (isolated.IsEmpty || !observed.Any(o => isolated.Any(i => i.Statement == o.Statement &&
                i.Label == o.Label && Math.Sign(i.Change) == Math.Sign(o.Change))))
            throw Invalid();

        // Other independent corrections can be present. Compare only this posting's incremental effect.
        // Later reports carry the original journal in opening balances and have a different income window.
        if (next.Population.Scope.PeriodId == original.Scope.PeriodId)
        {
            var expected = preview.Effects.Where(e => e.Method == LedgerStatementControlDefinition.CurrentVersion && e.Change != 0m);
            if (!isolated.Select(e => (e.Statement, e.Label, e.Change)).SequenceEqual(
                    expected.Select(e => (e.Statement, e.Label, e.Change))))
                throw Invalid();
        }
        // Relief lines use named value tuples, whose fields are otherwise omitted by System.Text.Json.
        var scheduled = JsonSerializer.SerializeToUtf8Bytes(scenario.TaxLotReliefProjections, ScheduleOptions);
        if (!scheduled.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(original.TaxLotReliefProjections, ScheduleOptions)) &&
            !scheduled.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(next.Population.TaxLotReliefProjections, ScheduleOptions)))
            throw Invalid();
        return Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(new { observed, isolated }));
    }
}
