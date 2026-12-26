using System.Globalization;
using System.Text;
using Meridian.Contracts.AccountingSystem;
using Meridian.Contracts.Integrity;
using Meridian.Storage.Export;

namespace Meridian.FinancialOperations.AccountingSystem;

public sealed partial class ExternalGlReviewService
{
    // A review CSV for the operator's import mapping. It is never sent to a provider by this workflow.
    private static string Format(string provider) => provider.ToLowerInvariant() switch
    {
        "quickbooks" or "quickbooks-fixture" => "QuickBooksJournalCsvV1",
        "netsuite" or "netsuite-fixture" => "NetSuiteJournalCsvV1",
        "xero" or "xero-fixture" => "XeroManualJournalCsvV1",
        TrialBalanceFileSchema.ProviderId => throw new InvalidOperationException("A trial balance alone cannot verify journal transfers."),
        _ => "MeridianJournalCsvV1"
    };

    private static byte[] ExportBytes(ExternalGlReviewExportDto package, AccountingSystemImportDetailDto source)
    {
        if (Format(package.Scope.ProviderId) != package.Format)
            throw new InvalidOperationException("The provider format changed. Review a new package.");
        var reference = package.Format switch
        {
            "QuickBooksJournalCsvV1" => "PrivateNote",
            "NetSuiteJournalCsvV1" => "Memo",
            _ => "Reference"
        };
        var chart = source.ChartAccounts.ToDictionary(a => a.ExternalAccountId, StringComparer.Ordinal);
        var dimensions = package.Documents.SelectMany(d => d.Lines).SelectMany(l => l.Dimensions.Keys)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var output = new StringBuilder();
        void Write(IEnumerable<string> row)
        {
            var values = row.ToArray();
            if (values.Any(value => value.Any(char.IsControl) ||
                value.Split(';').Any(segment => SpreadsheetFormulaGuard.Neutralize(segment) != segment)))
                throw new InvalidOperationException("A provider identifier cannot be preserved safely in the review CSV.");
            output.AppendJoin(',', values.Select(SpreadsheetFormulaGuard.EscapeCsvCell)).Append("\r\n");
        }
        Write([reference, "Date", "AccountId", "AccountCode", "Debit", "Credit", "Currency",
            "MeridianJournalId", "MeridianLineId", .. dimensions.Select(key => "Dimension." + key)]);
        foreach (var document in package.Documents)
        {
            foreach (var line in document.Lines)
            {
                var account = chart[line.ExternalAccountId!];
                Write([document.Reference, document.AccountingDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    account.ExternalAccountId, account.AccountCode, line.Debit.ToString(CultureInfo.InvariantCulture),
                    line.Credit.ToString(CultureInfo.InvariantCulture), package.Currency,
                    document.JournalId.ToString("D"), line.LineId.ToString("D"),
                    .. dimensions.Select(key => line.Dimensions.GetValueOrDefault(key, ""))]);
            }
        }
        return Encoding.UTF8.GetBytes(output.ToString());
    }

    private static bool RefersTo(AccountingSystemJournalEntryDto entry, string reference)
        => string.Equals(entry.Description?.Trim(), reference, StringComparison.Ordinal);

    private static bool SameLines(IReadOnlyList<ExternalGlReviewLineDto> expected,
        IReadOnlyList<AccountingSystemJournalLineDto> observed)
    {
        static string Identity(string? account, decimal debit, decimal credit, IReadOnlyDictionary<string, string>? dimensions)
            => Digest(new
            {
                account,
                debit = debit.ToString("G29", CultureInfo.InvariantCulture),
                credit = credit.ToString("G29", CultureInfo.InvariantCulture),
                dimensions = dimensions?.OrderBy(k => k.Key, StringComparer.Ordinal).ToArray() ?? []
            });

        return expected.Count == observed.Count &&
            expected.Select(l => Identity(l.ExternalAccountId, l.Debit, l.Credit, l.Dimensions)).Order(StringComparer.Ordinal)
                .SequenceEqual(observed.Select(l => Identity(l.ExternalAccountId, l.Debit, l.Credit, l.ProviderDimensions)).Order(StringComparer.Ordinal));
    }

    private static ExternalGlJournalVerificationDto VerifyDocument(ExternalGlReviewDocumentDto expected, string currency,
        IReadOnlyList<AccountingSystemJournalEntryDto> journals)
    {
        var matches = journals.Where(j => RefersTo(j, expected.Reference)).ToArray();
        var status = matches.Length switch
        {
            0 => "Missing",
            > 1 => "Duplicate",
            _ when matches[0].Lines.Count < expected.Lines.Count => "Partial",
            _ when matches[0].AccountingDate != expected.AccountingDate || matches[0].Currency != currency
                || matches[0].Lines.Any(line => line.Currency != currency)
                || !SameLines(expected.Lines, matches[0].Lines) => "Amended",
            _ => "Verified"
        };
        return new(expected.JournalId, expected.Reference, status,
            matches.Select(j => j.ExternalJournalEntryId).Order(StringComparer.Ordinal).ToArray(), expected.Lines.Count,
            matches.Sum(j => j.Lines.Count));
    }

    public async Task<ExternalGlReviewExportDto> VerifyAsync(ExternalGlReviewScope scope,
        ExternalGlReviewVerificationRequestDto request, string actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        actor = Text(actor, "operator");
        using var lease = store.BeginReviewRun(ScopeKey(scope));
        var rows = Read<ExternalGlReviewExportDto>(Exports);
        var package = RequireTransfer(rows, scope, request.PackageId);
        if (package.ApprovedAtUtc is not { } approval || package.SourceRevisionId == request.ImportRevisionId)
            throw new InvalidOperationException("Approve the export and re-import the provider ledger before verification.");
        await using var write = await integration.EnterReviewMutationAsync(scope, package.Documents[0].AccountingDate,
            package.Documents[0].AccountingDate, false, ct).ConfigureAwait(false);
        // A subsequent, unrelated posting must not strand an already-approved transfer.
        // Require a fresh comparison when the original review is stale, then compare the
        // actual exported documents with the same local journal IDs on the new population.
        var currentRun = Read<ExternalGlReviewRunDto>(Runs).Values
            .Where(r => ScopeKey(r.Scope) == ScopeKey(scope) && r.Periods.Any(p => p.Selection.PeriodId == package.PeriodId
                && p.Status == "Completed" && p.ImportRevisionId == request.ImportRevisionId))
            .OrderByDescending(r => r.CreatedAtUtc).ThenBy(r => r.RunId, StringComparer.Ordinal).FirstOrDefault();
        var review = await CurrentReviewAsync(scope, currentRun?.RunId ?? package.RunId, package.PeriodId,
            currentRun is not null, ct).ConfigureAwait(false);
        var revision = LatestImport(scope, review.Period, review.Policy);
        var imports = integration.ImportEvidence(scope, package.SourceRevisionId).Single();
        if (imports.Revision.ConnectionId != review.Policy.ConnectionId || imports.Import is not { } source
            || package.FileHash != Sha256Digest.Compute(ExportBytes(package, source))
            || source.Summary.PeriodStart != review.Period.StartDate || source.Summary.PeriodEnd != review.Period.EndDate)
            throw new InvalidOperationException("Verify the approved file and the original provider company for this period.");
        if (revision?.Import is not { } current || revision.Revision.RevisionId != request.ImportRevisionId
            || revision.Revision.RecordedAtUtc <= approval || revision.Revision.Sequence <= imports.Revision.Sequence)
            throw new InvalidOperationException("Select the latest provider import made after approval for this period and company.");
        ValidatePolicy(review.Policy, scope, review.Book, review.Policy.ConnectionId, current);
        if (package.Verification is { } proof && proof.ImportRevisionId == request.ImportRevisionId
            && proof.LedgerRevision == review.Row.LedgerRevision && proof.PolicyId == review.Policy.PolicyId
            && proof.OpeningImportRevisionId == review.Row.OpeningImportRevisionId)
            return package;

        var journals = package.Documents.Select(doc => VerifyDocument(doc, package.Currency, current.JournalEntries)).ToArray();
        var prior = review.Row.OpeningImportRevisionId is { } opening ? Import(scope, opening) : null;
        var result = await CompareAsync(scope, review.Book, review.Periods, review.Period,
            review.Policy, current, prior, ct).ConfigureAwait(false);
        var local = result.Comparison.LedgerActivity.ToLookup(l => l.JournalId);
        var balanced = result.Comparison.IsReconciled && result.LedgerRevision == review.Row.LedgerRevision
            && result.Comparison.BalanceBasis == review.Row.Comparison!.BalanceBasis
            && package.Documents.All(doc => Digest(local[doc.JournalId].OrderBy(l => l.LineId)) == Digest(doc.Lines));
        var status = balanced && journals.All(j => j.Status == "Verified") ? "Verified" : "ReviewRequired";
        var updated = package with
        {
            Verification = new(request.ImportRevisionId, status, actor, DateTimeOffset.UtcNow, journals, balanced,
                result.LedgerRevision, review.Policy.PolicyId, review.Row.OpeningImportRevisionId)
        };
        await store.RetainAsync(Exports, rows, updated.PackageId, updated, Options, ct).ConfigureAwait(false);
        return updated;
    }

    public IReadOnlyList<ExternalGlVerificationDto> VerificationHistory(ExternalGlReviewScope scope, string id)
    {
        _ = RequireTransfer(Read<ExternalGlReviewExportDto>(Exports), scope, id);
        return store.History<ExternalGlReviewExportDto>(Exports, key => key == id, Options)
            .Where(r => ScopeKey(r.Value.Scope) == ScopeKey(scope) && r.Value.Verification is not null)
            .Select(r => r.Value.Verification!).ToArray();
    }
}
