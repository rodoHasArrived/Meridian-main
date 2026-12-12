namespace Meridian.Contracts.DirectLending;

/// <summary>Server-derived observation. No field in this view grants permission to apply.</summary>
public sealed record ServicerRemittanceIdentityDto(
    string Disposition,
    string? EventKey,
    string AttributionHash,
    string ReportedHash,
    Guid? OwnerId = null,
    long Revision = 0,
    Guid? ReviewId = null,
    long ExpectedVersion = 0,
    Guid? AttemptId = null,
    string? PriorEvidenceRoute = null,
    IReadOnlyList<string>? Differences = null,
    string? NextAction = null);

public sealed record ServicerRemittanceReviewRequestDto(
    string Decision,
    long ExpectedVersion,
    string Evidence,
    string Note,
    Guid? LinkOwnerId = null);

public sealed record ServicerRemittanceReviewDto(
    Guid ReviewId,
    long ExpectedVersion,
    string Status,
    ServicerStatementRowDto Proposed,
    ServicerStatementRowDto? Prior,
    string? Decision = null,
    string? Actor = null,
    DateTimeOffset? DecidedAt = null,
    string? Evidence = null,
    string? Note = null,
    string? SourceBindingId = null,
    string? SourceAccountId = null,
    Guid? LinkedOwnerId = null);
