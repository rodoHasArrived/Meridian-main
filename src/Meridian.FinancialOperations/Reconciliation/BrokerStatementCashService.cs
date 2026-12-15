using Meridian.Contracts.Integrity;
using Meridian.Contracts.Reconciliation;
using Meridian.DataIntegration.Reconciliation;
using Meridian.Domain.Reconciliation;
using Meridian.Execution.Sdk;

namespace Meridian.FinancialOperations.Reconciliation;

/// <summary>One retained broker observation. Its cursor describes only that retrieval.</summary>
public sealed record BrokerageStatementCashSource(
    Guid LinkId,
    DateTimeOffset CapturedAt,
    string ContentHash,
    BrokerageActivitySnapshotDto Activity,
    bool IsStale);

/// <summary>Resolves an independently scoped broker observation without refreshing or trading.</summary>
public interface IBrokerStatementCashSource
{
    Task<BrokerageStatementCashSource> ReadStatementCashAsync(Guid accountId, string tenantId, string companyId,
        string providerId, string externalAccountId, CancellationToken ct = default);
}

public sealed class BrokerCashReviewException(string message) : InvalidOperationException(message);

/// <summary>
/// Compares independently retained source observations. This service has no ledger, settlement,
/// order or case-resolution dependency. Reopening a saved comparison never requires a new sync.
/// </summary>
public sealed class BrokerStatementCashService(
    ICanonicalStatementStore statements,
    IStatementRunMatchArtifactStore matches,
    IStatementRunRecoveryRepository recovery,
    IBrokerStatementCashSource brokerage,
    FileBrokerStatementCashStore store,
    TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public Task<BrokerStatementCashQueueDto> ReadAsync(BrokerCashScope scope, string? reviewId,
        bool canInvestigate, CancellationToken ct)
        => store.LoadAsync(scope, reviewId, canInvestigate, ct);

    public Task<BrokerStatementCashQueueDto> InvestigateAsync(BrokerCashScope scope,
        BrokerStatementCashInvestigationDto request, string actor, CancellationToken ct)
    {
        if (!Sha256Digest.IsCanonical(request.ReviewId) || string.IsNullOrWhiteSpace(request.RowId))
            throw new KeyNotFoundException();
        return store.LoadAsync(scope, request.ReviewId, true, ct,
            claim: new(request.ReviewId, request.RowId, actor, _clock.GetUtcNow()), actor: actor);
    }

    private async Task<BrokerStatementImportResult> VerifyStatementAsync(BrokerCashScope scope, CancellationToken ct)
    {
        var run = scope.Run;
        var canonical = await statements.GetImportAsync(run.RunId, ct).ConfigureAwait(false);
        if (canonical?.Import is not { } import || import.ImportId != run.RunId ||
            !Guid.TryParse(import.FundAccountId, out var accountId) || accountId != run.FundAccountId ||
            import.AccountingScope is not { } accounting || accounting.LedgerBookId != run.LedgerBookId ||
            accounting.AccountingPeriodId != run.AccountingPeriodId || accounting.AsOfDate != run.AsOfDate ||
            !string.Equals(accounting.FundProfileId, run.FundProfileId, StringComparison.OrdinalIgnoreCase) ||
            run.PeriodStart == default || run.PeriodStart > run.PeriodEnd || run.AsOfDate != run.PeriodEnd ||
            import.StatementPeriodStart != run.PeriodStart || import.StatementPeriodEnd != run.PeriodEnd ||
            import.StatementDate != run.AsOfDate || string.IsNullOrWhiteSpace(import.SourceInstitution) ||
            string.IsNullOrWhiteSpace(import.ExternalAccountId) || canonical.Rows.Count != import.NormalizedRowCount ||
            !Sha256Digest.IsWellFormed(import.SourceChecksum) || canonical.Rows.Count == 0 ||
            canonical.Rows.Any(row => row.ImportId != run.RunId || row.Account != import.ExternalAccountId ||
                row.SourceRowNumber <= 0 || string.IsNullOrWhiteSpace(row.RawChecksum)) ||
            canonical.Rows.Select(row => row.SourceRowNumber).Distinct().Count() != canonical.Rows.Count)
            throw new BrokerCashReviewException("A complete statement bound to one account and accounting period is required.");

        var artifact = await matches.GetAsync(run.RunId, ct).ConfigureAwait(false);
        var checkpoint = await recovery.GetAsync(run.RunId, ct).ConfigureAwait(false);
        if (artifact is null || checkpoint is null ||
            !checkpoint.VerifiesCompletion(canonical, artifact))
            throw new BrokerCashReviewException("Verify the retained statement and its completed reconciliation checkpoint before comparing cash.");

        // Alpaca's activity connector imports an API delivery. The canonical parser profile alone
        // cannot distinguish that mirror from an independently supplied statement.
        var evidence = await statements.ReadSourceEvidenceAsync(run.RunId, ct).ConfigureAwait(false);
        if (!Sha256Digest.FixedEquals(import.SourceChecksum, Sha256Digest.Compute(evidence.Source))
            || !Sha256Digest.FixedEquals(import.CanonicalArtifactHash, Sha256Digest.Compute(evidence.ParserInput)))
            throw new BrokerCashReviewException("Check the retained statement source and its canonical file.");
        var bytes = evidence.Source.AsSpan();
        if (bytes.StartsWith(System.Text.Encoding.UTF8.Preamble))
            bytes = bytes[System.Text.Encoding.UTF8.Preamble.Length..];
        var start = bytes.IndexOfAnyExcept(" \t\r\n"u8);
        if (start < 0 || bytes[start] is (byte)'{' or (byte)'[')
            throw new BrokerCashReviewException("Use a separate statement file. Broker activity JSON may mirror the sync source.");
        return canonical;
    }

    public async Task<BrokerStatementCashQueueDto> CompareAsync(BrokerCashScope scope, string actor,
        Func<CanonicalStatementImport, CancellationToken, Task<bool>> authorizeSource, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        var statement = await VerifyStatementAsync(scope, ct).ConfigureAwait(false);
        var import = statement.Import;
        if (!await authorizeSource(import, ct).ConfigureAwait(false))
            throw new UnauthorizedAccessException();
        BrokerageStatementCashSource source;
        try
        {
            source = await brokerage.ReadStatementCashAsync(scope.Run.FundAccountId, scope.TenantId,
                scope.CompanyId, import.SourceInstitution, import.ExternalAccountId, ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            throw new BrokerCashReviewException("Check the provider ID and linked account, then run a scoped brokerage sync with portfolio and cash activity.");
        }

        var activity = source.Activity;
        var rows = BrokerStatementCashMatcher.Compare(statement, activity, ct);
        var matched = rows.Count(row => row.Classification == "Matched");
        var warnings = new List<string>
        {
            "Provisional comparison of one broker delivery. Full period coverage and independent statement origin are unverified. No adjustments are posted."
        };
        if (source.IsStale)
            warnings.Add("Broker delivery was stale at comparison time. Refresh brokerage sync before relying on it.");
        if (activity.Cursor is { IsComplete: false })
            warnings.Add("The broker reported an incomplete delivery. Retrieve all pages and compare again.");
        if (DateOnly.FromDateTime(activity.RetrievedAt.UtcDateTime) <= scope.Run.PeriodEnd)
            warnings.Add("Broker retrieval predates the end of the statement period in UTC.");
        if (rows.All(row => row.Broker is null))
            warnings.Add("No comparable broker cash rows were observed. Check the sync date range.");
        if (rows.All(row => row.Statement is null))
            warnings.Add("No statement cash transactions were observed. Check that the statement includes activity.");

        var statementHash = StatementDurabilityHashing.Hash(statement);
        var id = Sha256Digest.ComputeUtf8($"broker-cash-v1:{FileBrokerStatementCashStore.Partition(scope)}:{statementHash}:{source.LinkId:D}:{source.ContentHash}");
        var summary = new BrokerStatementCashReviewSummaryDto(id, _clock.GetUtcNow(), activity.RetrievedAt,
            matched, rows.Count - matched);
        var review = new BrokerStatementCashReviewDto(summary, activity.ProviderId, source.LinkId,
            statementHash, source.ContentHash, source.CapturedAt, warnings, rows);
        return await store.LoadAsync(scope, id, true, ct, comparison: review, actor: actor).ConfigureAwait(false);
    }
}
