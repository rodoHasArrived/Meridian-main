using System.Text.Json.Serialization;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.OperationsContinuity;
using Meridian.Storage.Ledger;

namespace Meridian.Application.SecurityMaster;

/// <summary>Only the planner can bind a creation draft to a retained import and a dedicated approval workflow.</summary>
public sealed record SecurityImportMember(Guid BatchId, int SourceRowNumber, Guid WorkflowId)
{
    public string[] Advisories { get; init; } = [];
    internal string EvidenceId => $"security-import:{BatchId:D}:{SourceRowNumber}";
}

internal sealed record SecurityImportManifest(Guid BatchId, Guid SourceWorkflowId, SecurityRateRepairScopeDto Accounting,
    string Maker, string FileSha256, string FileExtension, int[] Rows)
{
    internal SecurityMasterSecurityCreationPayload Check(SecurityMasterRevisionRecord revision)
    {
        if (revision.ImportMember is not { } member || member.BatchId != BatchId
            || member.WorkflowId == Guid.Empty || member.WorkflowId == SourceWorkflowId
            || revision.WorkflowId is { } workflowId && workflowId != member.WorkflowId
            || !Rows.Contains(member.SourceRowNumber) || revision.RepairBatchId is not null
            || !SecurityMasterSecurityCreation.IsCreationRevision(revision) || !revision.FieldValueRecorded
            || string.IsNullOrWhiteSpace(Maker) || revision.DraftedBy != Maker || revision.FundProfileId != Accounting.FundProfileId
            || !Sha256Digest.IsCanonical(FileSha256))
            throw new SecurityImportConflictException("The revision does not match the retained import.");
        var payload = SecurityMasterSecurityCreation.Parse(revision.RevisionId, revision.FieldValue);
        if (payload.Security.SecurityId != revision.SecurityId || payload.ProposedBy != Maker
            || payload.EvidenceReference != member.EvidenceId || payload.Security.UpdatedBy != Maker)
            throw new SecurityImportConflictException("The proposed security differs from the import evidence.");
        return payload;
    }

    internal async Task CheckBookAsync(ILedgerJournalStore ledger, CancellationToken ct)
    {
        var book = await ledger.GetLedgerBookAsync(Accounting.LedgerBookId, ct).ConfigureAwait(false);
        if (Accounting.FundAccountId == Guid.Empty || string.IsNullOrWhiteSpace(Accounting.FundProfileId)
            || book?.FundProfileId != Accounting.FundProfileId || !Guid.TryParse(Accounting.PeriodId, out var periodId)
            || (await ledger.GetPeriodAsync(periodId, ct).ConfigureAwait(false))?.LedgerBookId != Accounting.LedgerBookId)
            throw new SecurityImportConflictException("The import requires a verified account, fund, book and accounting period.");
    }

    internal SecurityMasterRevisionWorkflowAuthority Authority(SecurityMasterRevisionRecord revision)
    {
        Check(revision);
        var member = revision.ImportMember!;
        return new(member.WorkflowId, revision.RevisionId, Accounting.FundAccountId, Accounting.LedgerBookId,
            Accounting.PeriodId, Maker, member.EvidenceId, FileSha256);
    }
}

public sealed record StartSecurityImportRequest(Guid BatchId, Guid SourceWorkflowId,
    string FileContent, string FileExtension, int[] EligibleRows);
public sealed record ReviewSecurityImportRequest(string ExpectedReviewSha256, string Rationale, string? Reviewer = null);
public sealed record SecurityImportReviewRow(int SourceRowNumber, Guid RevisionId, Guid WorkflowId, string State,
    string Actor, DateTimeOffset ChangedAt, CreateSecurityRequest Security, string[] Advisories, string? Error = null);
public sealed record SecurityImportReview(Guid BatchId, string Maker, string FileSha256,
    SecurityRateRepairScopeDto Accounting, string ReviewSha256, int[] UnstagedRows, IReadOnlyList<SecurityImportReviewRow> Rows);
public sealed record SecurityImportStageResult(SecurityMasterImportPlan Plan, SecurityImportReview Review);
public sealed class SecurityImportConflictException(string message) : InvalidOperationException(message);

[JsonSourceGenerationOptions(UseStringEnumConverter = true)]
[JsonSerializable(typeof(SecurityImportReview))]
internal sealed partial class SecurityImportReviewJsonContext : JsonSerializerContext;
