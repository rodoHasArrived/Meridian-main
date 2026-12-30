using System.Text.Json.Serialization;
using Meridian.Contracts.Ledger;

namespace Meridian.Contracts.AccountingSystem;

public sealed record ExternalGlAccountRuleDto(string MeridianAccount, string ExternalAccountId);

/// <summary>Review-only aggregation. Never grants permission to post or allocate back to a source account.</summary>
public sealed record ExternalGlPolicyDraftDto(
    string DisplayName, string ChartRevisionId, DateOnly EffectiveFrom, DateOnly EffectiveThrough,
    bool RequiredForClose, IReadOnlyList<ExternalGlAccountRuleDto> Accounts,
    IReadOnlyList<DimensionMappingProfileDto> Dimensions, string? SupersedesId = null,
    IReadOnlyList<ExternalGlGroupRequestDto>? Groups = null);

public sealed record ExternalGlGroupRequestDto(string ExternalAccountId, string ReportingPurpose);

/// <summary>All members must have the specified ledger type. No conversion, allocation or sign inversion.</summary>
public sealed record ExternalGlReconciliationGroupDto(string ExternalAccountId, string ReportingPurpose,
    string ProviderAccountType, string MeridianAccountType, string BalanceSign, string CurrencyTreatment,
    IReadOnlyList<string> Members);

public sealed record ExternalGlPolicyDto(
    string PolicyId, ExternalGlReviewScope Scope, string ConnectionId, DateOnly EffectiveFrom,
    DateOnly EffectiveThrough, bool RequiredForClose, string ChartRevisionId, string ChartHash,
    string Currency, AccountingBasisKindDto Basis, string AccountingPolicyId, string AccountingPolicyVersion,
    ExternalGlMappingProfileDto Profile, string PreparedBy, DateTimeOffset PreparedAtUtc,
    string? SupersedesId = null, string? CertifiedBy = null, DateTimeOffset? CertifiedAtUtc = null,
    string? ApprovalEvidence = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ExternalGlReconciliationGroupDto>? Groups = null);

public sealed record ExternalGlPolicyCertificationDto(string PolicyId, string ApprovalEvidence);
