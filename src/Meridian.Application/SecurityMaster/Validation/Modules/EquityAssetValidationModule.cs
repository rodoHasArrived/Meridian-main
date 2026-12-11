using System.Text.Json;
using Meridian.Contracts.SecurityMaster;
using Meridian.ReferenceData.SecurityMaster;

namespace Meridian.Application.SecurityMaster.Validation;

/// <summary>Semantic validation contributed by the Equity asset module.</summary>
internal static class EquityAssetValidationModule
{
    internal static SecurityAssetValidationContribution Contribution { get; } = new("Equity", Create);

    private static ISecurityAssetClassValidator Create(ISecurityAssetProfileCatalog assetProfileCatalog)
        => new JsonAssetClassValidator(
            "Equity",
            [
                FieldRule.OptionalNonNegative("preferredTerms.dividendRate", "SM_EQUITY_DIVIDEND_RATE_INVALID", "Preferred dividend rate is invalid", "Preferred equity dividend rates must be zero or greater."),
                new PreferredDividendDimensionsRule(),
                FieldRule.OptionalPositive("convertibleTerms.conversionRatio", "SM_EQUITY_CONVERSION_RATIO_INVALID", "Conversion ratio is invalid", "Convertible equity conversion ratios must be greater than zero."),
                DateOrderRule.Optional("convertibleTerms.conversionStartDate", "convertibleTerms.conversionEndDate", "SM_EQUITY_CONVERSION_WINDOW_INVALID", "Conversion window is invalid", "Convertible equity conversion start date must be on or before conversion end date.")
            ]);
}

/// <summary>
/// A preferred block must state at least one dividend dimension, and a retired
/// <c>dividendType</c> must not contradict the explicit <c>dividendCalculation</c> or
/// <c>dividendAccumulation</c> beside it.
/// </summary>
internal sealed class PreferredDividendDimensionsRule : ISecurityValidationRule
{
    private const string Code = "SM_EQUITY_DIVIDEND_TERMS_INVALID";

    public SecurityValidationIssueDto? Validate(SecurityValidationContext context)
    {
        var terms = context.Record.AssetSpecificTerms;
        if (!JsonValidationReader.TryGetAssetTermProperty(terms, "preferredTerms", context.Record.AssetClass, out var preferred)
            || preferred.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var legacy = ReadString(preferred, "dividendType");
        var calculation = ReadString(preferred, "dividendCalculation");
        var accumulation = ReadString(preferred, "dividendAccumulation");
        if (!PreferredDividendDimensions.TryResolve(legacy, calculation, accumulation, out var dimensions, out var error))
            return Issue(error!);

        return dimensions.IsEmpty
            ? Issue("Preferred terms must state dividendCalculation (Fixed or Floating), dividendAccumulation (Cumulative or NonCumulative), or both.")
            : null;
    }

    private static string? ReadString(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static SecurityValidationIssueDto Issue(string message)
        => SecurityValidationIssueFactory.Create(
            SecurityValidationSeverityDto.Error,
            Code,
            "Preferred dividend terms are invalid",
            message,
            ["assetSpecificTerms.preferredTerms.dividendCalculation", "assetSpecificTerms.preferredTerms.dividendAccumulation"],
            "Correct the asset-class term and resubmit the Security Master amendment.");
}
