using System.Text.Json;
using Meridian.Contracts.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.FinancialOperations.Ledger;

/// <summary>Reads what a posted journal can prove about the posting rule that produced it.</summary>
public interface IPostedJournalRuleLineageReader
{
    Task<PostedJournalRuleLineageDto> ReadAsync(
        LedgerJournalEntryRecord journal,
        LedgerBookRecord book,
        string? tenantId = null,
        string? companyId = null,
        CancellationToken ct = default);
}

/// <summary>
/// Resolves a posted journal to the rule definition behind it, using only the journal's own evidence and
/// retained activated configurations.
/// </summary>
/// <remarks>
/// Current configuration is used for one thing: saying whether the rule has changed since. It never
/// supplies the definition, because today's rule is not evidence of what produced an earlier journal.
/// </remarks>
public sealed class PostedJournalRuleLineageReader(
    IAccountingConfigurationRevisionStore? revisionStore = null,
    IAccountingConfigurationService? configurationService = null) : IPostedJournalRuleLineageReader
{
    private static readonly JsonSerializerOptions EvidenceJsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<PostedJournalRuleLineageDto> ReadAsync(
        LedgerJournalEntryRecord journal,
        LedgerBookRecord book,
        string? tenantId = null,
        string? companyId = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(book);
        ct.ThrowIfCancellationRequested();

        var evidenceJson = Tag(journal, PostingRuleEvidenceDto.JournalTag);
        var ruleId = Tag(journal, "postingRuleId");
        var ruleVersion = Tag(journal, "postingRuleVersion");
        if (evidenceJson is null && ruleId is null)
            return Result(PostedJournalRuleLineageStateDto.RuleNotRecorded, "This journal names no posting rule.");

        var revisions = await LoadRevisionsAsync(book, tenantId, companyId, ct).ConfigureAwait(false);
        if (evidenceJson is null)
        {
            // Activation refuses to reuse a retained label for another definition, so the label resolves to
            // one definition. It still cannot show that an unactivated edit was not used instead.
            var labelled = revisions
                .Where(revision => revision.ActivatedAtUtc <= journal.CreatedAt)
                .Reverse()
                .Select(revision => (Revision: revision, Rule: FindRule(revision.PostingRules, ruleId!, ruleVersion)))
                .FirstOrDefault(static item => item.Rule is not null);
            return await CompareAsync(Result(
                PostedJournalRuleLineageStateDto.LabelOnly,
                labelled.Rule is null
                    ? "This journal records the rule's name and version only, and no activated configuration from before it was posted holds them."
                    : "This journal records the rule's name and version only. The definition shown was activated under that version before it was posted; the journal does not prove it was the one used.",
                rule: labelled.Rule,
                ruleConfigurationVersion: labelled.Rule is null ? null : labelled.Revision.ConfigurationVersion)).ConfigureAwait(false);
        }

        var evidence = ParseEvidence(evidenceJson);
        if (evidence is null)
            return Result(PostedJournalRuleLineageStateDto.DefinitionUnavailable, "The rule evidence recorded on this journal cannot be read.");

        ruleId = evidence.RuleId;
        ruleVersion = evidence.RuleVersion;
        if (evidence.UnactivatedRule is { } unactivated)
        {
            return DigestMatches(unactivated, evidence)
                ? await CompareAsync(Result(
                    PostedJournalRuleLineageStateDto.DefinitionRetained,
                    $"{evidence.StandingSummary} The journal keeps its own copy of the definition.",
                    evidence, unactivated)).ConfigureAwait(false)
                : Result(PostedJournalRuleLineageStateDto.DefinitionUnavailable,
                    "The rule copy kept on this journal no longer matches the digest recorded at posting.", evidence);
        }

        var source = revisions.LastOrDefault(revision =>
            string.Equals(revision.ConfigurationVersion, evidence.ActivatedConfigurationVersion, StringComparison.Ordinal));
        if (source is null)
            return Result(PostedJournalRuleLineageStateDto.DefinitionUnavailable,
                $"The activated configuration this journal was posted under ('{evidence.ActivatedConfigurationVersion}') is not retained or no longer matches its content digest.", evidence);
        var retained = FindRule(source.PostingRules, evidence.RuleId, evidence.RuleVersion);
        return retained is not null && DigestMatches(retained, evidence)
            ? await CompareAsync(Result(
                PostedJournalRuleLineageStateDto.DefinitionRetained,
                evidence.StandingSummary,
                evidence, retained, source.ConfigurationVersion)).ConfigureAwait(false)
            : Result(PostedJournalRuleLineageStateDto.DefinitionUnavailable,
                $"Activated configuration '{source.ConfigurationVersion}' does not hold the rule definition recorded at posting.", evidence);

        PostedJournalRuleLineageDto Result(
            PostedJournalRuleLineageStateDto state,
            string summary,
            PostingRuleEvidenceDto? recorded = null,
            PostingRuleDto? rule = null,
            string? ruleConfigurationVersion = null)
            => new(
                journal.Entry.JournalEntryId,
                book.LedgerBookId,
                journal.PeriodId,
                journal.CreatedAt,
                state,
                summary,
                ruleId,
                ruleVersion,
                recorded,
                rule,
                ruleConfigurationVersion,
                PostedJournalRuleComparisonDto.NotCompared,
                CurrentRuleVersion: null);

        async Task<PostedJournalRuleLineageDto> CompareAsync(PostedJournalRuleLineageDto lineage)
        {
            if (configurationService is null || lineage.Rule is not { } posted)
                return lineage;
            var workspace = await configurationService
                .GetWorkspaceAsync(book.FundProfileId, book.LedgerBookId, ct, tenantId, companyId)
                .ConfigureAwait(false);
            var current = workspace.PostingRules.FirstOrDefault(rule =>
                string.Equals(rule.RuleId, posted.RuleId, StringComparison.OrdinalIgnoreCase));
            return lineage with
            {
                CurrentRuleVersion = current?.RuleVersion,
                CurrentComparison = current switch
                {
                    null => PostedJournalRuleComparisonDto.Removed,
                    { IsArchived: true } => PostedJournalRuleComparisonDto.Archived,
                    _ when Digest(current) == Digest(posted) => PostedJournalRuleComparisonDto.Unchanged,
                    _ => PostedJournalRuleComparisonDto.Changed
                }
            };
        }
    }

    /// <summary>Retained configurations whose content still matches its digest, oldest activation first.</summary>
    private async Task<IReadOnlyList<AccountingConfigurationRevisionDto>> LoadRevisionsAsync(
        LedgerBookRecord book, string? tenantId, string? companyId, CancellationToken ct)
    {
        if (revisionStore is null)
            return [];
        var revisions = await revisionStore
            .ListRevisionsAsync(book.FundProfileId, book.LedgerBookId, ct, tenantId, companyId)
            .ConfigureAwait(false);
        return revisions.Where(AccountingConfigurationRevisions.IsContentIntact).ToArray();
    }

    private static PostingRuleEvidenceDto? ParseEvidence(string json)
    {
        try
        {
            var evidence = JsonSerializer.Deserialize<PostingRuleEvidenceDto>(json, EvidenceJsonOptions);
            return evidence is { SchemaVersion: PostingRuleEvidenceDto.CurrentSchemaVersion }
                   && !string.IsNullOrWhiteSpace(evidence.RuleId)
                   && !string.IsNullOrWhiteSpace(evidence.RuleDefinitionDigest)
                ? evidence
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static PostingRuleDto? FindRule(IEnumerable<PostingRuleDto> rules, string ruleId, string? ruleVersion)
        => rules.FirstOrDefault(rule =>
            string.Equals(rule.RuleId.Trim(), ruleId.Trim(), StringComparison.OrdinalIgnoreCase)
            && string.Equals(rule.RuleVersion?.Trim(), ruleVersion?.Trim(), StringComparison.OrdinalIgnoreCase));

    private static bool DigestMatches(PostingRuleDto rule, PostingRuleEvidenceDto evidence)
        => string.Equals(Digest(rule), evidence.RuleDefinitionDigest, StringComparison.Ordinal);

    private static string Digest(PostingRuleDto rule)
        => AccountingConfigurationRevisions.ComputeRuleDefinitionDigest(rule);

    private static string? Tag(LedgerJournalEntryRecord journal, string name)
        => journal.Entry.Metadata.Tags?
            .FirstOrDefault(tag => string.Equals(tag.Key, name, StringComparison.OrdinalIgnoreCase)).Value is { } value
           && !string.IsNullOrWhiteSpace(value) ? value : null;
}
