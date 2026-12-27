using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Shared.Services;

namespace Meridian.Ui.Shared.Endpoints;

/// <summary>
/// Security Master DTO mapping helpers for the workstation API surface: maps security
/// summary/detail records to workstation DTOs, identity drill-in, and economic-definition
/// summaries, plus asset-class sub-type derivation. Split out of the WorkstationEndpoints
/// core partial.
/// </summary>
internal static partial class SecurityMasterWorkstationEndpoints
{
    private static SecurityMasterWorkstationDto MapToWorkstationSecurity(SecuritySummaryDto summary)
        => new(
            SecurityId: summary.SecurityId,
            DisplayName: summary.DisplayName,
            Status: summary.Status,
            Classification: new SecurityClassificationSummaryDto(
                AssetClass: summary.AssetClass,
                SubType: DeriveSubType(summary.AssetClass),
                PrimaryIdentifierKind: null,
                PrimaryIdentifierValue: summary.PrimaryIdentifier,
                MatchedIdentifierKind: null,
                MatchedIdentifierValue: null,
                MatchedProvider: null),
            EconomicDefinition: new SecurityEconomicDefinitionSummaryDto(
                Currency: summary.Currency,
                Version: summary.Version,
                EffectiveFrom: null,
                EffectiveTo: null));

    private static SecurityMasterWorkstationDto MapToWorkstationSecurity(SecurityDetailDto detail)
    {
        var primaryIdentifier = detail.Identifiers
            .FirstOrDefault(static identifier => identifier.IsPrimary)
            ?? detail.Identifiers.FirstOrDefault();

        return new SecurityMasterWorkstationDto(
            SecurityId: detail.SecurityId,
            DisplayName: detail.DisplayName,
            Status: detail.Status,
            Classification: new SecurityClassificationSummaryDto(
                AssetClass: detail.AssetClass,
                SubType: DeriveSubType(detail.AssetClass),
                PrimaryIdentifierKind: primaryIdentifier?.Kind.ToString(),
                PrimaryIdentifierValue: primaryIdentifier?.Value,
                MatchedIdentifierKind: null,
                MatchedIdentifierValue: null,
                MatchedProvider: null),
            EconomicDefinition: new SecurityEconomicDefinitionSummaryDto(
                Currency: detail.Currency,
                Version: detail.Version,
                EffectiveFrom: detail.EffectiveFrom,
                EffectiveTo: detail.EffectiveTo));
    }

    private static SecurityIdentityDrillInDto MapToIdentityDrillIn(SecurityDetailDto detail)
        => new(
            SecurityId: detail.SecurityId,
            DisplayName: detail.DisplayName,
            AssetClass: detail.AssetClass,
            Status: detail.Status,
            Version: detail.Version,
            EffectiveFrom: detail.EffectiveFrom,
            EffectiveTo: detail.EffectiveTo,
            Identifiers: detail.Identifiers,
            Aliases: detail.Aliases);

    private static SecurityEconomicDefinitionSummaryDto MapToEconomicDefinitionSummary(SecurityEconomicDefinitionRecord record)
        => new(
            Currency: record.Currency,
            Version: record.Version,
            EffectiveFrom: record.EffectiveFrom,
            EffectiveTo: record.EffectiveTo,
            SubType: record.SubType,
            AssetFamily: record.AssetFamily,
            IssuerType: record.IssuerType,
            RiskCountry: record.RiskCountry,
            TypeName: record.TypeName);

    /// <summary>
    /// Derives the most specific sub-type available from the asset-class string without requiring
    /// a full aggregate rebuild. Delegates to the single table in
    /// <see cref="SecurityMasterSecurityReferenceLookup.DeriveSubType"/> so the two workstation
    /// read models cannot drift apart.
    /// </summary>
    internal static string? DeriveSubType(string? assetClass)
        => SecurityMasterSecurityReferenceLookup.DeriveSubType(assetClass);
}
