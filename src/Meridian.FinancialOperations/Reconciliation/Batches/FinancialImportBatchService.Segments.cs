using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.FinancialOperations.Reconciliation.Connectors.Bai2;
using Meridian.FinancialOperations.Reconciliation.Connectors.Camt;
using Meridian.Storage.Reconciliation;

namespace Meridian.FinancialOperations.Reconciliation;

internal sealed record FinancialSegmentEvidence(StatementParseResult Parse, int[] SourceRows,
    StatementCanonicalRecord[]? OpeningBalances = null);
internal sealed record StagedFinancialSegment(FinancialImportSegment Segment, FinancialSegmentEvidence Evidence);

public sealed partial class FinancialImportBatchService
{
    /// <summary>
    /// A delivery's identity is independent of the file name, submission order and wall clock.
    /// A new mapping or another selected statement in the same envelope is distinct evidence.
    /// </summary>
    public Task<FinancialImportBatch> StageAsync(FinancialImportSubject subject, Guid id, long version,
        StatementSourceDocument document, string? connectorId, DateOnly start, DateOnly end, string? replace,
        string actor, CancellationToken ct = default) =>
        StageCoreAsync(subject, id, version, document, connectorId, start, end, replace, null, actor, ct);

    public async Task<FinancialImportBatch> StageScheduleAsync(FinancialImportSubject subject, Guid id, long version,
        string scheduleId, long checkpointVersion, string? replace, string actor, CancellationToken ct = default)
    {
        var (_, batch) = await LoadAsync(subject, id, version, ct).ConfigureAwait(false);
        var owner = batch.Subject;
        if (schedules is null || checkpoints is null)
            throw new InvalidOperationException("Scheduled statement retrieval is unavailable.");
        var schedule = (await schedules.ListAsync(ct).ConfigureAwait(false)).SingleOrDefault(s => s.ScheduleId == scheduleId);
        if (schedule == null || !string.Equals(schedule.TenantId, owner.TenantId, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(schedule.CompanyId, owner.CompanyId, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(schedule.SourceInstitution, owner.Institution, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(schedule.ExternalAccountId, owner.ExternalAccountId, StringComparison.OrdinalIgnoreCase)
            || !Guid.TryParse(schedule.FundAccountId, out var account) || account != owner.Scope.FundAccountId
            || schedule.AccountingScope != owner.Authorization().AccountingScope || schedule.SourceKind != owner.SourceKind
            || schedule.PeriodStart != owner.Start || schedule.PeriodEnd != owner.End
            || !string.Equals(schedule.ToleranceProfileId, owner.ToleranceProfileId ?? StatementToleranceProfile.DefaultProfileId,
                StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("No provider delivery matches this account and accounting scope.");
        var (document, state) = await checkpoints.ForBatchAsync(schedule, checkpointVersion, ct).ConfigureAwait(false);
        var reference = new FinancialProviderDelivery(scheduleId, state.Version, state.Delivery!.RetrievedAt,
            state.Delivery.CanonicalDigest, state.Receipt!);
        return await StageCoreAsync(owner, id, version, document, schedule.ConnectorId, owner.Start, owner.End, replace,
            reference, actor, ct).ConfigureAwait(false);
    }

    private async Task<FinancialImportBatch> StageCoreAsync(FinancialImportSubject subject, Guid id, long version,
        StatementSourceDocument document, string? connectorId, DateOnly start, DateOnly end, string? replace,
        FinancialProviderDelivery? provider, string actor, CancellationToken ct)
    {
        var (journal, batch) = await LoadAsync(subject, id, version, ct).ConfigureAwait(false);
        var owner = batch.Subject;
        if (start < owner.Start || end > owner.End || end < start)
            throw new InvalidDataException("The segment must be within the selected accounting period.");
        if (document.Content.Length > imports.Limits.MaxDocumentBytes)
            throw new InvalidDataException(imports.Limits.DocumentTooLarge(document.Content.Length).Message);
        var source = document.Content.ToArray();
        var captured = document with { Content = source };
        var parse = await imports.ParseSegmentAsync(new StatementImportCommitRequest(captured, connectorId,
            owner.SourceKind, owner.Institution, owner.Scope.FundAccountId!.Value.ToString("D"),
            owner.ExternalAccountId, start, end, owner.ToleranceProfileId, actor), ct).ConfigureAwait(false);
        var mapping = parse.ExecutedMappingFingerprint ?? StatementMappingExecutionEvidence.ForBuiltIn(parse.ConnectorId);
        if (provider != null && FinancialImportJournal.Hash(parse.Records) != provider.CanonicalDigest)
            throw new InvalidDataException("The source rows differ from the provider delivery.");
        var sourceDigest = Sha256Digest.Compute(source);
        var segmentId = FinancialImportJournal.Hash(new
        {
            start,
            end,
            sourceDigest,
            mapping,
            parse.ConnectorId,
            parse.ProfileId,
            parse.SelectedStatement?.Selector
        });
        var active = batch.Segments.Where(s => s.ReplacedBy == null).ToArray();
        if (active.Any(s => s.Id == segmentId) && (replace is null || replace == segmentId))
            return batch;
        if (batch.Segments.Any(s => s.Id == segmentId))
            throw new InvalidOperationException("This source segment already appears in the batch history.");
        if (replace is not null && !active.Any(s => s.Id == replace))
            throw new InvalidOperationException("The segment to replace is no longer active.");
        if (active.Where(s => s.Id != replace).Sum(s => (long)s.RetainedRows) + parse.TotalRetainedRows > imports.Limits.MaxRecords)
            throw new InvalidDataException(imports.Limits.TooManyRecords().Message);

        var receiving = batch.Next(FinancialBatchStatus.Receiving, actor, replace is null ? "Receive" : "Replace", replace);
        var rowNumbers = parse.CsvSourceLines.Count == parse.Records.Count
            ? parse.CsvSourceLines.ToArray() : Enumerable.Range(1, parse.Records.Count).ToArray();
        var opening = await ReadOpeningAsync(parse.ConnectorId, captured with { ExternalAccountId = owner.ExternalAccountId }, ct)
            .ConfigureAwait(false);
        var content = JsonSerializer.SerializeToUtf8Bytes(new FinancialSegmentEvidence(parse, rowNumbers, opening));
        await store.RetainAsync(owner.AccountKey, source, ct).ConfigureAwait(false);
        var canonicalDigest = await store.RetainAsync(owner.AccountKey, content, ct).ConfigureAwait(false);
        var cursors = parse.ActivityCursors ?? [];
        var layout = FinancialImportJournal.Hash(new
        {
            Columns = parse.Fingerprint.NormalizedColumns.Select(c => c.Trim().ToUpperInvariant()).Distinct().Order(StringComparer.Ordinal),
            parse.Fingerprint.Delimiter
        });
        var segment = new FinancialImportSegment(segmentId, Path.GetFileName(document.FileName.Replace('\\', '/')), parse.ConnectorId,
            parse.ProfileId, mapping, layout,
            start, end, sourceDigest, canonicalDigest,
            parse.Records.Count, parse.TotalRetainedRows, cursors.Sum(c => c.PageCount), cursors.LastOrDefault()?.LastEventId,
            DateTimeOffset.UtcNow, Provider: provider);
        // Keep superseded bytes and prior review decisions in the audit history. New
        // candidates are bound to the current segments and cannot reuse stale reviews.
        var next = receiving.Next(FinancialBatchStatus.Staged, actor, "Stage", segmentId) with
        {
            Segments = [.. batch.Segments.Select(s => s.Id == replace ? s with { ReplacedBy = segmentId } : s), segment],
            Assessment = null,
            Reviews = []
        };
        return await SaveAsync(journal, next, ct).ConfigureAwait(false);
    }

    private async Task<StatementCanonicalRecord[]> ReadOpeningAsync(string connector,
        StatementSourceDocument document, CancellationToken ct)
    {
        IStatementConnector? reader = connector switch
        {
            Camt053StatementConnector.ConnectorId => new Camt053StatementConnector(imports.Limits, StatementBalanceRole.Opening),
            Bai2StatementConnector.ConnectorId => new Bai2StatementConnector(imports.Limits, StatementBalanceRole.Opening),
            _ => null
        };
        if (reader is null)
            return [];
        var opening = await reader.ParseAsync(document, ct).ConfigureAwait(false);
        // A statement may have no opening balance, but one that cannot be read must not be skipped silently.
        if (opening.Issues.Any(static issue => issue.Code == Camt053StatementConnector.BalanceBadCurrencyCode))
            throw new InvalidDataException("The statement's opening balance has no recognized currency. A minor unit such as GBp is not converted.");
        return opening.Records.Where(r => r.Kind == StatementRecordKind.CashBalance
            && string.Equals(r.Account, document.ExternalAccountId, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    internal static async Task<StagedFinancialSegment[]> ReadSegmentsAsync(IFinancialImportStore source,
        FinancialImportBatch batch, CancellationToken ct)
    {
        var key = batch.Subject.AccountKey;
        var entries = new List<StagedFinancialSegment>();
        foreach (var segment in batch.Segments.Where(s => s.ReplacedBy is null)
                     .OrderBy(s => s.Start).ThenBy(s => s.End).ThenBy(s => s.Id, StringComparer.Ordinal))
        {
            await source.EvidenceAsync(key, segment.SourceDigest, ct).ConfigureAwait(false);
            var body = await source.EvidenceAsync(key, segment.CanonicalDigest, ct).ConfigureAwait(false);
            var evidence = JsonSerializer.Deserialize<FinancialSegmentEvidence>(body);
            if (evidence?.Parse.Records.Count != segment.Records || evidence.SourceRows.Length != segment.Records
                || evidence.Parse.TotalRetainedRows != segment.RetainedRows)
                throw new InvalidDataException("Segment lineage does not match the retained population.");
            entries.Add(new(segment, evidence));
        }
        return entries.ToArray();
    }

    internal static IEnumerable<FinancialImportFinding> ValidateCoverage(FinancialImportSubject subject,
        IReadOnlyList<StagedFinancialSegment> segments)
    {
        var day = subject.Start;
        var mappings = new Dictionary<string, (string Revision, string Layout)>(StringComparer.OrdinalIgnoreCase);
        var closings = segments.SelectMany(item => item.Evidence.Parse.Records
            .Where(r => r.Kind == StatementRecordKind.CashBalance && r.TradeDate == item.Segment.End)
            .Select(r => (Day: item.Segment.End, Currency: r.Currency!.Trim().ToUpperInvariant(), Row: r)))
            .ToLookup(c => (c.Day, c.Currency));
        foreach (var item in segments)
        {
            var segment = item.Segment;
            if (segment.Start > subject.Start)
            {
                foreach (var opening in item.Evidence.OpeningBalances ?? [])
                {
                    var key = (segment.Start.AddDays(-1), opening.Currency!.Trim().ToUpperInvariant());
                    if (closings[key].FirstOrDefault(c => c.Row.CashAmount != opening.CashAmount).Row is { } prior)
                        yield return new("SegmentContinuity",
                            $"The {opening.Currency} opening for {segment.Name} differs from the preceding statement close.",
                            SegmentId: segment.Id, Incoming: opening, Prior: prior);
                }
            }
            var mapping = (segment.MappingRevision, segment.Format);
            if (!mappings.TryAdd(segment.ConnectorId, mapping) && mappings[segment.ConnectorId] != mapping)
                yield return new("MappingDrift", $"Review the changed layout or mapping in {segment.Name}.",
                    SegmentId: segment.Id);
            if (segment.Start > day)
                yield return Gap(day, segment.Start.AddDays(-1));
            if (segment.End >= day)
                day = segment.End.AddDays(1);
        }
        if (day <= subject.End)
            yield return Gap(day, subject.End);

        static FinancialImportFinding Gap(DateOnly start, DateOnly end) =>
            new("Gap", FormattableString.Invariant($"Missing statement coverage from {start:yyyy-MM-dd} through {end:yyyy-MM-dd}."));
    }
}
