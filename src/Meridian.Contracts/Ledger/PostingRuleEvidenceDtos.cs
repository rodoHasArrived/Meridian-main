using System.Text.Json.Serialization;

namespace Meridian.Contracts.Ledger;

/// <summary>
/// Whether the posting rule behind a journal was in force: part of an activated configuration, or an
/// edit nobody has activated.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<PostingRuleActivationStandingDto>))]
public enum PostingRuleActivationStandingDto
{
    /// <summary>The configuration that was evaluated was itself active.</summary>
    Activated = 0,

    /// <summary>
    /// The configuration holds edits that are not activated, but the last activated configuration
    /// selects the same rule definition and produces the same journal for this event.
    /// </summary>
    MatchesActivated = 1,

    /// <summary>
    /// The journal depends on edits that are not activated: the last activated configuration would
    /// select another rule, produce another journal, or produce none.
    /// </summary>
    DiffersFromActivated = 2,

    /// <summary>No readable activated configuration is retained for this scope to compare with.</summary>
    NoActivatedRevision = 3
}

/// <summary>
/// The posting rule that produced a journal, and the configuration it came from, recorded when the
/// event was evaluated.
/// </summary>
/// <remarks>
/// <para>Editing a configuration keeps its <see cref="ConfigurationVersion"/> label until the next
/// activation, so the label alone cannot tell an activated rule from a later edit. The definition digest,
/// the edit instant and <see cref="Standing"/> do.</para>
/// <para>On a posted journal this is immutable evidence of what was true at posting. It is stored under
/// <see cref="JournalTag"/> and is never rebuilt from current configuration. A journal posted before the
/// evidence existed has none.</para>
/// </remarks>
/// <param name="RuleDefinitionDigest"><see cref="AccountingConfigurationRevisions.ComputeRuleDefinitionDigest"/> of the selected rule.</param>
/// <param name="ConfigurationUpdatedAtUtc">When the evaluated configuration was last saved.</param>
/// <param name="ActivatedConfigurationVersion">
/// The activated configuration that holds, or was compared with, this rule. Null when none is retained.
/// </param>
/// <param name="DifferencesFromActivated">
/// For <see cref="PostingRuleActivationStandingDto.DiffersFromActivated"/> and
/// <see cref="PostingRuleActivationStandingDto.NoActivatedRevision"/>: what differs, or why nothing could be compared.
/// </param>
public sealed record PostingRuleEvidenceDto(
    int SchemaVersion,
    string RuleId,
    string RuleVersion,
    string RuleDefinitionDigest,
    string ConfigurationVersion,
    AccountingConfigurationStatusDto ConfigurationStatus,
    DateTimeOffset ConfigurationUpdatedAtUtc,
    PostingRuleActivationStandingDto Standing,
    string? ActivatedConfigurationVersion,
    IReadOnlyList<string> DifferencesFromActivated)
{
    public const int CurrentSchemaVersion = 1;

    /// <summary>Journal metadata tag holding this record as JSON.</summary>
    public const string JournalTag = "posting.ruleEvidence.v1";

    public IReadOnlyList<string> DifferencesFromActivated { get; init; } = DifferencesFromActivated ?? [];

    /// <summary>
    /// The rule as evaluated, kept only when no activated configuration retains it. Without this copy the
    /// next edit would destroy the only definition that explains the journal.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PostingRuleDto? UnactivatedRule { get; init; }

    /// <summary>Whether an activated configuration stands behind this rule and its journal.</summary>
    [JsonIgnore]
    public bool IsBackedByActivation
        => Standing is PostingRuleActivationStandingDto.Activated or PostingRuleActivationStandingDto.MatchesActivated;

    /// <summary>One sentence stating the standing, shared by every surface that shows it.</summary>
    [JsonIgnore]
    public string StandingSummary => Standing switch
    {
        PostingRuleActivationStandingDto.Activated =>
            $"Rule {RuleId} {RuleVersion} is part of the activated configuration.",
        PostingRuleActivationStandingDto.MatchesActivated =>
            $"The configuration has edits that are not activated, but the activated configuration gives the same rule and journal ({RuleId} {RuleVersion}).",
        PostingRuleActivationStandingDto.DiffersFromActivated =>
            $"Rule {RuleId} {RuleVersion} depends on edits that are not activated.",
        _ => $"Rule {RuleId} {RuleVersion} has never been activated in this scope.",
    };
}

/// <summary>The rule definition a reviewer saw, submitted with their approval so a later edit is refused.</summary>
public sealed record ReviewedPostingRuleDto(string RuleId, string RuleVersion, string RuleDefinitionDigest);

/// <summary>What a posted journal can prove about the posting rule that produced it.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PostedJournalRuleLineageStateDto>))]
public enum PostedJournalRuleLineageStateDto
{
    /// <summary>The journal names no posting rule: it was entered by hand or posted by another process.</summary>
    RuleNotRecorded = 0,

    /// <summary>The definition that produced the journal is retained and matches the digest recorded at posting.</summary>
    DefinitionRetained = 1,

    /// <summary>
    /// The journal names a rule and version but predates rule evidence. Any definition returned is the one
    /// an activated configuration holds under that label; the journal does not prove it was the one used.
    /// </summary>
    LabelOnly = 2,

    /// <summary>The journal recorded its rule, but the definition cannot be read or no longer matches.</summary>
    DefinitionUnavailable = 3
}

/// <summary>How today's rule compares with the definition behind a posted journal.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PostedJournalRuleComparisonDto>))]
public enum PostedJournalRuleComparisonDto
{
    NotCompared = 0,
    Unchanged = 1,
    Changed = 2,
    Archived = 3,
    Removed = 4
}

/// <summary>
/// Read-only account of the posting rule behind one posted journal. Reading it changes nothing, and a
/// later rule change never alters the journal it describes.
/// </summary>
/// <param name="Rule">The definition behind the journal, subject to <paramref name="State"/>.</param>
/// <param name="RuleConfigurationVersion">The activated configuration <paramref name="Rule"/> was read from; null when the journal itself holds it.</param>
/// <param name="CurrentRuleVersion">Version label of the same rule in today's configuration.</param>
public sealed record PostedJournalRuleLineageDto(
    Guid JournalEntryId,
    Guid LedgerBookId,
    Guid PeriodId,
    DateTimeOffset PostedAtUtc,
    PostedJournalRuleLineageStateDto State,
    string Summary,
    string? RuleId,
    string? RuleVersion,
    PostingRuleEvidenceDto? Evidence,
    PostingRuleDto? Rule,
    string? RuleConfigurationVersion,
    PostedJournalRuleComparisonDto CurrentComparison,
    string? CurrentRuleVersion);
