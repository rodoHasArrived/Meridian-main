using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.FinancialOperations.Reconciliation.Connectors;
using Meridian.Storage.Reconciliation;

namespace Meridian.FinancialOperations.Reconciliation;

/// <summary>
/// A batch is a server-created reference, never an uploadable array of canonical rows.
/// The statement workflow retains the reference and its usual canonical evidence. Each
/// source document and parsing result stays available through the immutable selection.
/// </summary>
internal sealed record FinancialBatchManifest(Guid BatchId, string SelectionDigest, string PopulationId)
{
    internal static string Publisher(FinancialImportBatch batch) =>
        batch.History.First(h => h.Status == FinancialBatchStatus.Publishing).Actor;

    internal static StatementSourceDocument Document(FinancialImportBatch batch) =>
        new("financial-batch.json", JsonSerializer.SerializeToUtf8Bytes(new FinancialBatchManifest(
            batch.BatchId, batch.Assessment!.SelectionDigest, batch.Assessment.PopulationId)),
            ExternalAccountId: batch.Subject.ExternalAccountId);

    internal static async Task<StatementParseResult> ResolveAsync(IFinancialImportStore? store,
        StatementImportCommitRequest request, CancellationToken ct)
    {
        var content = request.Document.Content;
        if (store is null || content.Length > 1024 || string.IsNullOrWhiteSpace(request.TenantId)
            || string.IsNullOrWhiteSpace(request.CompanyId) || !Guid.TryParse(request.FundAccountId, out var account)
            || request.ReviewId != null || request.QuarantineToken != null || request.RetryReviewId != null
            || request.RowDispositions.Count != 0 || request.Document.StatementSelector != null
            || request.Document.MappingProfileId != null || request.Document.BankStatementDate != null
            || request.Document.ExpectedBankCurrency != null)
            throw InvalidManifest();
        FinancialBatchManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<FinancialBatchManifest>(content.Span);
        }
        catch (JsonException)
        {
            throw InvalidManifest();
        }
        if (manifest == null)
            throw InvalidManifest();

        var key = FinancialImportSubject.AccountKeyFor(request.TenantId, request.CompanyId, account);
        var journal = await FinancialImportBatchService.ReadAsync(store, key, ct).ConfigureAwait(false);
        var batch = journal.Batches.SingleOrDefault(b => b.BatchId == manifest.BatchId);
        if (batch?.Status is not (FinancialBatchStatus.Publishing or FinancialBatchStatus.Interrupted or FinancialBatchStatus.Accepted)
            || batch.Assessment is not { Findings.Length: 0 } || request.ImportedBy != Publisher(batch))
            throw InvalidManifest();
        var owner = batch.Subject;
        var expected = Document(batch);
        if (!content.Span.SequenceEqual(expected.Content.Span) || request.Document.FileName != expected.FileName
            || request.Document.ExternalAccountId != owner.ExternalAccountId || request.ExternalAccountId != owner.ExternalAccountId
            || request.PeriodStart != owner.Start || request.PeriodEnd != owner.End || request.SourceInstitution != owner.Institution
            || request.SourceKind != owner.SourceKind || request.ToleranceProfileId != owner.ToleranceProfileId
            || request.AccountingScope != owner.Authorization().AccountingScope || request.FundAccountId != account.ToString("D"))
            throw InvalidManifest();
        var segments = await FinancialImportBatchService.ReadSegmentsAsync(store, batch, ct).ConfigureAwait(false);
        var selection = await FinancialImportBatchService.ReadSelectionAsync(store, batch, ct).ConfigureAwait(false);
        return new(FinancialImportBatchService.ConnectorId, null, [], [], selection.Rows.Select(r => r.Record).ToArray(),
            [], new(Sha256Digest.Compute(content.Span), [], ""))
        {
            ExecutedMappingFingerprint = FinancialImportJournal.Hash(segments.Select(s => s.Segment.MappingRevision)),
            ReportedStart = owner.Start,
            ReportedEnd = owner.End
        };
    }

    private static InvalidDataException InvalidManifest() =>
        new("The batch manifest does not belong to an approved selection and exact statement scope.");
}
