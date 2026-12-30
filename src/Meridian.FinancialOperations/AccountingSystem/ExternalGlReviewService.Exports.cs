using System.Globalization;
using System.Text;
using Meridian.Contracts.AccountingSystem;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Storage.Export;
using Meridian.Storage.Ledger;

namespace Meridian.FinancialOperations.AccountingSystem;

public sealed partial class ExternalGlReviewService
{
    private const string Exports = "review-exports";

    public IReadOnlyList<ExternalGlReviewExportDto> ListTransfers(ExternalGlReviewScope scope)
        => Read<ExternalGlReviewExportDto>(Exports).Values.Where(row => ScopeKey(row.Scope) == ScopeKey(scope))
            .OrderByDescending(p => p.PreparedAtUtc).ThenBy(p => p.PackageId, StringComparer.Ordinal).ToArray();

    public async Task<ExternalGlReviewExportDto> PrepareExportAsync(ExternalGlReviewScope scope,
        ExternalGlReviewExportRequestDto request, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        actor = Text(actor, "preparer");
        if (request.JournalIds is not { Count: >= 1 and <= 5000 } || request.JournalIds.Contains(Guid.Empty) ||
            request.JournalIds.Distinct().Count() != request.JournalIds.Count || request.EvidenceLinks is not { Count: >= 1 and <= 100 })
            throw new ArgumentException("Select distinct whole journals and the retained evidence for this transfer.");
        using var lease = store.BeginReviewRun(ScopeKey(scope));
        var review = await CurrentReviewAsync(scope, request.RunId, request.PeriodId, true, ct).ConfigureAwait(false);
        var comparison = review.Row.Comparison!;
        var selected = request.JournalIds.ToHashSet();
        var activity = comparison.LedgerActivity.Where(l => selected.Contains(l.JournalId)).ToArray();
        RejectGroupedTransfer(review.Policy, activity);
        if (activity.Select(l => l.JournalId).Distinct().Count() != selected.Count
            || activity.Any(l => string.IsNullOrWhiteSpace(l.ExternalAccountId)) || comparison.Issues.Count > 0)
            throw new InvalidOperationException("Select complete mapped journal activity for the exact reviewed period.");

        // Transfers can explain missing external journals only. Never create a plug or split a
        // consolidated external amount back across the individual Meridian accounts.
        foreach (var account in comparison.Accounts)
        {
            var lines = activity.Where(l => l.ExternalAccountId == account.ExternalAccountId).ToArray();
            if (account.Issues.Except(["OffsettingGrossActivity"]).Any()
                || account.Difference.Opening != 0m || account.Provider.Unexplained != 0m
                || account.Difference.Debit != -lines.Sum(l => l.Debit) || account.Difference.Credit != -lines.Sum(l => l.Credit)
                || account.Difference.Closing != lines.Sum(l => l.Credit - l.Debit))
                throw new InvalidOperationException("The selected journals must explain every difference in opening, debit, credit and closing balances.");
        }

        var evidence = request.EvidenceLinks.Select(e => Text(e, "evidence reference", 512))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var documents = activity.GroupBy(l => l.JournalId).OrderBy(g => g.Key).Select(group =>
        {
            var lines = group.OrderBy(line => line.LineId).ToArray();
            if (lines.Length < 2 || lines.Any(l => l.Date != lines[0].Date)
                || lines.Sum(l => l.Debit) <= 0 || lines.Sum(l => l.Debit) != lines.Sum(l => l.Credit))
                throw new InvalidOperationException("Every exported journal must balance independently.");
            var reference = "MRD-" + Digest(new { key = ScopeKey(scope), request.PeriodId, journal = group.Key })[..16];
            if (review.Import.JournalEntries.Any(j => RefersTo(j, reference) ||
                j.AccountingDate == lines[0].Date && SameLines(lines, j.Lines)))
                throw new InvalidOperationException("A provider journal already resembles the selected posting. Investigate it before exporting.");
            return new ExternalGlReviewDocumentDto(group.Key, reference, lines[0].Date, lines);
        }).ToArray();

        var id = Digest(new { request.RunId, request.PeriodId, review.Row.ComparisonHash, documents, evidence });
        var rows = Read<ExternalGlReviewExportDto>(Exports);
        if (rows.TryGetValue(id, out var prior))
            return prior;
        var package = new ExternalGlReviewExportDto(id, scope, request.RunId, request.PeriodId, review.Policy.PolicyId,
            review.Row.ImportRevisionId!, review.Row.LedgerRevision!, Format(scope.ProviderId), comparison.Currency, actor,
            DateTimeOffset.UtcNow, evidence, documents, "");
        package = package with { FileHash = Sha256Digest.Compute(ExportBytes(package, review.Import)) };
        await ValidateTransferAsync(package, review, ct).ConfigureAwait(false);
        await store.RetainAsync(Exports, rows, id, package, Options, ct).ConfigureAwait(false);
        return package;
    }

    public async Task<ExternalGlReviewExportDto> ApproveExportAsync(ExternalGlReviewScope scope,
        ExternalGlReviewExportApprovalDto approval, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(approval);
        actor = Text(actor, "reviewer");
        using var lease = store.BeginReviewRun(ScopeKey(scope));
        var rows = Read<ExternalGlReviewExportDto>(Exports);
        var package = RequireTransfer(rows, scope, approval.PackageId);
        if (package.FileHash != approval.ExpectedFileHash || string.Equals(package.PreparedBy, actor, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("A second operator must review the exact export digest.");
        var evidence = Text(approval.ApprovalReference, "approval reference", 512);
        if (package.ApprovedAtUtc.HasValue)
        {
            if (package.ApprovedBy == actor && package.ApprovalReference == evidence)
                return package;
            throw new InvalidOperationException("The transfer already has an independent decision.");
        }

        var ids = package.Documents.Select(d => d.JournalId).ToHashSet();
        if (rows.Values.Any(other => other.ApprovedAtUtc is not null && ScopeKey(other.Scope) == ScopeKey(scope)
            && other.Documents.Any(d => ids.Contains(d.JournalId))))
            throw new InvalidOperationException("A selected journal already belongs to an approved transfer. Verify that transfer before proceeding.");
        await using var write = await integration.EnterReviewMutationAsync(scope, package.Documents[0].AccountingDate,
            package.Documents[0].AccountingDate, false, ct).ConfigureAwait(false);
        var review = await CurrentReviewAsync(scope, package.RunId, package.PeriodId, true, ct).ConfigureAwait(false);
        await ValidateTransferAsync(package, review, ct).ConfigureAwait(false);
        var approved = package with { ApprovedBy = actor, ApprovedAtUtc = DateTimeOffset.UtcNow, ApprovalReference = evidence };
        await store.RetainAsync(Exports, rows, package.PackageId, approved, Options, ct).ConfigureAwait(false);
        return approved;
    }

    public async Task<byte[]> DownloadAsync(ExternalGlReviewScope scope, string packageId, CancellationToken ct = default)
    {
        var package = RequireTransfer(Read<ExternalGlReviewExportDto>(Exports), scope, packageId);
        if (package.Status != "Approved")
            throw new InvalidOperationException("Only independently approved transfers awaiting verification can be downloaded.");
        var review = await CurrentReviewAsync(scope, package.RunId, package.PeriodId, true, ct).ConfigureAwait(false);
        await ValidateTransferAsync(package, review, ct).ConfigureAwait(false);
        return ExportBytes(package, review.Import);
    }

    private static ExternalGlReviewExportDto RequireTransfer(IReadOnlyDictionary<string, ExternalGlReviewExportDto> rows,
        ExternalGlReviewScope scope, string packageId)
        => Sha256Digest.IsCanonical(packageId) && rows.TryGetValue(packageId, out var package)
            && ScopeKey(package.Scope) == ScopeKey(scope) && package.PackageId == packageId
            ? package : throw new InvalidOperationException("Select a retained transfer for this provider and book.");

    private sealed record CurrentReview(LedgerBookRecord Book, LedgerAccountingPeriod Period, ExternalGlPolicyDto Policy,
        ExternalGlPeriodReviewDto Row, AccountingSystemImportDetailDto Import, IReadOnlyList<LedgerAccountingPeriod> Periods);

    private async Task<CurrentReview> CurrentReviewAsync(ExternalGlReviewScope scope, string runId, Guid periodId,
        bool requireLatest, CancellationToken ct)
    {
        var book = await BookAsync(scope, ct).ConfigureAwait(false);
        var periods = await PeriodsAsync(scope, ct).ConfigureAwait(false);
        var period = RequirePeriod(periods, periodId);
        var policy = EffectivePolicy(scope, period);
        var run = GetRun(scope, runId);
        var row = run?.Periods.SingleOrDefault(p => p.Selection.PeriodId == periodId);
        if (row is not { Status: "Completed", Comparison: not null, ImportRevisionId: not null } || row.PolicyId != policy.PolicyId
            || row.PeriodStart != period.StartDate || row.PeriodEnd != period.EndDate)
            throw new InvalidOperationException("The selected period needs a current completed review and approved mapping.");
        var import = Import(scope, row.ImportRevisionId);
        ValidatePolicy(policy, scope, book, await VerifyConnectionAsync(scope, import, ct).ConfigureAwait(false), import);
        if (!SupportsAccrual(book) || !integration.HasJournalCoverage(scope, import, book.BaseCurrency))
            throw new InvalidOperationException("Reimport the complete posting population from a connected ledger before close or export.");
        VerifyOpening(scope, period, policy, row);
        if (requireLatest && LatestImport(scope, period, policy)?.Revision.RevisionId != row.ImportRevisionId)
            throw new InvalidOperationException("A later provider import exists. Compare the current revision before export.");
        var records = await ReadLedgerAsync(periods, period, row.Comparison.BalanceBasis == "Cumulative", ct).ConfigureAwait(false);
        if (LedgerRevision(book, period, records) != row.LedgerRevision)
            throw new InvalidOperationException("Ledger activity changed. Refresh the comparison before continuing.");
        return new(book, period, policy, row, import, periods);
    }

    private ExternalGlReviewEvidenceDto? LatestImport(ExternalGlReviewScope scope, LedgerAccountingPeriod period, ExternalGlPolicyDto policy)
        => integration.ImportEvidence(scope).FirstOrDefault(r => r.Revision.ConnectionId == policy.ConnectionId
            && r.Revision.PeriodStart == period.StartDate && r.Revision.PeriodEnd == period.EndDate);

    private static void RejectGroupedTransfer(ExternalGlPolicyDto policy, IEnumerable<ExternalGlReviewLineDto> lines)
    {
        if (policy.Groups is not { Count: > 0 })
            return;
        var targets = policy.Groups.Select(g => g.ExternalAccountId).ToHashSet(StringComparer.Ordinal);
        if (lines.Any(l => l.ExternalAccountId is { } target && targets.Contains(target)))
            throw new InvalidOperationException("Reconciliation groups cannot authorize a journal transfer.");
    }

    // Recompute on approval and download as well, including packages prepared by older clients.
    private static void ValidateProjectedActivity(ExternalGlReviewExportDto package, CurrentReview review)
    {
        var residual = new Dictionary<(string Account, string Dimensions), (decimal Debit, decimal Credit)>();
        void Add(string? account, IReadOnlyDictionary<string, string>? dimensions, decimal debit, decimal credit)
        {
            if (string.IsNullOrWhiteSpace(account))
                throw new InvalidOperationException("Every reviewed posting must have a mapped external account.");
            var key = (account, DimensionKey(dimensions));
            var amount = residual.GetValueOrDefault(key);
            residual[key] = (amount.Debit + debit, amount.Credit + credit);
        }

        foreach (var line in review.Row.Comparison!.LedgerActivity)
            Add(line.ExternalAccountId, line.Dimensions, line.Debit, line.Credit);
        foreach (var line in review.Import.JournalEntries.SelectMany(j => j.Lines))
            Add(line.ExternalAccountId, line.ProviderDimensions, -line.Debit, -line.Credit);
        foreach (var line in package.Documents.SelectMany(doc => doc.Lines))
            Add(line.ExternalAccountId, line.Dimensions, -line.Debit, -line.Credit);
        if (residual.Values.Any(value => value.Debit != 0m || value.Credit != 0m))
            throw new InvalidOperationException("The proposed transfer must reconcile gross debits and credits for each account and dimension.");
    }

    private async Task ValidateTransferAsync(ExternalGlReviewExportDto package, CurrentReview review, CancellationToken ct)
    {
        var scope = package.Scope;
        if (Ledger is PostgresLedgerJournalStore pg && await pg.GetExternalGlPolicyAsync(scope.LedgerBookId,
            scope.TenantId, scope.CompanyId, scope.FundProfileId, ct).ConfigureAwait(false) is not null)
            throw new InvalidOperationException("Use the configured posting workflow for this book to avoid a second submission.");
        if (package.PolicyId != review.Policy.PolicyId || package.SourceRevisionId != review.Row.ImportRevisionId
            || package.LedgerRevision != review.Row.LedgerRevision || package.Debits <= 0 || package.Debits != package.Credits
            || package.FileHash != Sha256Digest.Compute(ExportBytes(package, review.Import)))
            throw new InvalidOperationException("The approved transfer no longer agrees to its reviewed evidence.");
        RejectGroupedTransfer(review.Policy, package.Documents.SelectMany(d => d.Lines));
        ValidateProjectedActivity(package, review);
        await integration.ValidateReviewedTransferAsync(package, review.Import, ct).ConfigureAwait(false);
    }
}
