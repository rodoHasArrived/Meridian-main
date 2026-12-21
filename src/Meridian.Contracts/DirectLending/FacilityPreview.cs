namespace Meridian.Contracts.DirectLending;

/// <summary>Immutable reference projection. LoanId links servicing, SecurityId links approved reference data.</summary>
public sealed record FacilityReference(
    Guid LoanId, Guid? SecurityId, BorrowerInfoDto Borrower, string Currency,
    int Version, string TermsHash, decimal CommittedLimit, DateOnly AvailableFrom,
    DateOnly AvailableThrough, decimal AnnualUnusedFeeRate, int FeeDayBasis);

/// <summary>A hypothetical replacement of the selected version, never a servicing command.</summary>
public sealed record FacilityDraft(
    int ExpectedVersion, string ExpectedTermsHash, decimal CommittedLimit,
    DateOnly AvailableFrom, DateOnly AvailableThrough, decimal AnnualUnusedFeeRate, string Reason);

public sealed record FacilityPreviewRequest(DateOnly AsOf, DateTimeOffset? KnownAt = null, FacilityDraft? Draft = null);

public sealed record FacilityPreview(
    FacilityReference Reference, DateOnly AsOf, DateTimeOffset KnownAt, string? DraftReason,
    decimal Cancelled, decimal FundedPrincipal, decimal UnusedCommitment,
    decimal AvailableToDraw, decimal DailyCommitmentFee, IReadOnlyList<Guid> SourceEventIds);

/// <summary>Version 1 servicing payloads carried by LoanEventLineageDto. Amounts inherit the loan currency.</summary>
public sealed record CommitmentCancellation(Guid LoanId, decimal Amount);
public sealed record FacilityAmountCorrection(Guid LoanId, Guid ReplacesEventId, decimal Amount);
