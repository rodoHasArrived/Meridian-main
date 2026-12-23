using Meridian.Contracts.Ledger;
using static Meridian.Contracts.Text.TextPrimitives;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Establishes whether the rule selected for an event was in force, by evaluating the same event against
/// the last activated configuration.
/// </summary>
/// <remarks>
/// Comparing outcomes, not only rule digests, catches edits outside the rule that change the journal: a
/// template's amounts, an account's classification, or a second rule that now competes with this one. It
/// also leaves routine edits alone: saving a test case or approving a rule promotion returns the
/// configuration to draft without changing any journal.
/// </remarks>
public sealed partial class AccountingConfigurationService
{
    private async Task<PostingRuleEvidenceDto?> BuildRuleEvidenceAsync(
        AccountingConfigurationWorkspaceDto workspace,
        RuleDryRunRequestDto request,
        RuleDryRunResultDto result,
        CancellationToken ct)
    {
        if (SelectedRule(workspace, result) is not { } rule)
            return null;

        var evidence = new PostingRuleEvidenceDto(
            PostingRuleEvidenceDto.CurrentSchemaVersion,
            rule.RuleId,
            rule.RuleVersion,
            AccountingConfigurationRevisions.ComputeRuleDefinitionDigest(rule),
            workspace.ConfigurationVersion,
            workspace.Status,
            workspace.UpdatedAtUtc,
            PostingRuleActivationStandingDto.Activated,
            workspace.ConfigurationVersion,
            []);
        if (workspace.Status == AccountingConfigurationStatusDto.Active)
            return evidence;

        // Version history repeats prior labels and evidence links, and is not part of the definition.
        var unactivated = rule with { Versions = [] };
        var revisions = _revisionStore is null
            ? []
            : await _revisionStore
                .ListRevisionsAsync(workspace.FundProfileId, workspace.LedgerBookId, ct, workspace.TenantId, workspace.CompanyId)
                .ConfigureAwait(false);
        if (revisions.Count == 0)
            return NotComparable("No activated configuration is retained for this scope.");

        // Only the latest activation is in force. A rule restored from an older one needs activating again.
        var activated = revisions[^1];
        if (!AccountingConfigurationRevisions.IsContentIntact(activated))
            return NotComparable($"The retained activated configuration '{activated.ConfigurationVersion}' no longer matches its content digest.");

        var activatedWorkspace = WithRevisionContent(workspace, activated);
        var activatedResult = DryRunAgainst(activatedWorkspace, request);
        var comparison = CompareScenario(
            new ImpactScenario("event", request.SourceEventType, "posting-candidate", request),
            activatedResult,
            result,
            CompareAccounts(activated.ChartOfAccounts, workspace.ChartOfAccounts));
        var differences = DescribeDifferences(rule, evidence.RuleDefinitionDigest, SelectedRule(activatedWorkspace, activatedResult), comparison);
        return differences.Count == 0
            ? evidence with
            {
                Standing = PostingRuleActivationStandingDto.MatchesActivated,
                ActivatedConfigurationVersion = activated.ConfigurationVersion
            }
            : evidence with
            {
                Standing = PostingRuleActivationStandingDto.DiffersFromActivated,
                ActivatedConfigurationVersion = activated.ConfigurationVersion,
                DifferencesFromActivated = differences,
                UnactivatedRule = unactivated
            };

        PostingRuleEvidenceDto NotComparable(string reason) => evidence with
        {
            Standing = PostingRuleActivationStandingDto.NoActivatedRevision,
            ActivatedConfigurationVersion = null,
            DifferencesFromActivated = [reason],
            UnactivatedRule = unactivated
        };
    }

    private static List<string> DescribeDifferences(
        PostingRuleDto rule, string digest, PostingRuleDto? activatedRule, AccountingScenarioImpactDto comparison)
    {
        var differences = new List<string>();
        if (activatedRule is null)
        {
            differences.Add(comparison.BaselineBlockingIssueCodes.Count == 0
                ? "The activated configuration selects no rule for this event."
                : $"The activated configuration selects no rule for this event ({string.Join(", ", comparison.BaselineBlockingIssueCodes)}).");
            return differences;
        }

        if (!string.Equals(activatedRule.RuleId, rule.RuleId, StringComparison.OrdinalIgnoreCase))
            differences.Add($"The activated configuration selects rule {activatedRule.RuleId} {activatedRule.RuleVersion} for this event.");
        else if (!string.Equals(activatedRule.RuleVersion?.Trim(), rule.RuleVersion?.Trim(), StringComparison.OrdinalIgnoreCase))
            differences.Add($"The activated version of this rule is {activatedRule.RuleVersion}.");
        else if (!string.Equals(AccountingConfigurationRevisions.ComputeRuleDefinitionDigest(activatedRule), digest, StringComparison.Ordinal))
            differences.Add($"The rule was edited after activation while keeping the version label {rule.RuleVersion}.");

        if (comparison.BaselinePostable != comparison.CandidatePostable)
            differences.Add(comparison.CandidatePostable
                ? "The activated configuration cannot post this event."
                : "The activated configuration can post this event; the edited one cannot.");
        differences.AddRange(comparison.LineDifferences.Select(static line =>
            $"{line.Side} {line.AccountPath}: {FormatAmount(line.BaselineAmount, line.Currency)} when activated, {FormatAmount(line.CandidateAmount, line.Currency)} in this journal."));
        differences.AddRange(comparison.AffectedAccountMappings.Select(static account =>
            account.Change == AccountingChartAccountChangeKindDto.AccountTypeChanged
                ? $"Account {account.AccountPath} was {account.BaselineAccountType} when activated and is {account.CandidateAccountType} in this journal."
                : $"Account {account.AccountPath} has a different name, instrument or financial account than when activated."));
        return differences;
    }

    // An absent line is "no line", never zero.
    private static string FormatAmount(decimal? amount, string currency)
        => amount is { } value ? FormattableString.Invariant($"{value:0.00##########} {currency}") : "no line";

    private static PostingRuleDto? SelectedRule(AccountingConfigurationWorkspaceDto workspace, RuleDryRunResultDto result)
        => result.SelectedRuleId is null
            ? null
            : workspace.PostingRules.FirstOrDefault(rule =>
                !rule.IsArchived && string.Equals(rule.RuleId, result.SelectedRuleId, StringComparison.OrdinalIgnoreCase));

    /// <summary>The workspace's scope with a retained revision's content, so both sides evaluate alike.</summary>
    private static AccountingConfigurationWorkspaceDto WithRevisionContent(
        AccountingConfigurationWorkspaceDto workspace, AccountingConfigurationRevisionDto revision)
        => workspace with
        {
            Status = AccountingConfigurationStatusDto.Active,
            ConfigurationVersion = revision.ConfigurationVersion,
            ChartOfAccounts = revision.ChartOfAccounts,
            JournalTemplates = revision.JournalTemplates,
            PostingRules = revision.PostingRules,
            RuleTestCases = revision.RuleTestCases,
        };
}
