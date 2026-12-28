using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.Tenancy;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.AccountingClose;
using Meridian.Contracts.Integrity;
using Meridian.Storage.Ledger;
using System.Text.Json;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Resolves authoritative report-pack readiness for an Operations Continuity workflow.
/// </summary>
public interface IOperationsReportPackAuthority
{
    Task<OperationsReportPackReadinessDto> ResolveAsync(
        OperationsContinuityWorkflowDto workflow, string? packageId,
        string tenantId, string companyId, CancellationToken ct = default);
}

/// <summary>Resolves pre-close report support from retained packages, never a caller readiness flag.</summary>
public sealed class OperationsReportPackAuthority(
    IAccountingReportPackageService? packages = null,
    ILedgerBookService? books = null,
    IFundProfileTenancyRegistry? ownership = null,
    ILedgerJournalStore? journals = null,
    ICloseReadinessSubjectSource? subjects = null) : IOperationsReportPackAuthority
{
    private const string RevisionSource = "accounting-report-package-revision";

    internal static bool CoversWholeBook(LedgerBookDto book, LedgerDimensionSetDto dimensions)
    {
        if (!CloseBookOwnership.IsShared(book))
            return true;

        // A member account, individual strategy, or other narrower filter cannot attest the shared ledger.
        if (dimensions.ExternalGlDimensions.Count != 0 ||
            dimensions.FundId is { } fund && fund != book.FundProfileId ||
            dimensions.BookId is { } id && (!Guid.TryParse(id, out var key) || key != book.LedgerBookId))
            return false;
        if (dimensions.EntityId is { } entity && (book.FundStructureNodeKind != FundStructureNodeKindDto.Entity ||
            !Guid.TryParse(entity, out var entityId) || entityId != book.FundStructureNodeId))
            return false;
        if (dimensions.SleeveId is { } sleeve && (book.FundStructureNodeKind != FundStructureNodeKindDto.Sleeve ||
            !Guid.TryParse(sleeve, out var sleeveId) || sleeveId != book.FundStructureNodeId))
            return false;
        return dimensions == new LedgerDimensionSetDto(FundId: dimensions.FundId, BookId: dimensions.BookId,
            EntityId: dimensions.EntityId, SleeveId: dimensions.SleeveId, ExternalGlDimensions: dimensions.ExternalGlDimensions);
    }

    public static bool MatchesRetainedRevision(OperationsReportPackReadinessDto retained,
        OperationsReportPackReadinessDto current)
        => GetMatchedRevision(retained, current) is not null;

    internal static string? GetMatchedRevision(OperationsReportPackReadinessDto retained,
        OperationsReportPackReadinessDto current)
    {
        if (!retained.IsReady || !current.IsReady || string.IsNullOrWhiteSpace(current.ReportPackId)
            || retained.ReportPackId != current.ReportPackId)
            return null;
        var actual = current.EvidenceLinks.Where(link => link.Source == RevisionSource).ToArray();
        var reviewed = retained.EvidenceLinks.Where(link => link.Source == RevisionSource).ToArray();
        return actual.Length == 1 && reviewed.Length == 1 && !string.IsNullOrWhiteSpace(actual[0].EvidenceId)
            && actual[0].EvidenceId == reviewed[0].EvidenceId ? actual[0].EvidenceId : null;
    }

    public async Task<OperationsReportPackReadinessDto> ResolveAsync(
        OperationsContinuityWorkflowDto workflow, string? packageId,
        string tenantId, string companyId, CancellationToken ct = default)
    {
        static OperationsReportPackReadinessDto Block(string message) => new(false, null, message, []);
        ct.ThrowIfCancellationRequested();
        // Seeded and setup-only hosts can render the workstation before a durable ledger is
        // configured. Composition stays available, but none of its missing sources can attest
        // report readiness or allow the publication guard to close a period.
        if (packages is null || books is null || ownership is null || journals is null)
            return Block("The retained report-package or canonical ledger authority is unavailable.");
        if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(companyId)
            || string.IsNullOrWhiteSpace(packageId) || workflow.LedgerBookId is not { } bookId)
            return Block("Select a retained report package for the exact authenticated account, book, and period.");
        var book = await books.GetBookAsync(bookId, ct).ConfigureAwait(false);
        if (book is null || book.LedgerBookId != bookId)
            return Block("The selected ledger book does not belong to the workflow account.");
        var owner = await ownership.ResolveAsync(book.FundProfileId, ct).ConfigureAwait(false);
        if (owner is null || !owner.IsHeldBy(tenantId)
            || !string.Equals(owner.CompanyId, companyId, StringComparison.Ordinal))
            return Block("The retained report package belongs to another tenant or company.");
        var periods = await books.ListPeriodsAsync(new LedgerPeriodQuery(LedgerBookId: bookId), ct).ConfigureAwait(false);
        var period = LedgerPeriodCloseControl.ResolvePeriod(periods, bookId, workflow.PeriodId);
        if (period is null || !await CloseBookOwnership.IncludesAsync(book, period, workflow.FundAccountId,
                subjects as ISharedBookCloseSource, ct).ConfigureAwait(false))
            return Block("The report support cannot resolve one canonical ledger period and workflow account.");
        var periodId = period.PeriodId;
        // The workflow and retained report may use different keys for the same period.
        // Read one scoped snapshot and require an unambiguous package and period on both sides.
        var retained = await packages.ListPackagesAsync(book.FundProfileId, null,
            bookId, tenantId: tenantId, companyId: companyId, ct: ct).ConfigureAwait(false);
        var matches = retained.Where(package => package.FinancialStatements.PackageId == packageId).ToArray();
        if (matches.Length != 1)
            return Block("The selected report package is missing or ambiguous in the retained accounting authority.");
        var selected = matches[0];
        var statement = selected.FinancialStatements;
        if (selected.TenantId != tenantId || selected.CompanyId != companyId
            || statement.FundProfileId != book.FundProfileId || statement.LedgerBookId != bookId
            || LedgerPeriodCloseControl.ResolvePeriod(periods, bookId, statement.PeriodId)?.PeriodId != periodId
            || !CoversWholeBook(book, statement.Dimensions)
            || (selected.CloseWorkflowId.HasValue && selected.CloseWorkflowId != workflow.WorkflowId)
            || (statement.Dimensions.AccountId is { Length: > 0 } accountId
                && !string.Equals(accountId, workflow.FundAccountId.ToString("D"), StringComparison.OrdinalIgnoreCase)))
            return Block("The retained report package does not match the selected workflow scope.");
        // Final certification is an output of the hard close. Requiring it here would create
        // a circular prerequisite; pre-close support must already be retained and reviewable.
        if (selected.Certification.State is not (AccountingCertificationStateDto.ReadyForReview
                or AccountingCertificationStateDto.Certified)
            || statement.CertificationState != selected.Certification.State
            || selected.ValidationIssues.Any(issue => issue.Severity == AccountingConfigurationValidationSeverityDto.Critical)
            || selected.Certification.EvidenceLinks.Count == 0 || statement.EvidenceLinks.Count == 0)
            return Block("The retained report package has missing evidence or unresolved validation issues.");
        var prerequisiteChange = workflow.Timeline
            .Where(entry => entry.EventType is "broker-imported" or "broker-transactions-normalized"
                or "security-master-resolved" or "ledger-posted" or "reconciliation-run"
                or "reconciliation-break-resolved" or "reconciliation-break-waived"
                or "reconciliation-break-superseded" or "workflow-reopened")
            .Select(entry => entry.OccurredAtUtc).DefaultIfEmpty(DateTimeOffset.MinValue).Max();
        if (selected.Certification.RecordedAtUtc < prerequisiteChange
            || selected.Certification.RecordedAtUtc > DateTimeOffset.UtcNow.AddMinutes(1))
            return Block("Rebuild the retained report support after the latest reconciliation or ledger change.");

        // A manual or automated ledger posting need not create an Operations audit event.
        // Resolve the canonical period and include the actual scoped journal, so those changes
        // also invalidate report review. Period status is deliberately excluded: the hard-close
        // transition follows this check and must not invalidate its own pre-close evidence.
        var records = (await journals.QueryAsync(new LedgerJournalEntryQuery(
            LedgerBookId: bookId, PeriodId: periodId), ct).ConfigureAwait(false))
            .OrderBy(record => record.GlobalSequence).ThenBy(record => record.Entry.JournalEntryId).ToArray();
        if (records.Any(record => record.PeriodId != periodId || record.AccountingBasis != book.AccountingBasis))
            return Block("The canonical journal returned evidence outside the selected period or accounting basis.");
        if (records.Any(record => record.CreatedAt > selected.Certification.RecordedAtUtc))
            return Block("Rebuild retained report support after the latest canonical ledger posting.");
        var revisionHash = Sha256Digest.Compute(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Package = selected,
            LedgerBookId = bookId,
            PeriodId = periodId,
            Journal = records
        }));
        return new(true, statement.PackageId, null,
            [new OperationsEvidenceLinkDto(statement.PackageId,
                $"Retained report support: {selected.Certification.CertificationId}", null,
                "accounting-report-pack", selected.Certification.RecordedAtUtc),
             new OperationsEvidenceLinkDto($"accounting-report-package-revision:{revisionHash}",
                "Retained accounting report package content revision", null,
                RevisionSource, selected.Certification.RecordedAtUtc)]);
    }
}
