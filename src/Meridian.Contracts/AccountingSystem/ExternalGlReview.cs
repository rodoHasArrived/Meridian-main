using Meridian.Contracts.Ledger;

namespace Meridian.Contracts.AccountingSystem;

/// <summary>Tenant and company come from the authenticated workstation session.</summary>
public sealed record ExternalGlReviewScope(string ProviderId, string FundProfileId, Guid LedgerBookId,
    string TenantId, string CompanyId);

/// <summary>The provider's import ID can repeat across pulls. RevisionId identifies immutable evidence.</summary>
public sealed record ExternalGlReviewRevisionDto(string Kind, string RevisionId, int Sequence, string RecordId,
    DateTimeOffset RecordedAtUtc, string Status, string? ConnectionId, DateOnly? PeriodStart, DateOnly? PeriodEnd,
    string? ContentHash, string? Actor);

public sealed record ExternalGlReviewEvidenceDto(ExternalGlReviewRevisionDto Revision,
    AccountingSystemImportDetailDto? Import = null, ExternalGlMappingProfileDto? Mapping = null,
    ExternalGlExportPackageDto? Export = null, IReadOnlyList<string>? MappingEvidence = null);

public sealed record ExternalGlReviewHistoryDto(IReadOnlyList<ExternalGlReviewRevisionDto> Revisions,
    int Total, int Offset, int Limit);
