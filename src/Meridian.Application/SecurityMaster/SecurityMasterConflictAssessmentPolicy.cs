using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using static Meridian.Application.SecurityMaster.SecurityMasterFieldValues;

namespace Meridian.Application.SecurityMaster;

/// <summary>Derives preview and execution decisions from a single immutable set of current inputs.</summary>
public static class SecurityMasterConflictAssessmentPolicy
{
    public static SecurityMasterConflictAssessmentDto Assess(
        SecurityMasterConflict conflict,
        SecurityDetailDto detail,
        SecurityEconomicDefinitionRecord? economic,
        TradingParametersDto? trading,
        SecurityMasterDownstreamImpactDto downstreamImpact)
    {
        var currentValue = ExtractCurrentFieldValue(conflict.FieldPath, detail, economic, trading);
        var winningSide = ResolveWinningSide(conflict, currentValue, WinningSource(economic?.Provenance));

        var currentWinningValue = winningSide switch
        {
            ConflictSide.ProviderB => conflict.ValueB,
            _ => conflict.ValueA
        };
        var challengerValue = winningSide switch
        {
            ConflictSide.ProviderB => conflict.ValueA,
            _ => conflict.ValueB
        };
        var currentWinningSource = winningSide switch
        {
            ConflictSide.ProviderB => conflict.ProviderB,
            _ => conflict.ProviderA
        };
        var challengerSource = winningSide switch
        {
            ConflictSide.ProviderB => conflict.ProviderA,
            _ => conflict.ProviderB
        };
        // The two values of an identifier ambiguity are security IDs. A preference for a
        // provider cannot move or end either assignment, even when its impact is low.
        var duplicate = string.Equals(conflict.ConflictKind, SecurityMasterConflictKinds.IdentifierAmbiguity, StringComparison.OrdinalIgnoreCase);
        var recommendation = duplicate
            ? SecurityMasterConflictRecommendationKind.ManualReview
            : BuildRecommendation(currentWinningValue, challengerValue);
        // A blank recorded winner is actionable only while the live field is verified blank.
        // A missing path or a third value cannot be resolved from provider preference alone.
        if (recommendation == SecurityMasterConflictRecommendationKind.Challenger &&
            (currentValue is null || !string.IsNullOrWhiteSpace(currentValue)))
        {
            recommendation = SecurityMasterConflictRecommendationKind.ManualReview;
        }

        var recommendedResolution = recommendation switch
        {
            SecurityMasterConflictRecommendationKind.DismissAsEquivalent => "Dismiss",
            SecurityMasterConflictRecommendationKind.Challenger => winningSide == ConflictSide.ProviderB ? "AcceptA" : "AcceptB",
            SecurityMasterConflictRecommendationKind.PreserveWinner => winningSide == ConflictSide.ProviderB ? "AcceptB" : "AcceptA",
            _ => string.Empty
        };

        var impactSeverity = DetermineConflictImpactSeverity(conflict, downstreamImpact);
        var impactSummary = BuildConflictImpactSummary(conflict.FieldPath, impactSeverity, downstreamImpact);
        var impactDetail = BuildConflictImpactDetail(conflict.FieldPath, impactSeverity, downstreamImpact);
        var isOpen = string.Equals(conflict.Status, "Open", StringComparison.OrdinalIgnoreCase);
        // Governed field decisions (including dismissals) require source authority and
        // deviation checks at the current revision in the workbench command.
        var governed = string.Equals(conflict.ConflictKind, SecurityMasterConflictKinds.CommonTermMismatch, StringComparison.OrdinalIgnoreCase)
            || string.Equals(conflict.ConflictKind, SecurityMasterConflictKinds.EconomicTermMismatch, StringComparison.OrdinalIgnoreCase);
        var isBulkEligible = isOpen && !governed
            && impactSeverity is SecurityMasterImpactSeverity.None or SecurityMasterImpactSeverity.Low
            && recommendation is SecurityMasterConflictRecommendationKind.DismissAsEquivalent or SecurityMasterConflictRecommendationKind.Challenger;

        var bulkIneligibilityReason = recommendation switch
        {
            _ when isBulkEligible => null,
            _ when !isOpen => "Conflict is not open.",
            _ when duplicate => SecurityMasterConflictDetection.RepairRequired,
            _ when governed => "Resolve this governed field through the Security Master workbench.",
            SecurityMasterConflictRecommendationKind.ManualReview => "Conflict requires manual review.",
            _ when impactSeverity is SecurityMasterImpactSeverity.Unknown => impactSummary,
            _ => $"Impact severity is {impactSeverity}."
        };

        var recommendedWinner = recommendation switch
        {
            SecurityMasterConflictRecommendationKind.DismissAsEquivalent =>
                $"{currentWinningSource} and {challengerSource} normalize to the same value.",
            SecurityMasterConflictRecommendationKind.Challenger =>
                $"Accept {challengerSource} because the current winning value is blank.",
            SecurityMasterConflictRecommendationKind.PreserveWinner =>
                $"Preserve {currentWinningSource} as the current winner.",
            _ when duplicate => SecurityMasterConflictDetection.RepairRequired,
            _ =>
                $"Manual review required between {currentWinningSource} and {challengerSource}."
        };

        return new SecurityMasterConflictAssessmentDto(
            Conflict: conflict,
            CurrentWinningValue: currentWinningValue,
            ChallengerValue: challengerValue,
            CurrentWinningSource: currentWinningSource,
            ChallengerSource: challengerSource,
            Recommendation: recommendation,
            RecommendedResolution: recommendedResolution,
            RecommendedWinner: recommendedWinner,
            ImpactSeverity: impactSeverity,
            ImpactSummary: impactSummary,
            ImpactDetail: impactDetail,
            IsBulkEligible: isBulkEligible,
            BulkIneligibilityReason: bulkIneligibilityReason);
    }

    private static SecurityMasterConflictRecommendationKind BuildRecommendation(string? currentWinningValue, string? challengerValue)
    {
        if (AreEquivalent(currentWinningValue, challengerValue))
        {
            return SecurityMasterConflictRecommendationKind.DismissAsEquivalent;
        }

        if (string.IsNullOrWhiteSpace(currentWinningValue) && !string.IsNullOrWhiteSpace(challengerValue))
        {
            return SecurityMasterConflictRecommendationKind.Challenger;
        }

        if (!string.IsNullOrWhiteSpace(currentWinningValue) && !string.IsNullOrWhiteSpace(challengerValue))
        {
            return SecurityMasterConflictRecommendationKind.PreserveWinner;
        }

        return SecurityMasterConflictRecommendationKind.ManualReview;
    }

    private static ConflictSide ResolveWinningSide(
        SecurityMasterConflict conflict,
        string? currentValue,
        string? winningSource)
    {
        var normalizedCurrentValue = NormalizeComparableString(currentValue);
        if (!string.IsNullOrWhiteSpace(normalizedCurrentValue))
        {
            var matchesA = string.Equals(NormalizeComparableString(conflict.ValueA), normalizedCurrentValue, StringComparison.Ordinal);
            var matchesB = string.Equals(NormalizeComparableString(conflict.ValueB), normalizedCurrentValue, StringComparison.Ordinal);

            if (matchesA && !matchesB)
            {
                return ConflictSide.ProviderA;
            }

            if (matchesB && !matchesA)
            {
                return ConflictSide.ProviderB;
            }
        }

        if (!string.IsNullOrWhiteSpace(winningSource))
        {
            var sourceMatchesA = string.Equals(winningSource, conflict.ProviderA, StringComparison.OrdinalIgnoreCase);
            var sourceMatchesB = string.Equals(winningSource, conflict.ProviderB, StringComparison.OrdinalIgnoreCase);
            if (sourceMatchesA && !sourceMatchesB)
            {
                return ConflictSide.ProviderA;
            }

            if (sourceMatchesB && !sourceMatchesA)
            {
                return ConflictSide.ProviderB;
            }
        }

        return ConflictSide.ProviderA;
    }

    private static bool AreEquivalent(string? left, string? right)
        => !string.IsNullOrWhiteSpace(left)
           && !string.IsNullOrWhiteSpace(right)
           && string.Equals(
               NormalizeComparableString(left),
               NormalizeComparableString(right),
               StringComparison.Ordinal);

    private static SecurityMasterImpactSeverity DetermineConflictImpactSeverity(
        SecurityMasterConflict conflict,
        SecurityMasterDownstreamImpactDto downstreamImpact)
    {
        if (!downstreamImpact.IsScoped || string.IsNullOrWhiteSpace(downstreamImpact.FundProfileId)
            || downstreamImpact.Severity == SecurityMasterImpactSeverity.Unknown)
        {
            return SecurityMasterImpactSeverity.Unknown;
        }

        // Declared field names, compared by whole path segment, decide which exposure a conflict raises.
        var category = SecurityMasterConflictFieldCategories.For(conflict);
        if (category.HasFlag(SecurityMasterConflictFieldCategory.CorporateAction) &&
            downstreamImpact.ReportPackExposureCount > 0)
        {
            return SecurityMasterImpactSeverity.High;
        }

        if (category.HasFlag(SecurityMasterConflictFieldCategory.Identifier) &&
            downstreamImpact.ReconciliationExposureCount > 0)
        {
            return SecurityMasterImpactSeverity.High;
        }

        if (category.HasFlag(SecurityMasterConflictFieldCategory.TradingParameter) &&
            downstreamImpact.LedgerExposureCount > 0)
        {
            return SecurityMasterImpactSeverity.Medium;
        }

        return downstreamImpact.Severity;
    }

    private static string BuildConflictImpactSummary(
        string fieldPath,
        SecurityMasterImpactSeverity severity,
        SecurityMasterDownstreamImpactDto downstreamImpact)
    {
        if (severity == SecurityMasterImpactSeverity.Unknown)
        {
            return downstreamImpact.IsScoped ? "Downstream impact is incomplete." : "Downstream impact is not scoped.";
        }

        return severity switch
        {
            SecurityMasterImpactSeverity.High =>
                $"{FormatFieldLabel(fieldPath)} is high impact because downstream Accounting and Reporting workflows already reference this security.",
            SecurityMasterImpactSeverity.Medium =>
                $"{FormatFieldLabel(fieldPath)} already feeds ledger-facing workflows.",
            SecurityMasterImpactSeverity.Low =>
                $"{FormatFieldLabel(fieldPath)} only affects low-risk scoped portfolio exposure today.",
            _ =>
                $"{FormatFieldLabel(fieldPath)} has no detected scoped downstream exposure."
        };
    }

    private static string BuildConflictImpactDetail(
        string fieldPath,
        SecurityMasterImpactSeverity severity,
        SecurityMasterDownstreamImpactDto downstreamImpact)
    {
        if (severity == SecurityMasterImpactSeverity.Unknown)
        {
            return downstreamImpact.IsScoped
                ? $"{FormatFieldLabel(fieldPath)} needs verified downstream evidence before bulk resolution."
                : $"{FormatFieldLabel(fieldPath)} cannot be bulk-resolved because no fund scope is active.";
        }

        return severity switch
        {
            SecurityMasterImpactSeverity.High =>
                $"{FormatFieldLabel(fieldPath)} should be reviewed manually before reconciliation or report-pack consumers ingest the change.",
            SecurityMasterImpactSeverity.Medium =>
                $"{FormatFieldLabel(fieldPath)} reaches ledger-facing workflows. Keep the resolution explicit and operator-reviewed.",
            SecurityMasterImpactSeverity.Low =>
                $"{FormatFieldLabel(fieldPath)} is limited to scoped portfolio posture and can participate in low-risk bulk assist when the recommendation is deterministic.",
            _ =>
                $"{FormatFieldLabel(fieldPath)} has no detected scoped downstream exposure."
        };
    }

    private enum ConflictSide : byte
    {
        ProviderA = 0,
        ProviderB = 1
    }
}
