using Meridian.Contracts.Ledger;

namespace Meridian.FinancialOperations.Ledger;

public sealed partial class AccountingPostingCandidateService
{
    /// <summary>
    /// The lines were generated from one read of the configuration and the accounts are resolved from
    /// another. An edit between them would pair a rule with a chart it was never evaluated against.
    /// </summary>
    private static PostingRuleJournalCandidateIssueDto? ConfigurationChangedIssue(
        PostingRuleEvidenceDto? evidence, AccountingConfigurationWorkspaceDto workspace)
        => evidence is null
           || (evidence.ConfigurationUpdatedAtUtc == workspace.UpdatedAtUtc
               && evidence.ConfigurationStatus == workspace.Status
               && string.Equals(evidence.ConfigurationVersion, workspace.ConfigurationVersion, StringComparison.Ordinal))
            ? null
            : Issue(
                "posting-candidate.configuration-changed",
                AccountingConfigurationValidationSeverityDto.Critical,
                "The accounting configuration was saved while this candidate was being prepared.",
                evidence.RuleId,
                "Build the candidate again so its rule and accounts come from the same configuration.");

    /// <summary>
    /// Shows the activation refusal on the preview. The posting service makes the same check again before
    /// it appends, so the preview is guidance and never the control.
    /// </summary>
    private PostingRuleJournalCandidateResultDto WithActivationRequirement(PostingRuleJournalCandidateResultDto candidate)
    {
        if (candidate.HasBlockingIssues || _activationOptions.Refusal(candidate.RuleEvidence) is not { } refusal)
            return candidate;
        return candidate with
        {
            PostingCommand = null,
            HasBlockingIssues = true,
            CanSubmitForApproval = false,
            CanPostWithoutAdditionalApproval = false,
            Issues =
            [
                Issue(
                    PostingRuleActivationOptions.IssueCode,
                    AccountingConfigurationValidationSeverityDto.Critical,
                    refusal,
                    candidate.SelectedRuleId,
                    "Activate the configuration, then build the candidate again."),
                .. candidate.Issues
            ]
        };
    }
}
