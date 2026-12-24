using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;
using Meridian.Storage.Archival;

namespace Meridian.FinancialOperations.Reconciliation.Connectors;

public sealed partial class StatementImportService
{
    // The CSV connector alone distinguishes rejected mappings from a truncated parse
    // and proves the account on each rejected line. A file/authority/limit failure
    // or supplemental evidence without row lineage always blocks the whole import.
    private int[] QuarantinableLines(StatementImportCommitRequest request, StatementParseResult parse)
    {
        var rejected = parse.CsvRejectedAccounts;
        if (request.RetryReviewId is not null || request.AccountingScope is null || parse.ConnectorId != CsvStatementConnector.ConnectorId
            || rejected.Count == 0 || parse.Records.Count == 0 || parse.TotalRetainedRows != parse.Records.Count
            || rejected.Count > _ingressLimits.MaxRecords - parse.Records.Count
            || rejected.Values.Any(account => !AccountsMatch(account, request.ExternalAccountId))
            || !parse.HasErrors || parse.Issues.Any(issue => issue.Severity == StatementParseIssue.ErrorSeverity
                && (issue.RowNumber is not int line || !rejected.ContainsKey(line))))
            return [];
        return rejected.Keys.Order().ToArray();
    }

    private static string QuarantineToken(string reviewId, IReadOnlyList<int> lines, string digest) =>
        Sha256Digest.ComputeUtf8($"{reviewId}|quarantine|{string.Join(",", lines)}|{digest}");

    private static string AcceptedDigest(IEnumerable<StatementCanonicalRecord> records) =>
        Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(records.ToArray(),
            StatementImportReviewJsonContext.Default.StatementCanonicalRecordArray));

    /// <summary>
    /// Commit the accepted rows and source to the scoped intake review. Matching uses
    /// the entire account population, so a partial statement cannot create breaks,
    /// report completion, or trigger close until its missing lines have been repaired.
    /// </summary>
    public async Task<StatementImportCommitResultDto> CommitQuarantineAsync(
        StatementImportCommitRequest request, CancellationToken ct = default)
    {
        RequireReviewScope(request);
        if (string.IsNullOrWhiteSpace(request.ReviewId) || string.IsNullOrWhiteSpace(request.QuarantineToken)
            || request.AccountingScope is null || request.RowDispositions.Count != 0
            || request.Document.Content.Length > _ingressLimits.MaxDocumentBytes)
            throw new InvalidDataException("Quarantine requires an authorized review without other row decisions.");

        request = request with { Document = request.Document with { Content = request.Document.Content.ToArray() } };
        var review = await GetReviewAsync(request.ReviewId, request.TenantId!, request.CompanyId!, ct).ConfigureAwait(false)
            ?? throw new InvalidDataException("Preview the statement again in this account.");
        var (connector, _) = ResolveConnector(request.Document, request.ConnectorId);
        if (connector is not CsvStatementConnector)
            throw new InvalidDataException("Only reviewed CSV mapping errors can be quarantined.");
        // Retaining raw bytes requires the same envelope checks as full workflow intake.
        await ValidateRetentionScopeAsync(request, ct).ConfigureAwait(false);
        // Only a quarantine that is already retained may use the reading its review had.
        var parse = File.Exists(ReviewPath(review.ReviewId, "receipt"))
            ? await ParseReviewedAsync(connector, request, review, ct).ConfigureAwait(false)
            : await ParseGatedAsync(connector, request.Document with { RetainedReplay = false }, ct).ConfigureAwait(false);
        EnsureParsedAccountAuthority(request.Document, parse, request.ExternalAccountId);
        var lines = QuarantinableLines(request, parse);
        var digest = AcceptedDigest(parse.Records);
        if (lines.Length == 0 || review.Binding != ComputeReviewBinding(request, parse)
            || request.QuarantineToken != QuarantineToken(review.ReviewId, lines, digest))
            throw new InvalidDataException("The source, mapping, scope or failing rows changed. Preview again.");

        await using var ownership = await AcquireReviewLeaseAsync(review.ReviewId, ct).ConfigureAwait(false);
        var receiptPath = ReviewPath(review.ReviewId, "receipt");
        if (File.Exists(receiptPath))
        {
            var previous = await ReadQuarantineAsync(review.ReviewId, ct).ConfigureAwait(false);
            if (previous.CommandHash != request.QuarantineToken || previous.CompletedReviewId is not null)
                throw new InvalidOperationException("This review has already been processed.");
            return previous.Result with { Duplicate = true };
        }

        var outcomes = review.Rows.Select(row => new StatementImportRowOutcomeDto(row.RowId, row.NormalizedIndex,
            "Include", null, "AcceptedPendingRepair", null, [])).ToArray();
        var source = ReviewPath(review.ReviewId, "source");
        var preview = ReviewPath(review.ReviewId, "preview");
        var publication = publications is null ? null : await publications.RetainAsync(
            request, parse, new Dictionary<int, string>(), lines, ct).ConfigureAwait(false);
        var result = new StatementImportCommitResultDto(string.Empty, false, outcomes.Length, BuildKindSummaries(parse.Records),
            0, 0, $"reconciliation/statement-import-reviews/{Path.GetFileName(source)}",
            $"reconciliation/statement-import-reviews/{Path.GetFileName(preview)}", "Quarantined",
            "Correct the mapping and retry the quarantined lines. This intake has no reconciliation run or close evidence yet.")
        {
            ReviewId = review.ReviewId,
            QuarantinedRows = lines,
            StatementPublication = publication,
            RowOutcomes = outcomes.Take(ReviewPageSize).ToArray(),
            TotalRows = outcomes.Length,
            OutcomesRoute = ReviewRoute(review.ReviewId, "outcomes")
        };
        var receipt = new StatementImportReviewReceipt(request.QuarantineToken, request.ImportedBy,
            DateTimeOffset.UtcNow, result, outcomes)
        {
            AcceptedDigest = digest,
            ToleranceProfileId = request.ToleranceProfileId
        };
        await AtomicFileWriter.WriteAsync(source, request.Document.Content.ToArray(), ct).ConfigureAwait(false);
        await WriteQuarantineAsync(receipt, ct).ConfigureAwait(false);
        return result;
    }

    private async Task<StatementImportReviewReceipt> ReadQuarantineAsync(string reviewId, CancellationToken ct)
    {
        var path = ReviewPath(reviewId, "receipt");
        if (!File.Exists(path))
            throw new InvalidDataException("The quarantine has no committed receipt.");
        var receipt = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false),
            StatementImportReviewJsonContext.Default.StatementImportReviewReceipt);
        if (receipt is null || receipt.Result.Status != "Quarantined" || receipt.Result.ReviewId != reviewId
            || receipt.Result.QuarantinedRows.Count == 0
            || receipt.AcceptedDigest is null || receipt.CommandHash != QuarantineToken(reviewId, receipt.Result.QuarantinedRows, receipt.AcceptedDigest))
            throw new InvalidDataException("The retained quarantine receipt is invalid.");
        return receipt;
    }

    private Task WriteQuarantineAsync(StatementImportReviewReceipt receipt, CancellationToken ct)
        => AtomicFileWriter.WriteAsync(ReviewPath(receipt.Result.ReviewId!, "receipt"),
            JsonSerializer.SerializeToUtf8Bytes(receipt, StatementImportReviewJsonContext.Default.StatementImportReviewReceipt), ct);

    private async Task ValidateRepairAsync(StatementImportCommitRequest request, StatementParseResult parse, CancellationToken ct)
    {
        if (request.RetryReviewId is not { } priorId)
            return;
        var review = await GetReviewAsync(priorId, request.TenantId!, request.CompanyId!, ct).ConfigureAwait(false)
            ?? throw new InvalidDataException("The original review is unavailable in this scope.");
        var receipt = await ReadQuarantineAsync(priorId, ct).ConfigureAwait(false);
        var lines = receipt.Result.QuarantinedRows.ToHashSet();
        var sourcePath = ReviewPath(priorId, "source");
        if (!File.Exists(sourcePath) || new FileInfo(sourcePath).Length != request.Document.Content.Length)
            throw new InvalidDataException("The source no longer matches the retained quarantine file.");
        var source = await File.ReadAllBytesAsync(sourcePath, ct).ConfigureAwait(false);
        // Preserve the original physical lines and exact amounts, including duplicated
        // values. Only the quarantined positions may add canonical records.
        if (request.RowDispositions.Count != 0 || parse.ConnectorId != CsvStatementConnector.ConnectorId
            || parse.CsvSourceLines.Count != review.Rows.Count + lines.Count
            || !lines.IsSubsetOf(parse.CsvSourceLines)
            || review.AccountingScope != request.AccountingScope
            || review.FundAccountId != request.FundAccountId || review.ExternalAccountId != request.ExternalAccountId
            || review.SourceInstitution != request.SourceInstitution || review.SourceKind != request.SourceKind
            || review.PeriodStart != request.PeriodStart || review.PeriodEnd != request.PeriodEnd
            || receipt.CompletedReviewId is not null && receipt.CompletedReviewId != request.ReviewId
            || receipt.ToleranceProfileId != request.ToleranceProfileId
            || !request.Document.Content.Span.SequenceEqual(source)
            || Sha256Digest.Compute(source) != review.Binding.Split('\n')[^2])
            throw new InvalidDataException("Retry requires the original file, account and period with every quarantined line repaired.");

        var accepted = parse.Records.Where((_, index) => !lines.Contains(parse.CsvSourceLines[index])).ToArray();
        if (AcceptedDigest(accepted) != receipt.AcceptedDigest)
            throw new InvalidDataException("The new mapping changed previously accepted rows. Review the full statement separately.");
    }
}
