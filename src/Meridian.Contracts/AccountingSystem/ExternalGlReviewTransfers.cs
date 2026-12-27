using System.Text.Json.Serialization;

namespace Meridian.Contracts.AccountingSystem;

public sealed record ExternalGlReviewExportRequestDto(
    string RunId, Guid PeriodId, IReadOnlyList<Guid> JournalIds, IReadOnlyList<string> EvidenceLinks);
public sealed record ExternalGlReviewExportApprovalDto(string PackageId, string ExpectedFileHash, string ApprovalReference);
public sealed record ExternalGlReviewVerificationRequestDto(string PackageId, string ImportRevisionId);

public sealed record ExternalGlReviewExportDto(
    string PackageId, ExternalGlReviewScope Scope, string RunId, Guid PeriodId, string PolicyId,
    string SourceRevisionId, string LedgerRevision, string Format, string Currency,
    string PreparedBy, DateTimeOffset PreparedAtUtc, IReadOnlyList<string> EvidenceLinks,
    IReadOnlyList<ExternalGlReviewDocumentDto> Documents, string FileHash,
    string? ApprovedBy = null, DateTimeOffset? ApprovedAtUtc = null, string? ApprovalReference = null,
    ExternalGlVerificationDto? Verification = null)
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    public decimal Debits => Documents.Sum(d => d.Lines.Sum(l => l.Debit));
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    public decimal Credits => Documents.Sum(d => d.Lines.Sum(l => l.Credit));
    public string Status => Verification?.Status ?? (ApprovedAtUtc.HasValue ? "Approved" : "PendingApproval");
}

public sealed record ExternalGlReviewDocumentDto(Guid JournalId, string Reference, DateOnly AccountingDate,
    IReadOnlyList<ExternalGlReviewLineDto> Lines);

public sealed record ExternalGlJournalVerificationDto(Guid JournalId, string Reference, string Status,
    IReadOnlyList<string> ProviderJournalIds, int ExpectedLines, int ObservedLines);

public sealed record ExternalGlVerificationDto(string ImportRevisionId, string Status, string VerifiedBy,
    DateTimeOffset VerifiedAtUtc, IReadOnlyList<ExternalGlJournalVerificationDto> Journals, bool TrialBalanceReconciled,
    string LedgerRevision, string PolicyId, string? OpeningImportRevisionId);
