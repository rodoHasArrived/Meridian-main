using System.Text.Json;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.FinancialOperations.Ledger;

public sealed partial class AccountingPostingCandidatePostService
{
    /// <summary>
    /// Refuses an approval given for another rule definition. Equal accounts and amounts are not enough:
    /// a revised rule can reach the same lines for this event through different conditions or treatment.
    /// </summary>
    private static void RequireReviewedRule(ReviewedPostingRuleDto? reviewed, PostingRuleEvidenceDto? current)
    {
        if (reviewed is null)
            return;
        if (current is null
            || !string.Equals(reviewed.RuleId?.Trim(), current.RuleId, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(reviewed.RuleVersion?.Trim(), current.RuleVersion, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(reviewed.RuleDefinitionDigest?.Trim(), current.RuleDefinitionDigest, StringComparison.Ordinal))
            throw new InvalidOperationException(
                "The posting rule changed after this candidate was reviewed. Build and review a fresh candidate before posting.");
    }

    /// <summary>
    /// Records the rule behind a first posting, and refuses it when the ledger requires activated rules.
    /// A retry of a journal already in the ledger keeps what that journal recorded, including nothing:
    /// today's configuration is not evidence of what was in force when it posted.
    /// </summary>
    private LedgerJournalEntryWrite BindRuleEvidence(
        LedgerJournalEntryWrite write, PostingRuleEvidenceDto? evidence, LedgerJournalEntryRecord? existing)
    {
        if (existing is not null)
            return WithJournalTag(write, PostingRuleEvidenceDto.JournalTag,
                existing.Entry.Metadata.Tags?.GetValueOrDefault(PostingRuleEvidenceDto.JournalTag));

        if (_activationOptions.Refusal(evidence) is { } refusal)
            throw new InvalidOperationException(refusal);
        return WithJournalTag(write, PostingRuleEvidenceDto.JournalTag,
            evidence is null ? null : JsonSerializer.Serialize(evidence, CanonicalJsonOptions));
    }

    private static LedgerJournalEntryWrite WithJournalTag(LedgerJournalEntryWrite write, string tag, string? value)
    {
        if (value is null)
            return write;
        var entry = write.Entry;
        var tags = new Dictionary<string, string>(entry.Metadata.Tags ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase)
        {
            [tag] = value
        };
        return write with
        {
            Entry = new JournalEntry(entry.JournalEntryId, entry.Timestamp, entry.Description,
                entry.Lines, entry.Metadata with { Tags = tags })
        };
    }
}
