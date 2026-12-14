using System.Text.Json.Serialization;

namespace Meridian.Contracts.Ledger;

/// <summary>How a retained configuration revision came to be captured.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AccountingConfigurationRevisionCaptureDto>))]
public enum AccountingConfigurationRevisionCaptureDto
{
    /// <summary>Captured by the activation that made this configuration version active.</summary>
    Activation = 0,

    /// <summary>
    /// Captured from the stored workspace while it was still <see cref="AccountingConfigurationStatusDto.Active"/>
    /// under this configuration version, immediately before a draft edit superseded it. Used when the
    /// activation itself did not retain a revision (an interrupted activation, or a scope activated
    /// before revision retention existed). The content is the active content, never a reconstruction.
    /// </summary>
    SupersededActiveWorkspace = 1
}

/// <summary>Content digest of one posting rule's accounting-relevant definition.</summary>
/// <remarks>
/// The digest covers what decides a journal — source event, template, effective window, priority,
/// scope, conditions, formulas, allocations and generated postings — and nothing that only describes
/// the rule (display name, description, version history, promotion approval). Two rules with the same
/// digest generate the same lines for the same event.
/// </remarks>
public sealed record PostingRuleDefinitionDigestDto(
    string RuleId,
    string RuleVersion,
    string DefinitionDigest,
    bool IsArchived);

/// <summary>Listing view of a retained configuration revision, without its content.</summary>
public sealed record AccountingConfigurationRevisionSummaryDto(
    string FundProfileId,
    Guid? LedgerBookId,
    string ConfigurationVersion,
    string ContentDigest,
    DateTimeOffset ActivatedAtUtc,
    DateTimeOffset RetainedAtUtc,
    AccountingConfigurationRevisionCaptureDto Capture,
    int PostingRuleCount,
    int ChartAccountCount,
    int JournalTemplateCount,
    int RuleTestCaseCount,
    string? TenantId = null,
    string? CompanyId = null);

/// <summary>
/// An immutable copy of an activated accounting configuration: the chart, templates, posting rules
/// and rule test cases exactly as they were active under <see cref="ConfigurationVersion"/>.
/// </summary>
/// <remarks>
/// <para>The workspace store keeps one mutable workspace per scope; editing it after activation
/// replaces the content a posted journal was generated under. A revision keeps that content so a
/// journal that names a configuration version, rule id and rule version can be explained by the rule
/// definition that was actually in force, not by whatever the workspace holds today.</para>
/// <para><see cref="ContentDigest"/> is a SHA-256 over canonical JSON of the four content collections.
/// A store refuses a second revision under the same configuration version with a different digest.</para>
/// </remarks>
public sealed record AccountingConfigurationRevisionDto(
    string FundProfileId,
    Guid? LedgerBookId,
    string ConfigurationVersion,
    string ContentDigest,
    DateTimeOffset ActivatedAtUtc,
    DateTimeOffset RetainedAtUtc,
    AccountingConfigurationRevisionCaptureDto Capture,
    IReadOnlyList<ChartOfAccountsNodeDto> ChartOfAccounts,
    IReadOnlyList<JournalEntryTemplateDto> JournalTemplates,
    IReadOnlyList<PostingRuleDto> PostingRules,
    IReadOnlyList<AccountingRuleTestCaseDto> RuleTestCases,
    IReadOnlyList<PostingRuleDefinitionDigestDto> RuleDefinitions,
    string? TenantId = null,
    string? CompanyId = null)
{
    public AccountingConfigurationRevisionSummaryDto ToSummary()
        => new(
            FundProfileId,
            LedgerBookId,
            ConfigurationVersion,
            ContentDigest,
            ActivatedAtUtc,
            RetainedAtUtc,
            Capture,
            PostingRules.Count,
            ChartOfAccounts.Count,
            JournalTemplates.Count,
            RuleTestCases.Count,
            TenantId,
            CompanyId);
}

/// <summary>
/// Append-only retention of activated accounting configuration revisions.
/// </summary>
/// <remarks>
/// Implementations must be idempotent on (scope, configuration version): retaining the same content
/// again writes nothing, and retaining different content under a retained version throws
/// <see cref="InvalidOperationException"/> rather than replacing history.
/// </remarks>
public interface IAccountingConfigurationRevisionStore
{
    Task RetainRevisionAsync(AccountingConfigurationRevisionDto revision, CancellationToken ct = default);

    /// <summary>Retained revisions for one scope, oldest activation first.</summary>
    Task<IReadOnlyList<AccountingConfigurationRevisionDto>> ListRevisionsAsync(
        string fundProfileId,
        Guid? ledgerBookId = null,
        CancellationToken ct = default,
        string? tenantId = null,
        string? companyId = null);
}

/// <summary>
/// Read access to retained configuration revisions and read-only rule-change impact assessment.
/// Nothing on this interface posts, activates or edits configuration.
/// </summary>
public interface IAccountingConfigurationRevisionService
{
    Task<IReadOnlyList<AccountingConfigurationRevisionSummaryDto>> ListConfigurationRevisionsAsync(
        string? fundProfileId,
        Guid? ledgerBookId = null,
        CancellationToken ct = default,
        string? tenantId = null,
        string? companyId = null);

    /// <summary>The retained revision for a configuration version, or <see langword="null"/> when none is retained.</summary>
    Task<AccountingConfigurationRevisionDto?> GetConfigurationRevisionAsync(
        string? fundProfileId,
        string configurationVersion,
        Guid? ledgerBookId = null,
        CancellationToken ct = default,
        string? tenantId = null,
        string? companyId = null);

    Task<AccountingConfigurationImpactDto> AssessConfigurationImpactAsync(
        AccountingConfigurationImpactRequestDto request,
        CancellationToken ct = default);
}

/// <summary>Request to compare the current configuration with a retained revision.</summary>
/// <param name="BaselineConfigurationVersion">
/// The retained revision to compare against. Omitted: the most recently activated retained revision.
/// </param>
/// <param name="AdditionalScenarios">
/// Synthetic source events evaluated alongside the retained rule test cases. They are evaluated only;
/// nothing is posted, retained or activated.
/// </param>
public sealed record AccountingConfigurationImpactRequestDto(
    string FundProfileId,
    string Actor,
    Guid? LedgerBookId = null,
    string? BaselineConfigurationVersion = null,
    IReadOnlyList<RuleDryRunRequestDto>? AdditionalScenarios = null,
    string? TenantId = null,
    string? CompanyId = null)
{
    public IReadOnlyList<RuleDryRunRequestDto> AdditionalScenarios { get; init; } =
        AdditionalScenarios ?? [];
}

[JsonConverter(typeof(JsonStringEnumConverter<AccountingRuleDefinitionChangeKindDto>))]
public enum AccountingRuleDefinitionChangeKindDto
{
    Added = 0,
    Removed = 1,
    /// <summary>The definition changed and the rule version label changed with it.</summary>
    Revised = 2,
    /// <summary>
    /// The definition changed while the rule version label stayed the same. Activation refuses this
    /// for a version label that a retained revision already holds.
    /// </summary>
    RedefinedUnderSameVersion = 3,
    /// <summary>Only the version label changed; the definition is identical.</summary>
    Relabelled = 4,
    Archived = 5,
    Restored = 6
}

public sealed record AccountingRuleDefinitionChangeDto(
    string RuleId,
    AccountingRuleDefinitionChangeKindDto Change,
    string? BaselineRuleVersion,
    string? CandidateRuleVersion,
    string? BaselineDefinitionDigest,
    string? CandidateDefinitionDigest);

[JsonConverter(typeof(JsonStringEnumConverter<AccountingChartAccountChangeKindDto>))]
public enum AccountingChartAccountChangeKindDto
{
    Added = 0,
    Removed = 1,
    Archived = 2,
    Restored = 3,
    AccountTypeChanged = 4,
    BindingChanged = 5
}

public sealed record AccountingChartAccountChangeDto(
    string AccountPath,
    AccountingChartAccountChangeKindDto Change,
    string? BaselineAccountType,
    string? CandidateAccountType)
{
    public AccountingChartBindingDto? BaselineBinding { get; init; }
    public AccountingChartBindingDto? CandidateBinding { get; init; }
}

/// <summary>Chart identity and scope constraints compared during a synthetic rehearsal.</summary>
public sealed record AccountingChartBindingDto(string AccountName, string? Symbol, string? FinancialAccountId);

[JsonConverter(typeof(JsonStringEnumConverter<AccountingScenarioImpactKindDto>))]
public enum AccountingScenarioImpactKindDto
{
    /// <summary>Same selected rule and version, same journal lines, same postability.</summary>
    Unchanged = 0,
    /// <summary>Same journal lines, but a different rule or rule version would produce them.</summary>
    RuleSelectionChanged = 1,
    /// <summary>Both configurations produce a postable journal, with different lines.</summary>
    JournalChanged = 2,
    /// <summary>The baseline produced a postable journal; the candidate does not.</summary>
    NewlyBlocked = 3,
    /// <summary>The baseline did not produce a postable journal; the candidate does.</summary>
    NewlyPostable = 4,
    /// <summary>Neither configuration produces a postable journal.</summary>
    BlockedInBoth = 5,
    /// <summary>Generated amounts are equal but a referenced account classification or binding changed.</summary>
    AccountMappingChanged = 6
}

/// <summary>
/// The amount one configuration posts to an account on one side, summed across that configuration's
/// generated lines. A side absent from one configuration is <see langword="null"/>, not zero.
/// </summary>
public sealed record AccountingScenarioLineDifferenceDto(
    string AccountPath,
    AccountingTemplateLineSideDto Side,
    string Currency,
    decimal? BaselineAmount,
    decimal? CandidateAmount);

public sealed record AccountingScenarioImpactDto(
    string ScenarioId,
    string DisplayName,
    string Origin,
    string SourceEventType,
    DateOnly EffectiveDate,
    decimal EventAmount,
    string Currency,
    AccountingScenarioImpactKindDto Impact,
    string? BaselineSelectedRuleId,
    string? BaselineSelectedRuleVersion,
    bool BaselinePostable,
    IReadOnlyList<string> BaselineBlockingIssueCodes,
    string? CandidateSelectedRuleId,
    string? CandidateSelectedRuleVersion,
    bool CandidatePostable,
    IReadOnlyList<string> CandidateBlockingIssueCodes,
    IReadOnlyList<AccountingScenarioLineDifferenceDto> LineDifferences)
{
    /// <summary>Changes to classifications or bindings referenced by this synthetic event.</summary>
    public IReadOnlyList<AccountingChartAccountChangeDto> AffectedAccountMappings { get; init; } = [];
}

/// <summary>
/// Read-only comparison of the current (usually draft) configuration with a retained activated
/// revision. Evaluating it posts, activates and retains nothing.
/// </summary>
public sealed record AccountingConfigurationImpactDto(
    string FundProfileId,
    Guid? LedgerBookId,
    DateTimeOffset AssessedAtUtc,
    string AssessedBy,
    AccountingConfigurationRevisionSummaryDto? Baseline,
    string CandidateConfigurationVersion,
    AccountingConfigurationStatusDto CandidateStatus,
    string CandidateContentDigest,
    bool CandidateMatchesBaseline,
    IReadOnlyList<AccountingRuleDefinitionChangeDto> RuleChanges,
    IReadOnlyList<AccountingChartAccountChangeDto> AccountChanges,
    IReadOnlyList<AccountingScenarioImpactDto> Scenarios,
    IReadOnlyList<AccountingConfigurationValidationIssueDto> Issues)
{
    public int ChangedScenarioCount => Scenarios.Count(static s =>
        s.Impact is not AccountingScenarioImpactKindDto.Unchanged and not AccountingScenarioImpactKindDto.BlockedInBoth);

    public int NewlyBlockedScenarioCount => Scenarios.Count(static s => s.Impact == AccountingScenarioImpactKindDto.NewlyBlocked);
}
