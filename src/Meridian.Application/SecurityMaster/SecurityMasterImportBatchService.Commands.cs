using Meridian.Contracts.Integrity;
using Meridian.Contracts.Workstation;

namespace Meridian.Application.SecurityMaster;

public sealed partial class SecurityMasterImportBatchService
{
    public async Task<SecurityImportReview> ExecuteAsync(Guid batchId, string command,
        ReviewSecurityImportRequest request, SecurityRateRepairActor actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var scope = Scope(actor, modify: true);
        var manifest = await ManifestAsync(batchId, scope, ct).ConfigureAwait(false);
        var expected = command switch
        {
            "submit" => SecurityMasterRevisionStateDto.Draft,
            "approve" => SecurityMasterRevisionStateDto.Submitted,
            "publish" => SecurityMasterRevisionStateDto.Approved,
            _ => throw new ArgumentException("Unknown import review action.")
        };
        if (!Sha256Digest.IsCanonical(request.ExpectedReviewSha256) || request.Reviewer?.Length > 128
            || command != "publish" && (string.IsNullOrWhiteSpace(request.Rationale) || request.Rationale.Length > 4000))
            throw new ArgumentException("Review the retained file and give a reason before continuing.");
        if (command == "submit" && (manifest.Maker != actor.Actor || string.IsNullOrWhiteSpace(request.Reviewer)
            || string.Equals(request.Reviewer.Trim(), actor.Actor.Trim(), StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("The maker must submit the import to an independent reviewer.");
        if (command == "approve" && string.Equals(manifest.Maker.Trim(), actor.Actor.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The import maker cannot approve their own rows.");
        await manifest.CheckBookAsync(ledger, ct).ConfigureAwait(false);
        var records = await revisions.ListImportAsync(batchId, scope, ct).ConfigureAwait(false);
        if (Review(manifest, records).ReviewSha256 != request.ExpectedReviewSha256)
            throw new SecurityImportConflictException("This import changed since review. Refresh and review the current rows.");
        var errors = new Dictionary<Guid, string>();
        foreach (var revision in records.Where(r => r.State == expected))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await ExecuteRowAsync(manifest, revision, command, request, actor.Actor, ct).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not (OperationCanceledException or UnauthorizedAccessException))
            {
                errors[revision.RevisionId] = error switch
                {
                    ArgumentException or SecurityImportConflictException or SecurityMasterRevisionStateException => error.Message,
                    _ => "Action interrupted. Check this row's retained state and retry or review it individually."
                };
            }
        }
        var refreshed = await GetAsync(batchId, actor, ct).ConfigureAwait(false);
        return refreshed with
        {
            Rows = refreshed.Rows.Select(row => row with { Error = errors.GetValueOrDefault(row.RevisionId) }).ToArray()
        };
    }

    private async Task ExecuteRowAsync(SecurityImportManifest manifest, SecurityMasterRevisionRecord revision,
        string command, ReviewSecurityImportRequest request, string actor, CancellationToken ct)
    {
        var payload = manifest.Check(revision);
        var member = revision.ImportMember!;
        var security = payload.Security;
        if (command != "publish")
            await SecurityImportValidation.EnsureEligibleAsync(store, validator, security, member, ct).ConfigureAwait(false);
        var reference = $"security-master-revision:{revision.RevisionId:D}";
        if (command == "submit")
        {
            var started = await workflows.StartSecurityMasterRevisionWorkflowAsync(member.WorkflowId, revision.RevisionId, actor, ct)
                .ConfigureAwait(false);
            if (!started.Success || started.Workflow is null)
                throw new ArgumentException(started.ErrorMessage ?? "The approval workflow could not start.");
            await workbench.SubmitForApprovalAsync(new(security.SecurityId, revision.RevisionId, actor, request.Rationale,
                manifest.Accounting.FundProfileId, member.WorkflowId, started.Workflow.Version, request.Reviewer!.Trim(), reference),
                ct).ConfigureAwait(false);
        }
        else if (command == "approve")
        {
            var workflow = await workflows.GetAsync(member.WorkflowId, ct).ConfigureAwait(false);
            var assigned = workflow?.Approvals.LastOrDefault(a => a.Status is OperationsApprovalStateDto.Submitted
                or OperationsApprovalStateDto.ReviewerAssigned or OperationsApprovalStateDto.Approved)?.Reviewer;
            if (workflow is null || !string.Equals(assigned?.Trim(), actor.Trim(), StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Only the assigned reviewer can approve this row.");
            await workbench.ApproveRevisionAsync(new(security.SecurityId, revision.RevisionId, member.WorkflowId,
                workflow.Version, actor, actor, request.Rationale, reference), ct).ConfigureAwait(false);
        }
        else
        {
            await workbench.PublishRevisionAsync(new(security.SecurityId, revision.RevisionId, actor, revision.Actor), ct)
                .ConfigureAwait(false);
        }
    }
}
