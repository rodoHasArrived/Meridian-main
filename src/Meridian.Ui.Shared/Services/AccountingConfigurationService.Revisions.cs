using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.Ledger;
using static Meridian.Contracts.Text.TextPrimitives;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// Retained configuration revisions, the retained-rule-version activation control, and read-only
/// rule-change impact assessment.
/// </summary>
/// <remarks>
/// <para><b>Why revisions exist.</b> The workspace store keeps one editable workspace per scope, and
/// every edit flips it back to Draft over the content that was active. A posted journal names a
/// configuration version, rule id and rule version, but without a retained copy the definition behind
/// those names is gone after the next edit. A revision is the active content, captured either by the
/// activation itself or — when that capture did not happen — from the stored workspace immediately
/// before a draft edit supersedes it. Nothing is reconstructed: a version that was never captured
/// while active stays absent.</para>
/// <para><b>What impact assessment is and is not.</b> It evaluates the same synthetic events (the
/// retained rule test cases plus any the caller supplies) under a retained revision and under the
/// current workspace, and reports where selection, postability or journal lines differ. Both sides use
/// the same evaluator, so it describes the <i>change</i>; it does not independently verify either
/// configuration's accounting. That is the job of the rule test cases' independent expectations.</para>
/// </remarks>
public sealed partial class AccountingConfigurationService : IAccountingConfigurationRevisionService
{
    public async Task<IReadOnlyList<AccountingConfigurationRevisionSummaryDto>> ListConfigurationRevisionsAsync(
        string? fundProfileId,
        Guid? ledgerBookId = null,
        CancellationToken ct = default,
        string? tenantId = null,
        string? companyId = null)
    {
        ct.ThrowIfCancellationRequested();
        if (_revisionStore is null)
            return [];
        var revisions = await _revisionStore
            .ListRevisionsAsync(NormalizeFundProfileId(fundProfileId), ledgerBookId, ct, tenantId, companyId)
            .ConfigureAwait(false);
        return revisions.Select(static revision => revision.ToSummary()).ToArray();
    }

    public async Task<AccountingConfigurationRevisionDto?> GetConfigurationRevisionAsync(
        string? fundProfileId,
        string configurationVersion,
        Guid? ledgerBookId = null,
        CancellationToken ct = default,
        string? tenantId = null,
        string? companyId = null)
    {
        ct.ThrowIfCancellationRequested();
        var version = RequireText(configurationVersion, nameof(configurationVersion));
        if (_revisionStore is null)
            return null;
        var revisions = await _revisionStore
            .ListRevisionsAsync(NormalizeFundProfileId(fundProfileId), ledgerBookId, ct, tenantId, companyId)
            .ConfigureAwait(false);
        var revision = revisions.FirstOrDefault(item => string.Equals(item.ConfigurationVersion, version, StringComparison.Ordinal));
        if (revision is not null && !AccountingConfigurationRevisions.IsContentIntact(revision))
            throw new InvalidOperationException(
                $"Retained configuration revision '{version}' no longer matches its content digest.");
        return revision;
    }

    public async Task<AccountingConfigurationImpactDto> AssessConfigurationImpactAsync(
        AccountingConfigurationImpactRequestDto request,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);
        var actor = RequireText(request.Actor, nameof(request.Actor));
        var fundProfileId = NormalizeFundProfileId(request.FundProfileId);
        var workspace = await LoadWorkspaceAsync(fundProfileId, request.LedgerBookId, ct, request.TenantId, request.CompanyId)
            .ConfigureAwait(false);
        var revisions = _revisionStore is null
            ? []
            : await _revisionStore.ListRevisionsAsync(
                    workspace.FundProfileId,
                    workspace.LedgerBookId,
                    ct,
                    NormalizeOptional(request.TenantId) ?? workspace.TenantId,
                    NormalizeOptional(request.CompanyId) ?? workspace.CompanyId)
                .ConfigureAwait(false);

        AccountingConfigurationRevisionDto? baseline;
        if (NormalizeOptional(request.BaselineConfigurationVersion) is { } requested)
        {
            baseline = revisions.FirstOrDefault(item => string.Equals(item.ConfigurationVersion, requested, StringComparison.Ordinal))
                ?? throw new ArgumentException(
                    $"Configuration version '{requested}' has no retained revision in this scope.",
                    nameof(request.BaselineConfigurationVersion));
        }
        else
        {
            baseline = revisions.Count == 0 ? null : revisions[^1];
        }

        if (baseline is not null && !AccountingConfigurationRevisions.IsContentIntact(baseline))
            throw new InvalidOperationException(
                $"Retained configuration revision '{baseline.ConfigurationVersion}' no longer matches its content digest; it cannot serve as an impact baseline.");

        var issues = new List<AccountingConfigurationValidationIssueDto>();
        if (baseline is null)
        {
            issues.Add(Issue(
                "configuration-impact.baseline-not-retained",
                AccountingConfigurationValidationSeverityDto.Warning,
                "No activated configuration revision is retained for this scope, so every scenario is compared against an empty configuration.",
                workspace.FundProfileId,
                "Activate a configuration to retain a baseline revision; versions activated before revision retention existed are not reconstructed."));
        }

        var baselineWorkspace = baseline is null
            ? EmptyWorkspace(workspace.FundProfileId, workspace.LedgerBookId, workspace.TenantId, workspace.CompanyId)
            : workspace with
            {
                Status = AccountingConfigurationStatusDto.Active,
                ConfigurationVersion = baseline.ConfigurationVersion,
                ChartOfAccounts = baseline.ChartOfAccounts,
                JournalTemplates = baseline.JournalTemplates,
                PostingRules = baseline.PostingRules,
                RuleTestCases = baseline.RuleTestCases,
            };

        var scenarios = CollectImpactScenarios(workspace, baseline, request);
        if (scenarios.Count == 0)
        {
            issues.Add(Issue(
                "configuration-impact.no-scenarios",
                AccountingConfigurationValidationSeverityDto.Warning,
                "No rule test cases or synthetic events were available, so no journal outcome was compared.",
                workspace.FundProfileId,
                "Save rule test cases for the source events this configuration posts, or supply additional scenarios."));
        }

        var accountChanges = CompareAccounts(baseline?.ChartOfAccounts ?? [], workspace.ChartOfAccounts);
        var scenarioImpacts = new List<AccountingScenarioImpactDto>(scenarios.Count);
        foreach (var scenario in scenarios)
        {
            ct.ThrowIfCancellationRequested();
            var dryRunRequest = scenario.Request with
            {
                FundProfileId = workspace.FundProfileId,
                LedgerBookId = scenario.Request.LedgerBookId ?? request.LedgerBookId,
                Actor = actor,
                // The server-resolved scope is authoritative over any per-scenario value.
                TenantId = request.TenantId,
                CompanyId = request.CompanyId,
            };
            scenarioImpacts.Add(CompareScenario(
                scenario,
                DryRunAgainst(baselineWorkspace, dryRunRequest),
                DryRunAgainst(workspace, dryRunRequest),
                accountChanges));
        }

        var candidateDigest = AccountingConfigurationRevisions.ComputeContentDigest(workspace);
        return new AccountingConfigurationImpactDto(
            workspace.FundProfileId,
            workspace.LedgerBookId,
            DateTimeOffset.UtcNow,
            actor,
            baseline?.ToSummary(),
            workspace.ConfigurationVersion,
            workspace.Status,
            candidateDigest,
            baseline is not null && string.Equals(baseline.ContentDigest, candidateDigest, StringComparison.Ordinal),
            CompareRules(baseline?.PostingRules ?? [], workspace.PostingRules),
            accountChanges,
            scenarioImpacts,
            issues);
    }

    /// <summary>
    /// Retains the stored workspace as a revision when it is active and its version is not yet
    /// retained. Called before a save replaces it, so the content captured is the content that was
    /// active, never the incoming edit.
    /// </summary>
    private async Task RetainSupersededActiveRevisionAsync(AccountingConfigurationWorkspaceDto incoming, CancellationToken ct)
    {
        if (_revisionStore is null)
            return;
        var stored = await _store
            .GetAsync(incoming.FundProfileId, incoming.LedgerBookId, ct, incoming.TenantId, incoming.CompanyId)
            .ConfigureAwait(false);
        if (stored is not { Status: AccountingConfigurationStatusDto.Active } || string.IsNullOrWhiteSpace(stored.ConfigurationVersion))
            return;
        await RetainIfAbsentAsync(stored, AccountingConfigurationRevisionCaptureDto.SupersededActiveWorkspace, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Retains the configuration an activation just saved, read back from the store so the revision
    /// holds exactly what the store retains.
    /// </summary>
    private async Task RetainActivatedRevisionAsync(AccountingConfigurationWorkspaceDto activated, CancellationToken ct)
    {
        if (_revisionStore is null)
            return;
        var stored = await _store
            .GetAsync(activated.FundProfileId, activated.LedgerBookId, ct, activated.TenantId, activated.CompanyId)
            .ConfigureAwait(false);
        if (stored is not { Status: AccountingConfigurationStatusDto.Active }
            || !string.Equals(stored.ConfigurationVersion, activated.ConfigurationVersion, StringComparison.Ordinal))
            return;
        await RetainIfAbsentAsync(stored, AccountingConfigurationRevisionCaptureDto.Activation, ct).ConfigureAwait(false);
    }

    private async Task RetainIfAbsentAsync(
        AccountingConfigurationWorkspaceDto active,
        AccountingConfigurationRevisionCaptureDto capture,
        CancellationToken ct)
    {
        var retained = await _revisionStore!
            .ListRevisionsAsync(active.FundProfileId, active.LedgerBookId, ct, active.TenantId, active.CompanyId)
            .ConfigureAwait(false);
        if (retained.Any(item => string.Equals(item.ConfigurationVersion, active.ConfigurationVersion.Trim(), StringComparison.Ordinal)))
            return;
        await _revisionStore
            .RetainRevisionAsync(AccountingConfigurationRevisions.Capture(active, capture, DateTimeOffset.UtcNow), ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Refuses activation when a rule keeps a version label that a retained revision holds with a
    /// different definition. Journals posted under that label name it as their rule version; letting
    /// the label mean two definitions would make those journals unexplainable.
    /// </summary>
    private async Task<IReadOnlyList<AccountingConfigurationValidationIssueDto>> ValidateRetainedRuleVersionsAsync(
        AccountingConfigurationWorkspaceDto workspace,
        CancellationToken ct)
    {
        if (_revisionStore is null)
            return [];
        var revisions = await _revisionStore
            .ListRevisionsAsync(workspace.FundProfileId, workspace.LedgerBookId, ct, workspace.TenantId, workspace.CompanyId)
            .ConfigureAwait(false);
        if (revisions.Count == 0)
            return [];

        var issues = new List<AccountingConfigurationValidationIssueDto>();
        foreach (var rule in workspace.PostingRules.Where(static rule => !rule.IsArchived))
        {
            var digest = AccountingConfigurationRevisions.ComputeRuleDefinitionDigest(rule);
            var conflict = revisions
                .SelectMany(revision => revision.RuleDefinitions.Select(definition => (revision.ConfigurationVersion, definition)))
                .FirstOrDefault(item =>
                    string.Equals(item.definition.RuleId, rule.RuleId, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(item.definition.RuleVersion?.Trim(), rule.RuleVersion?.Trim(), StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(item.definition.DefinitionDigest, digest, StringComparison.Ordinal));
            if (conflict.definition is null)
                continue;

            issues.Add(Issue(
                "posting-rule.retained-version-redefined",
                AccountingConfigurationValidationSeverityDto.Critical,
                $"Posting rule '{rule.RuleId}' version '{rule.RuleVersion}' was active under configuration '{conflict.ConfigurationVersion}' with a different definition.",
                rule.RuleId,
                "Save the change under a new rule version so journals posted under the retained version stay explainable."));
        }

        return issues;
    }

    private static IReadOnlyList<ImpactScenario> CollectImpactScenarios(
        AccountingConfigurationWorkspaceDto workspace,
        AccountingConfigurationRevisionDto? baseline,
        AccountingConfigurationImpactRequestDto request)
    {
        var scenarios = new List<ImpactScenario>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var testCase in workspace.RuleTestCases.OrderBy(static item => item.TestCaseId, StringComparer.Ordinal))
        {
            if (seen.Add(testCase.TestCaseId))
                scenarios.Add(new ImpactScenario(testCase.TestCaseId, testCase.DisplayName, "rule-test-case", testCase.Request));
        }

        foreach (var testCase in (baseline?.RuleTestCases ?? []).OrderBy(static item => item.TestCaseId, StringComparer.Ordinal))
        {
            if (seen.Add(testCase.TestCaseId))
                scenarios.Add(new ImpactScenario(testCase.TestCaseId, testCase.DisplayName, "baseline-rule-test-case", testCase.Request));
        }

        for (var index = 0; index < request.AdditionalScenarios.Count; index++)
        {
            var scenario = request.AdditionalScenarios[index]
                ?? throw new ArgumentException($"Additional scenario {index + 1} is null.", nameof(request.AdditionalScenarios));
            RequireText(scenario.SourceEventType, nameof(scenario.SourceEventType));
            scenarios.Add(new ImpactScenario(
                $"scenario-{index + 1}",
                $"{scenario.SourceEventType.Trim()} {scenario.EventAmount} {scenario.Currency} on {scenario.EffectiveDate:yyyy-MM-dd}",
                "request",
                scenario));
        }

        return scenarios;
    }

    private static AccountingScenarioImpactDto CompareScenario(
        ImpactScenario scenario,
        RuleDryRunResultDto baseline,
        RuleDryRunResultDto candidate,
        IReadOnlyList<AccountingChartAccountChangeDto> accountChanges)
    {
        var baselineLines = AggregateLines(baseline.GeneratedPostingLines);
        var candidateLines = AggregateLines(candidate.GeneratedPostingLines);
        var differences = baselineLines.Keys
            .Union(candidateLines.Keys)
            .Select(key => (key, baselineAmount: baselineLines.TryGetValue(key, out var b) ? b : (decimal?)null,
                candidateAmount: candidateLines.TryGetValue(key, out var c) ? c : (decimal?)null))
            .Where(static item => item.baselineAmount != item.candidateAmount)
            .OrderBy(static item => item.key.AccountPath, StringComparer.Ordinal)
            .ThenBy(static item => item.key.Side)
            .ThenBy(static item => item.key.Currency, StringComparer.Ordinal)
            .Select(static item => new AccountingScenarioLineDifferenceDto(
                item.key.AccountPath, item.key.Side, item.key.Currency, item.baselineAmount, item.candidateAmount))
            .ToArray();

        var usedPaths = baselineLines.Keys.Concat(candidateLines.Keys)
            .Select(static key => key.AccountPath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var affectedMappings = accountChanges.Where(change =>
            change.Change is (AccountingChartAccountChangeKindDto.AccountTypeChanged or AccountingChartAccountChangeKindDto.BindingChanged)
            && usedPaths.Contains(change.AccountPath)).ToArray();

        var baselineVersion = SelectedVersion(baseline);
        var candidateVersion = SelectedVersion(candidate);
        var impact = (baseline.IsPostingBalanced, candidate.IsPostingBalanced) switch
        {
            (true, false) => AccountingScenarioImpactKindDto.NewlyBlocked,
            (false, true) => AccountingScenarioImpactKindDto.NewlyPostable,
            (false, false) => AccountingScenarioImpactKindDto.BlockedInBoth,
            _ when differences.Length > 0 => AccountingScenarioImpactKindDto.JournalChanged,
            _ when affectedMappings.Length > 0 => AccountingScenarioImpactKindDto.AccountMappingChanged,
            _ when !string.Equals(baseline.SelectedRuleId, candidate.SelectedRuleId, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(baselineVersion, candidateVersion, StringComparison.OrdinalIgnoreCase)
                => AccountingScenarioImpactKindDto.RuleSelectionChanged,
            _ => AccountingScenarioImpactKindDto.Unchanged,
        };

        return new AccountingScenarioImpactDto(
            scenario.ScenarioId,
            scenario.DisplayName,
            scenario.Origin,
            candidate.SourceEventType,
            candidate.EffectiveDate,
            candidate.EventAmount,
            candidate.Currency,
            impact,
            baseline.SelectedRuleId,
            baselineVersion,
            baseline.IsPostingBalanced,
            BlockingCodes(baseline),
            candidate.SelectedRuleId,
            candidateVersion,
            candidate.IsPostingBalanced,
            BlockingCodes(candidate),
            differences)
        {
            AffectedAccountMappings = affectedMappings,
        };
    }

    private static Dictionary<(string AccountPath, AccountingTemplateLineSideDto Side, string Currency), decimal> AggregateLines(
        IReadOnlyList<GeneratedPostingLineDto> lines)
    {
        var totals = new Dictionary<(string, AccountingTemplateLineSideDto, string), decimal>();
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line.AccountPath))
                continue;
            var key = (line.AccountPath.Trim(), line.Side, (line.Currency ?? "USD").Trim().ToUpperInvariant());
            totals[key] = totals.GetValueOrDefault(key) + line.Amount;
        }

        return totals;
    }

    private static string? SelectedVersion(RuleDryRunResultDto result)
        => result.SelectedRuleId is null
            ? null
            : result.RuleMatches.FirstOrDefault(match =>
                match.IsMatched && string.Equals(match.RuleId, result.SelectedRuleId, StringComparison.OrdinalIgnoreCase))?.RuleVersion;

    private static IReadOnlyList<string> BlockingCodes(RuleDryRunResultDto result)
        => result.ValidationIssues
            .Where(static issue => issue.Severity == AccountingConfigurationValidationSeverityDto.Critical)
            .Select(static issue => issue.Code)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static code => code, StringComparer.Ordinal)
            .ToArray();

    private static IReadOnlyList<AccountingRuleDefinitionChangeDto> CompareRules(
        IReadOnlyList<PostingRuleDto> baseline,
        IReadOnlyList<PostingRuleDto> candidate)
    {
        var baselineById = baseline.GroupBy(static rule => rule.RuleId.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.OrdinalIgnoreCase);
        var candidateById = candidate.GroupBy(static rule => rule.RuleId.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.OrdinalIgnoreCase);
        var changes = new List<AccountingRuleDefinitionChangeDto>();
        foreach (var ruleId in baselineById.Keys.Union(candidateById.Keys, StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal))
        {
            baselineById.TryGetValue(ruleId, out var before);
            candidateById.TryGetValue(ruleId, out var after);
            var beforeDigest = before is null ? null : AccountingConfigurationRevisions.ComputeRuleDefinitionDigest(before);
            var afterDigest = after is null ? null : AccountingConfigurationRevisions.ComputeRuleDefinitionDigest(after);
            var sameLabel = string.Equals(before?.RuleVersion?.Trim(), after?.RuleVersion?.Trim(), StringComparison.OrdinalIgnoreCase);
            AccountingRuleDefinitionChangeKindDto? change = (before, after) switch
            {
                (null, not null) => AccountingRuleDefinitionChangeKindDto.Added,
                (not null, null) => AccountingRuleDefinitionChangeKindDto.Removed,
                ({ IsArchived: false }, { IsArchived: true }) => AccountingRuleDefinitionChangeKindDto.Archived,
                ({ IsArchived: true }, { IsArchived: false }) => AccountingRuleDefinitionChangeKindDto.Restored,
                _ when beforeDigest != afterDigest => sameLabel
                    ? AccountingRuleDefinitionChangeKindDto.RedefinedUnderSameVersion
                    : AccountingRuleDefinitionChangeKindDto.Revised,
                _ when !sameLabel => AccountingRuleDefinitionChangeKindDto.Relabelled,
                _ => null,
            };
            if (change is { } kind)
                changes.Add(new AccountingRuleDefinitionChangeDto(ruleId, kind, before?.RuleVersion, after?.RuleVersion, beforeDigest, afterDigest));
        }

        return changes;
    }

    private static IReadOnlyList<AccountingChartAccountChangeDto> CompareAccounts(
        IReadOnlyList<ChartOfAccountsNodeDto> baseline,
        IReadOnlyList<ChartOfAccountsNodeDto> candidate)
    {
        var before = PostingChartAccounts.IndexByPath(baseline);
        var after = PostingChartAccounts.IndexByPath(candidate);
        var changes = new List<AccountingChartAccountChangeDto>();
        foreach (var path in before.Keys.Union(after.Keys, StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal))
        {
            var hadPath = before.TryGetValue(path, out var b);
            var hasPath = after.TryGetValue(path, out var a);
            // A duplicate selector has no single account to describe on that side of the comparison.
            if ((hadPath && b is null) || (hasPath && a is null))
                continue;
            AccountingChartAccountChangeKindDto? change = (b, a) switch
            {
                (null, not null) => AccountingChartAccountChangeKindDto.Added,
                (not null, null) => AccountingChartAccountChangeKindDto.Removed,
                ({ IsArchived: false }, { IsArchived: true }) => AccountingChartAccountChangeKindDto.Archived,
                ({ IsArchived: true }, { IsArchived: false }) => AccountingChartAccountChangeKindDto.Restored,
                _ when !string.Equals(NormalizeOptional(b!.AccountType), NormalizeOptional(a!.AccountType), StringComparison.OrdinalIgnoreCase)
                    => AccountingChartAccountChangeKindDto.AccountTypeChanged,
                _ when b!.AccountName != a!.AccountName
                    || !string.Equals(NormalizeOptional(b.Symbol), NormalizeOptional(a.Symbol), StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(NormalizeOptional(b.FinancialAccountId), NormalizeOptional(a.FinancialAccountId), StringComparison.OrdinalIgnoreCase)
                    => AccountingChartAccountChangeKindDto.BindingChanged,
                _ => null,
            };
            if (change is { } kind)
            {
                changes.Add(new AccountingChartAccountChangeDto(path, kind, b?.AccountType, a?.AccountType)
                {
                    BaselineBinding = b is null ? null : new(b.AccountName, b.Symbol, b.FinancialAccountId),
                    CandidateBinding = a is null ? null : new(a.AccountName, a.Symbol, a.FinancialAccountId),
                });
            }
        }

        return changes;
    }

    private sealed record ImpactScenario(string ScenarioId, string DisplayName, string Origin, RuleDryRunRequestDto Request);
}
