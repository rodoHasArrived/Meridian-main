using Meridian.Contracts.SecurityMaster;
using Meridian.ReferenceData.SecurityMaster;

namespace Meridian.Application.SecurityMaster.Validation;

/// <summary>Semantic validation contributed by the Deposit asset module.</summary>
internal static class DepositAssetValidationModule
{
    internal static SecurityAssetValidationContribution Contribution { get; } = new("Deposit", Create);

    private static ISecurityAssetClassValidator Create(ISecurityAssetProfileCatalog assetProfileCatalog)
        => new JsonAssetClassValidator(
            "Deposit",
            [
                // Negative deposit rates are legal (owner decision 2026-11-29); flag them for review.
                FieldRule.OptionalNonNegative("interestRate", SecurityValidationSeverityDto.Warning, "SM_DEPOSIT_INTEREST_RATE_NEGATIVE", "Deposit interest rate is negative", "The deposit interest rate is negative. Negative rates are accepted; confirm the sign and the rate unit.")
            ]);
}
