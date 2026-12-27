using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.Storage.Ledger;
using Meridian.Storage.SecurityMaster;
using Npgsql;

namespace Meridian.Application.SecurityMaster;

/// <summary>
/// Each selected line is still an independent creation revision. Only the server-side planner
/// can admit a line. Repeating a request reuses its retained file and original line numbers.
/// </summary>
public sealed partial class SecurityMasterImportBatchService(
    PostgresSecurityMasterRevisionStore revisions,
    SecurityMasterImportPlanner planner,
    SecurityMasterWorkbenchCommandService workbench,
    IOperationsContinuityWorkflowService workflows,
    ILedgerJournalStore ledger,
    ISecurityMasterCreateValidator validator,
    ISecurityMasterStore store,
    ISecurityMasterImpactScopeAccessor scopeAccessor)
{
    public async Task<SecurityRateRepairScopeDto> GetAccountingScopeAsync(Guid workflowId, CancellationToken ct)
    {
        var source = await workflows.GetAsync(workflowId, ct).ConfigureAwait(false);
        if (workflowId == Guid.Empty || source is not { Purpose: OperationsWorkflowPurposeDto.Close, LedgerBookId: { } bookId }
            || source.WorkflowId != workflowId || source.FundAccountId == Guid.Empty)
            throw new ArgumentException("Select an existing close workflow with an account and book.");
        var book = await ledger.GetLedgerBookAsync(bookId, ct).ConfigureAwait(false);
        if (book is null || string.IsNullOrWhiteSpace(book.FundProfileId)
            || !Guid.TryParse(source.PeriodId, out var period)
            || (await ledger.GetPeriodAsync(period, ct).ConfigureAwait(false))?.LedgerBookId != bookId)
            throw new ArgumentException("A current account, book and accounting period are required.");
        return new(source.FundAccountId, bookId, book.FundProfileId, source.PeriodId);
    }

    public async Task<SecurityImportStageResult> StageAsync(StartSecurityImportRequest request,
        SecurityRateRepairScopeDto authorizedScope, SecurityRateRepairActor actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var scope = Scope(actor, modify: true);
        if (request.BatchId == Guid.Empty || request.SourceWorkflowId == Guid.Empty || request.BatchId == request.SourceWorkflowId
            || request.EligibleRows is not { Length: >= 1 and <= 500 } || request.EligibleRows.Any(row => row < 1)
            || request.EligibleRows.Distinct().Count() != request.EligibleRows.Length
            || string.IsNullOrWhiteSpace(request.FileContent) || request.FileContent.Length > 10 * 1024 * 1024
            || string.IsNullOrWhiteSpace(request.FileExtension))
            throw new ArgumentException("Select between 1 and 500 distinct new rows from a reviewed CSV or JSON file.");
        var extension = SecurityMasterImportService.NormalizeFileExtension(request.FileExtension);
        if (extension is not (".csv" or ".json"))
            throw new ArgumentException("Select a CSV or JSON file.");
        var accounting = await GetAccountingScopeAsync(request.SourceWorkflowId, ct).ConfigureAwait(false);
        if (authorizedScope != accounting)
            throw new SecurityImportConflictException("The selected accounting scope changed. Refresh before staging.");
        var manifest = await revisions.RetainImportAsync(new(request.BatchId, request.SourceWorkflowId,
            accounting, actor.Actor, Sha256Digest.ComputeUtf8(request.FileContent), extension,
            request.EligibleRows.Order().ToArray()), scope, ct).ConfigureAwait(false);
        var staged = (await revisions.ListImportAsync(request.BatchId, scope, ct).ConfigureAwait(false))
            .ToDictionary(r => r.ImportMember!.SourceRowNumber);
        var checks = new OpenCreationChecks();
        var plan = await planner.PlanWithSourceAsync(request.FileContent, extension, actor.Actor, async (security, row, token) =>
        {
            if (!manifest.Rows.Contains(row.SourceRowNumber))
                return null;
            if (staged.TryGetValue(row.SourceRowNumber, out var existing))
            {
                manifest.Check(existing);
                return existing.RevisionId;
            }
            if (!row.BatchEligible)
                throw new ArgumentException("Review validation warnings individually before staging this row.");
            var member = new SecurityImportMember(manifest.BatchId, row.SourceRowNumber, Guid.NewGuid())
            {
                Advisories = SecurityImportValidation.Advisories(row.Issues)
            };
            try
            {
                var draft = await workbench.ProposeCreationCoreAsync(new(security, member.EvidenceId,
                    $"Reviewed {extension} import, source row {member.SourceRowNumber}.", actor.Actor, accounting.FundProfileId),
                    member, token, checks).ConfigureAwait(false);
                return draft.RevisionId;
            }
            catch (PostgresException error) when (error is
            {
                SqlState: PostgresErrorCodes.UniqueViolation,
                ConstraintName: "ux_security_master_import_row"
            })
            {
                throw new ArgumentException("This row was already staged. Reload the batch to see the existing draft.", error);
            }
        }, ct).ConfigureAwait(false);
        return new(plan, await GetAsync(request.BatchId, actor, ct).ConfigureAwait(false));
    }

    public async Task<string> GetFundProfileIdAsync(Guid batchId, SecurityRateRepairActor actor, CancellationToken ct)
        => (await ManifestAsync(batchId, Scope(actor, modify: false), ct).ConfigureAwait(false)).Accounting.FundProfileId;

    public async Task<SecurityImportReview> GetAsync(Guid batchId, SecurityRateRepairActor actor, CancellationToken ct = default)
    {
        var scope = Scope(actor, modify: false);
        var manifest = await ManifestAsync(batchId, scope, ct).ConfigureAwait(false);
        return Review(manifest, await revisions.ListImportAsync(batchId, scope, ct).ConfigureAwait(false));
    }

    private async Task<SecurityImportManifest> ManifestAsync(Guid batchId, SecurityMasterImpactScope scope, CancellationToken ct)
        => await revisions.GetImportAsync(batchId, scope, ct).ConfigureAwait(false) ?? throw new KeyNotFoundException();

    private SecurityMasterImpactScope Scope(SecurityRateRepairActor actor, bool modify)
    {
        var scope = scopeAccessor.GetRequired();
        if (string.IsNullOrWhiteSpace(actor.Actor) || string.IsNullOrWhiteSpace(actor.TenantId)
            || actor.TenantId != scope.TenantId || actor.CompanyId != scope.CompanyId || modify && !actor.CanModify)
            throw new UnauthorizedAccessException();
        return scope;
    }

    private static SecurityImportReview Review(SecurityImportManifest manifest, IReadOnlyList<SecurityMasterRevisionRecord> records)
    {
        if (records.Count > 500)
            throw new SecurityImportConflictException("The retained import exceeds its review limit.");
        var rows = records.Select(r => new SecurityImportReviewRow(r.ImportMember!.SourceRowNumber, r.RevisionId,
            r.ImportMember.WorkflowId, r.State.ToString(), r.Actor, r.UpdatedAt, manifest.Check(r).Security, r.ImportMember.Advisories)).ToArray();
        var review = new SecurityImportReview(manifest.BatchId, manifest.Maker, manifest.FileSha256, manifest.Accounting,
            string.Empty, manifest.Rows.Except(rows.Select(row => row.SourceRowNumber)).ToArray(), rows);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(review, SecurityImportReviewJsonContext.Default.SecurityImportReview);
        return review with { ReviewSha256 = Sha256Digest.Compute(bytes) };
    }
}
