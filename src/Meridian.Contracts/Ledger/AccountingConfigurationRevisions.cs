using System.Text.Json;
using System.Text.Json.Nodes;
using Meridian.Contracts.Integrity;

namespace Meridian.Contracts.Ledger;

/// <summary>
/// Builds, digests and compares retained accounting configuration revisions.
/// </summary>
/// <remarks>
/// Digests are SHA-256 over canonical JSON (object members in ordinal key order at every level, array
/// order significant) so a revision digests alike before and after a store round trip that does not
/// preserve member order, such as PostgreSQL <c>jsonb</c>.
/// </remarks>
public static class AccountingConfigurationRevisions
{
    /// <summary>
    /// Captures the content of an active workspace as a revision. The workspace must be active: a
    /// draft's content was never in force and is never retained as if it had been.
    /// </summary>
    public static AccountingConfigurationRevisionDto Capture(
        AccountingConfigurationWorkspaceDto workspace,
        AccountingConfigurationRevisionCaptureDto capture,
        DateTimeOffset retainedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (workspace.Status != AccountingConfigurationStatusDto.Active)
            throw new InvalidOperationException("Only an active accounting configuration can be retained as a revision.");
        if (string.IsNullOrWhiteSpace(workspace.ConfigurationVersion))
            throw new InvalidOperationException("An active accounting configuration must carry a configuration version.");

        var chart = NormalizeChart(workspace.ChartOfAccounts);
        var templates = workspace.JournalTemplates.OrderBy(static t => t.TemplateId, StringComparer.Ordinal).ToArray();
        var rules = workspace.PostingRules.OrderBy(static r => r.RuleId, StringComparer.Ordinal).ToArray();
        var testCases = workspace.RuleTestCases.OrderBy(static c => c.TestCaseId, StringComparer.Ordinal).ToArray();

        return new AccountingConfigurationRevisionDto(
            workspace.FundProfileId,
            workspace.LedgerBookId,
            workspace.ConfigurationVersion.Trim(),
            ComputeContentDigest(chart, templates, rules, testCases),
            workspace.UpdatedAtUtc,
            retainedAtUtc,
            capture,
            chart,
            templates,
            rules,
            testCases,
            rules.Select(DigestRule).ToArray(),
            NormalizeOptional(workspace.TenantId),
            NormalizeOptional(workspace.CompanyId));
    }

    /// <summary>Digest of a rule's accounting-relevant definition, independent of its version label.</summary>
    public static string ComputeRuleDefinitionDigest(PostingRuleDto rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        return DigestCanonical(new RuleDefinition(
            rule.SourceEventType,
            rule.TemplateId,
            rule.EffectiveFrom,
            rule.EffectiveTo,
            rule.Priority,
            rule.Scope,
            rule.Conditions,
            rule.ConditionGroups,
            rule.Formulas,
            rule.Allocations,
            rule.GeneratedPostings));
    }

    public static PostingRuleDefinitionDigestDto DigestRule(PostingRuleDto rule)
        => new(rule.RuleId, rule.RuleVersion, ComputeRuleDefinitionDigest(rule), rule.IsArchived);

    /// <summary>Digest of a workspace's content, comparable with <see cref="AccountingConfigurationRevisionDto.ContentDigest"/>.</summary>
    public static string ComputeContentDigest(AccountingConfigurationWorkspaceDto workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        return ComputeContentDigest(
            NormalizeChart(workspace.ChartOfAccounts),
            workspace.JournalTemplates.OrderBy(static t => t.TemplateId, StringComparer.Ordinal).ToArray(),
            workspace.PostingRules.OrderBy(static r => r.RuleId, StringComparer.Ordinal).ToArray(),
            workspace.RuleTestCases.OrderBy(static c => c.TestCaseId, StringComparer.Ordinal).ToArray());
    }

    /// <summary>Whether the revision's content still digests to the digest it was retained under.</summary>
    public static bool IsContentIntact(AccountingConfigurationRevisionDto revision)
    {
        ArgumentNullException.ThrowIfNull(revision);
        return string.Equals(
            revision.ContentDigest,
            ComputeContentDigest(revision.ChartOfAccounts, revision.JournalTemplates, revision.PostingRules, revision.RuleTestCases),
            StringComparison.Ordinal);
    }

    /// <summary>Whether two revisions describe the same scope.</summary>
    public static bool SameScope(AccountingConfigurationRevisionDto left, AccountingConfigurationRevisionDto right)
        => SameScope(left, right.FundProfileId, right.LedgerBookId, right.TenantId, right.CompanyId);

    public static bool SameScope(
        AccountingConfigurationRevisionDto revision,
        string fundProfileId,
        Guid? ledgerBookId,
        string? tenantId,
        string? companyId)
        => string.Equals(NormalizeFundProfileId(revision.FundProfileId), NormalizeFundProfileId(fundProfileId), StringComparison.OrdinalIgnoreCase)
           && revision.LedgerBookId == ledgerBookId
           && string.Equals(NormalizeOptional(revision.TenantId), NormalizeOptional(tenantId), StringComparison.OrdinalIgnoreCase)
           && string.Equals(NormalizeOptional(revision.CompanyId), NormalizeOptional(companyId), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Decides whether <paramref name="incoming"/> must be appended. Returns <see langword="false"/>
    /// when an identical revision is already retained, and throws when the configuration version is
    /// retained with different content.
    /// </summary>
    public static bool RequiresAppend(
        IEnumerable<AccountingConfigurationRevisionDto> retained,
        AccountingConfigurationRevisionDto incoming)
    {
        ArgumentNullException.ThrowIfNull(retained);
        ArgumentNullException.ThrowIfNull(incoming);
        if (!IsContentIntact(incoming))
            throw new InvalidOperationException(
                $"Configuration revision '{incoming.ConfigurationVersion}' does not match its own content digest.");

        var existing = retained.FirstOrDefault(item =>
            SameScope(item, incoming) &&
            string.Equals(item.ConfigurationVersion, incoming.ConfigurationVersion, StringComparison.Ordinal));
        if (existing is null)
            return true;
        if (!string.Equals(existing.ContentDigest, incoming.ContentDigest, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"Configuration version '{incoming.ConfigurationVersion}' is already retained with different content; a retained revision is never replaced.");
        return false;
    }

    /// <summary>Retained revisions in activation order, oldest first.</summary>
    public static IReadOnlyList<AccountingConfigurationRevisionDto> Order(IEnumerable<AccountingConfigurationRevisionDto> revisions)
        => revisions
            .OrderBy(static item => item.ActivatedAtUtc)
            .ThenBy(static item => item.RetainedAtUtc)
            .ThenBy(static item => item.ConfigurationVersion, StringComparer.Ordinal)
            .ToArray();

    private static string ComputeContentDigest(
        IReadOnlyList<ChartOfAccountsNodeDto> chart,
        IReadOnlyList<JournalEntryTemplateDto> templates,
        IReadOnlyList<PostingRuleDto> rules,
        IReadOnlyList<AccountingRuleTestCaseDto> testCases)
        => DigestCanonical(new RevisionContent(chart, templates, rules, testCases));

    private static string DigestCanonical<T>(T value)
    {
        var node = JsonSerializer.SerializeToNode(value);
        return Sha256Digest.ComputeUtf8(Canonicalize(node)?.ToJsonString() ?? "null");
    }

    private static JsonNode? Canonicalize(JsonNode? node)
        => node switch
        {
            JsonObject jsonObject => new JsonObject(jsonObject
                .Where(static property => !IsEmptyContributors(property))
                .OrderBy(static property => property.Key, StringComparer.Ordinal)
                .Select(static property => KeyValuePair.Create(property.Key, Canonicalize(property.Value)))),
            JsonArray jsonArray => new JsonArray([.. jsonArray.Select(static item => Canonicalize(item))]),
            _ => node?.DeepClone(),
        };

    // An empty contributor list means the same as an absent one (see AccountingRuleVersionDto).
    private static bool IsEmptyContributors(KeyValuePair<string, JsonNode?> property)
        => property.Key == nameof(AccountingRuleVersionDto.Contributors) && property.Value is JsonArray { Count: 0 };

    // Optional chart bindings are retained as null when blank, as the stores reload them.
    private static ChartOfAccountsNodeDto[] NormalizeChart(IEnumerable<ChartOfAccountsNodeDto> chart)
        => chart
            .Select(static node => node with
            {
                ParentPath = NormalizeOptional(node.ParentPath),
                Symbol = NormalizeOptional(node.Symbol),
                FinancialAccountId = NormalizeOptional(node.FinancialAccountId),
                AccountCode = NormalizeOptional(node.AccountCode),
            })
            .OrderBy(static node => node.Path, StringComparer.Ordinal)
            .ThenBy(static node => node.NodeId, StringComparer.Ordinal)
            .ToArray();

    private static string NormalizeFundProfileId(string? value)
        => string.IsNullOrWhiteSpace(value) ? "default-fund" : value.Trim();

    private static string? NormalizeOptional(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private sealed record RevisionContent(
        IReadOnlyList<ChartOfAccountsNodeDto> ChartOfAccounts,
        IReadOnlyList<JournalEntryTemplateDto> JournalTemplates,
        IReadOnlyList<PostingRuleDto> PostingRules,
        IReadOnlyList<AccountingRuleTestCaseDto> RuleTestCases);

    private sealed record RuleDefinition(
        string SourceEventType,
        string TemplateId,
        DateOnly? EffectiveFrom,
        DateOnly? EffectiveTo,
        int Priority,
        LedgerDimensionSetDto? Scope,
        IReadOnlyList<AccountingRuleConditionDto> Conditions,
        IReadOnlyList<AccountingRuleConditionGroupDto> ConditionGroups,
        IReadOnlyList<AccountingRuleFormulaDto> Formulas,
        IReadOnlyList<AllocationRuleDto> Allocations,
        IReadOnlyList<GeneratedPostingLineDto> GeneratedPostings);
}
