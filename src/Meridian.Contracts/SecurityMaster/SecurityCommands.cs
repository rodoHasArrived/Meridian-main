using System.Text.Json;

namespace Meridian.Contracts.SecurityMaster;

public sealed record CreateSecurityRequest(
    Guid SecurityId,
    string AssetClass,
    JsonElement CommonTerms,
    JsonElement AssetSpecificTerms,
    IReadOnlyList<SecurityIdentifierDto> Identifiers,
    DateTimeOffset EffectiveFrom,
    string SourceSystem,
    string UpdatedBy,
    string? SourceRecordId,
    string? Reason);

public sealed record AmendSecurityTermsRequest(
    Guid SecurityId,
    long ExpectedVersion,
    JsonElement? CommonTerms,
    JsonElement? AssetSpecificTermsPatch,
    IReadOnlyList<SecurityIdentifierDto> IdentifiersToAdd,
    IReadOnlyList<SecurityIdentifierDto> IdentifiersToExpire,
    DateTimeOffset EffectiveFrom,
    string SourceSystem,
    string UpdatedBy,
    string? SourceRecordId,
    string? Reason);

public sealed record AmendConvertibleEquityTermsRequest(
    long ExpectedVersion,
    Guid UnderlyingSecurityId,
    decimal ConversionRatio,
    decimal? ConversionPrice,
    DateOnly? ConversionStartDate,
    DateOnly? ConversionEndDate,
    DateTimeOffset EffectiveFrom,
    string SourceSystem,
    string UpdatedBy,
    string? SourceRecordId,
    string? Reason);

public sealed record DeactivateSecurityRequest(
    Guid SecurityId,
    long ExpectedVersion,
    DateTimeOffset EffectiveTo,
    string SourceSystem,
    string UpdatedBy,
    string? SourceRecordId,
    string? Reason);

/// <summary>
/// Request for bulk importing securities via the HTTP API.
/// </summary>
public sealed record SecurityMasterImportRequest(
    string FileContent,
    string FileExtension);

public sealed record UpsertSecurityAliasRequest(
    Guid AliasId,
    Guid SecurityId,
    string AliasKind,
    string AliasValue,
    string? Provider,
    SecurityAliasScope Scope,
    string CreatedBy,
    DateTimeOffset ValidFrom,
    DateTimeOffset? ValidTo,
    string? Reason);

/// <summary>
/// Request to amend the preferred-equity-specific terms for an existing security.
/// </summary>
public sealed record AmendPreferredEquityTermsRequest(
    long ExpectedVersion,
    decimal? DividendRate,
    string? DividendType,
    decimal? RedemptionPrice,
    DateOnly? RedemptionDate,
    DateOnly? CallableDate,
    bool? ParticipatesInCommonDividends,
    decimal? AdditionalDividendThreshold,
    string? LiquidationPreferenceKind,
    decimal? LiquidationPreferenceMultiple,
    DateTimeOffset EffectiveFrom,
    string SourceSystem,
    string UpdatedBy,
    string? SourceRecordId,
    string? Reason)
{
    /// <summary>How the dividend rate is set: <c>Fixed</c> or <c>Floating</c>. Wins over <see cref="DividendType"/>.</summary>
    public string? DividendCalculation { get; init; }

    /// <summary>Whether missed dividends accumulate: <c>Cumulative</c> or <c>NonCumulative</c>. Wins over <see cref="DividendType"/>.</summary>
    public string? DividendAccumulation { get; init; }
}
