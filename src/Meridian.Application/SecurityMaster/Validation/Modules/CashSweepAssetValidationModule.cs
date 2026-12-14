using Meridian.Contracts.SecurityMaster;
using Meridian.ReferenceData.SecurityMaster;

namespace Meridian.Application.SecurityMaster.Validation;

/// <summary>Semantic validation contributed by the CashSweep asset module.</summary>
internal static class CashSweepAssetValidationModule
{
    internal static SecurityAssetValidationContribution Contribution { get; } = new("CashSweep", Create);

    private static ISecurityAssetClassValidator Create(ISecurityAssetProfileCatalog assetProfileCatalog)
        => new JsonAssetClassValidator(
            "CashSweep",
            [
                // Negative rates are legal (owner decision 2026-11-29); flag them for review.
                FieldRule.OptionalNonNegative("yieldRate", SecurityValidationSeverityDto.Warning, "SM_CASH_SWEEP_YIELD_RATE_NEGATIVE", "Cash sweep yield is negative", "The cash sweep yield rate is negative. Negative rates are accepted; confirm the sign and the rate unit.")
            ]);
}
