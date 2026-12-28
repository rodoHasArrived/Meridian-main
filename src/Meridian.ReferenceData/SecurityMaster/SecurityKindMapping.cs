using System.Collections.Frozen;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.ReferenceData.SecurityMaster;

/// <summary>
/// Read-only bridge between <see cref="InstrumentType"/> (market-data layer) and the
/// F# <c>SecurityKind</c> asset-class strings (security master layer).
///
/// <para>
/// These two classification systems evolved independently: <see cref="InstrumentType"/> is
/// used by the data-collection pipeline and provider adapters, while the security master uses
/// F# discriminated-union asset-class names. The class-to-instrument direction is declared on
/// <see cref="SecurityAssetClassDescriptor.InstrumentTypes"/>; the reverse direction is
/// <see cref="InstrumentTypeDescriptor.SecurityMasterAssetClass"/>.
/// </para>
/// </summary>
public static class SecurityKindMapping
{
    private static readonly FrozenDictionary<string, string> CanonicalAssetClassLookup =
        SecurityAssetClassCatalog.AssetClasses
            .ToDictionary(static assetClass => assetClass, static assetClass => assetClass, StringComparer.OrdinalIgnoreCase)
            .ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, SecurityKindCompatibilityProfile> CompatibilityProfileByAssetClass =
        SecurityAssetClassCatalog.AssetClasses
            .Select(BuildAssetClassCompatibilityProfile)
            .ToDictionary(static profile => profile.AssetClass, StringComparer.OrdinalIgnoreCase)
            .ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Returns all <see cref="InstrumentType"/> values that correspond to the given
    /// security master <paramref name="assetClass"/> string.
    /// Returns an empty list when the asset class is not mapped to a market-data instrument type.
    /// </summary>
    public static IReadOnlyList<InstrumentType> ToInstrumentTypes(string assetClass) =>
        CanonicalAssetClassLookup.TryGetValue(assetClass, out var canonicalAssetClass)
            ? SecurityAssetClassCatalog.GetOrDefault(canonicalAssetClass).InstrumentTypes ?? Array.Empty<InstrumentType>()
            : Array.Empty<InstrumentType>();

    /// <summary>
    /// Returns contract-owned operational descriptors compatible with a security master asset class.
    /// Direct mappings are returned first; asset classes without a direct market-data mapping can still
    /// return descriptors whose compatibility list names the asset class.
    /// </summary>
    public static IReadOnlyList<InstrumentTypeDescriptor> ToInstrumentTypeDescriptors(string assetClass)
    {
        var directDescriptors = ToInstrumentTypes(assetClass)
            .Select(static instrumentType => InstrumentTypeDescriptorCatalog.Find(instrumentType))
            .Where(static descriptor => descriptor is not null)
            .Select(static descriptor => descriptor!)
            .ToArray();

        return directDescriptors.Length > 0
            ? directDescriptors
            : InstrumentTypeDescriptorCatalog.FindBySecurityMasterAssetClass(assetClass);
    }

    /// <summary>
    /// Returns the compatibility profile for a security master asset class.
    /// </summary>
    public static SecurityKindCompatibilityProfile? GetCompatibilityProfile(string assetClass)
    {
        if (!TryNormalizeAssetClass(assetClass, out var normalizedAssetClass))
        {
            return null;
        }

        return CompatibilityProfileByAssetClass.TryGetValue(normalizedAssetClass, out var profile)
            ? profile
            : null;
    }

    /// <summary>
    /// Normalizes an asset-class string to the canonical security master casing when it is known.
    /// </summary>
    public static bool TryNormalizeAssetClass(string assetClass, out string normalizedAssetClass)
    {
        if (string.IsNullOrWhiteSpace(assetClass))
        {
            normalizedAssetClass = string.Empty;
            return false;
        }

        if (CanonicalAssetClassLookup.TryGetValue(assetClass, out var canonicalAssetClass))
        {
            normalizedAssetClass = canonicalAssetClass;
            return true;
        }

        normalizedAssetClass = string.Empty;
        return false;
    }

    private static SecurityKindCompatibilityProfile BuildAssetClassCompatibilityProfile(string assetClass)
    {
        var instrumentTypes = ToInstrumentTypes(assetClass);
        var descriptors = ToInstrumentTypeDescriptors(assetClass);
        var descriptorNames = descriptors.Select(static descriptor => descriptor.DisplayName).ToArray();
        var compatibleAssetClasses = DistinctStrings(
            [assetClass],
            descriptors.SelectMany(static descriptor => descriptor.CompatibleSecurityMasterAssetClasses));
        var primaryInstrumentType = instrumentTypes.Count == 1 ? instrumentTypes[0] : (InstrumentType?)null;
        var summary = instrumentTypes.Count switch
        {
            0 when descriptorNames.Length > 0 =>
                $"No direct market-data InstrumentType mapping exists for {assetClass}; compatible descriptor evidence is available through {string.Join(", ", descriptorNames)}.",
            0 =>
                $"No direct market-data InstrumentType mapping exists for {assetClass}.",
            1 =>
                $"{assetClass} maps to {descriptorNames.FirstOrDefault() ?? instrumentTypes[0].ToString()} for provider routing and operations checks.",
            _ =>
                $"{assetClass} maps to {instrumentTypes.Count} instrument types: {string.Join(", ", descriptorNames)}."
        };

        // A class with no descriptor of its own borrows a related type's for routing (a Treasury bill
        // routes as a bond). Its required terms are its own schema's, not the lender's: a bill or
        // commercial paper record needs a maturity but no coupon.
        var hasOwnDescriptor = descriptors.Any(descriptor =>
            string.Equals(descriptor.SecurityMasterAssetClass, assetClass, StringComparison.OrdinalIgnoreCase));
        var requiredTerms = hasOwnDescriptor
            ? DistinctStrings(descriptors.SelectMany(static descriptor => descriptor.RequiredEconomicTerms))
            : SecurityAssetTermsSchema.Fields(assetClass)
                .Where(static field => field.Required)
                .Select(static field => field.Key)
                .ToArray();
        var paysNoCoupon = SecurityAssetClassCatalog.GetOrDefault(assetClass).PaysNoContractualCoupon;
        IReadOnlyList<string> WithoutUnpaidCoupons(IEnumerable<string> values)
            => DistinctStrings(paysNoCoupon
                ? values.Where(static value => !value.Contains("coupon", StringComparison.OrdinalIgnoreCase))
                : values);

        return new SecurityKindCompatibilityProfile(
            AssetClass: assetClass,
            InstrumentTypes: instrumentTypes,
            PrimaryInstrumentType: primaryInstrumentType,
            CompatibleSecurityMasterAssetClasses: compatibleAssetClasses,
            RequiredEconomicTerms: requiredTerms,
            ProviderCapabilities: DistinctStrings(descriptors.SelectMany(static descriptor => descriptor.ProviderCapabilities)),
            LifecycleEvents: WithoutUnpaidCoupons(descriptors.SelectMany(static descriptor => descriptor.LifecycleEvents)),
            ValidationRules: WithoutUnpaidCoupons(descriptors.SelectMany(static descriptor => descriptor.ValidationRules)),
            LedgerBehaviorHints: WithoutUnpaidCoupons(descriptors.SelectMany(static descriptor => descriptor.LedgerBehaviorHints)),
            RiskModelHints: DistinctStrings(descriptors.SelectMany(static descriptor => descriptor.RiskModelHints)),
            IsAmbiguous: instrumentTypes.Count != 1,
            Summary: summary);
    }

    private static IReadOnlyList<string> DistinctStrings(params IEnumerable<string>[] values) =>
        values
            .SelectMany(static value => value)
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Select(static value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
}

public sealed record SecurityKindCompatibilityProfile(
    string AssetClass,
    IReadOnlyList<InstrumentType> InstrumentTypes,
    InstrumentType? PrimaryInstrumentType,
    IReadOnlyList<string> CompatibleSecurityMasterAssetClasses,
    IReadOnlyList<string> RequiredEconomicTerms,
    IReadOnlyList<string> ProviderCapabilities,
    IReadOnlyList<string> LifecycleEvents,
    IReadOnlyList<string> ValidationRules,
    IReadOnlyList<string> LedgerBehaviorHints,
    IReadOnlyList<string> RiskModelHints,
    bool IsAmbiguous,
    string Summary);
