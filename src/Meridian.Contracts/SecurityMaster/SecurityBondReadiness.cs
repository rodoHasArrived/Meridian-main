using System.Text.Json.Serialization;

namespace Meridian.Contracts.SecurityMaster;

/// <summary>
/// Calculation prerequisites for one governing revision at two cutoffs. No account, holding,
/// recognition, posting, close or execution authority is conferred by this read.
/// </summary>
public sealed record SecurityBondReadinessDto(
    Guid SecurityId,
    long? SecurityVersion,
    DateTimeOffset AsOf,
    DateTimeOffset KnownAt,
    string? FundProfileId,
    string? CouponKind,
    DateTimeOffset? TermsValidFrom,
    DateTimeOffset? TermsRecordedAt,
    IReadOnlyList<SecurityBondWorkflowAssessmentDto> Workflows);

[JsonConverter(typeof(JsonStringEnumConverter<SecurityBondWorkflow>))]
public enum SecurityBondWorkflow { ContractualIncomeProjection, QuotedValuation }

[JsonConverter(typeof(JsonStringEnumConverter<SecurityBondReadinessStatus>))]
public enum SecurityBondReadinessStatus { Ready, Blocked, Unavailable, Unsupported }

/// <summary>One workflow's decision. EvidenceAsOf dates the source assignment or price observation.</summary>
public sealed record SecurityBondWorkflowAssessmentDto(
    SecurityBondWorkflow Workflow,
    SecurityBondReadinessStatus Status,
    string Code,
    string Reason,
    DateTimeOffset? EvidenceAsOf = null,
    string? ModelVersion = null);
