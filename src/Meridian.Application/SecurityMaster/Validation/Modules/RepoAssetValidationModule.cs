using Meridian.Contracts.SecurityMaster;
using Meridian.ReferenceData.SecurityMaster;

namespace Meridian.Application.SecurityMaster.Validation;

/// <summary>Semantic validation contributed by the Repo asset module.</summary>
internal static class RepoAssetValidationModule
{
    internal static SecurityAssetValidationContribution Contribution { get; } = new("Repo", Create);

    private static ISecurityAssetClassValidator Create(ISecurityAssetProfileCatalog assetProfileCatalog)
        => new JsonAssetClassValidator(
            "Repo",
            [
                DateOrderRule.Optional("startDate", "endDate", "SM_REPO_DATE_RANGE_INVALID", "Repo date range is invalid", "Repo start date must be on or before end date."),
                // Negative rates are legal (owner decision 2026-11-29); flag them for review.
                FieldRule.OptionalNonNegative("repoRate", SecurityValidationSeverityDto.Warning, "SM_REPO_RATE_NEGATIVE", "Repo rate is negative", "The repo rate is negative. Negative rates are accepted; confirm the sign and the rate unit."),
                FieldRule.OptionalNonNegative("haircut", "SM_REPO_HAIRCUT_INVALID", "Repo haircut is invalid", "Repo haircuts must be zero or greater.")
            ]);
}
