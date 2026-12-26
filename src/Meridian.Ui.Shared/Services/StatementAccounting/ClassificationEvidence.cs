using Meridian.Contracts.Ledger;
using Meridian.FinancialOperations.AccountingClassification;
using Meridian.FinancialOperations.Reconciliation;
using Meridian.Ledger;

namespace Meridian.Ui.Shared.Services;

/// <summary>Canonical evidence shared by the workbench and certified reporting dependency index.</summary>
internal static class ClassificationEvidence
{
    internal const string Prefix = "meridian://classification/";
    internal const string KeyPrefix = "statement-classification|";

    internal static bool IsProtected(ManualJournalEntryDraftDto? draft) =>
        draft?.TreasuryContext?.IdempotencyKey?.Trim().StartsWith(KeyPrefix, StringComparison.OrdinalIgnoreCase) == true ||
        draft?.EvidenceLinks?.Any(IsLink) == true || draft?.Lines?.Any(l => IsLink(l.EvidenceLink)) == true;

    internal static bool IsLink(string? link) => link?.Trim().StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) == true;

    internal static string Link(string type, string id) => $"{Prefix}{type}/{Uri.EscapeDataString(id)}";

    internal static IEnumerable<string> SourceLinks(ClassificationDecision decision)
    {
        var source = decision.Source;
        yield return Link("FinancialTransaction", source.EconomicId);
        yield return Link("FinancialRevision", source.RevisionId);
        yield return Link("StatementRun", source.RunId);
        if (source.BatchId != Guid.Empty)
            yield return Link("FinancialImportBatch", source.BatchId.ToString("D"));
        if (decision.Rule is { } rule)
            yield return Link("ClassificationRule", FormattableString.Invariant($"{rule.RuleId:D}@{rule.Revision}"));
        if (decision.Review is { } review)
        {
            yield return Link("ClassificationDecision", review.CommandId.ToString("D"));
            yield return Link("ClassificationEvidence", review.EvidenceId);
        }
    }

    internal static JournalEvidenceReference Reference(string link, DateTimeOffset at, string actor)
    {
        var parts = link[Prefix.Length..].Split('/', 2);
        if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]))
            throw new InvalidOperationException("The retained classification evidence is malformed.");
        return new(link, link, "statement-accounting", "Meridian", at, actor,
            SubjectId: Uri.UnescapeDataString(parts[1]), SubjectType: parts[0]);
    }

    internal static Guid PrimaryAccount(ManualJournalEntryDraftDto draft)
    {
        var prefix = Prefix + "PrimaryAccount/";
        var link = draft.EvidenceLinks.SingleOrDefault(s => s.StartsWith(prefix, StringComparison.Ordinal));
        return link is not null && Guid.TryParse(link[prefix.Length..], out var account) && account != Guid.Empty
            ? account : throw new InvalidOperationException("The retained statement account is unavailable.");
    }

    internal static AutomatedJournalDraft Attach(AutomatedJournalDraft draft, Guid accountId,
        ClassificationDecision decision, ClassificationDecision? other, DateTimeOffset at, string actor)
    {
        var links = SourceLinks(decision).Append(Link("PrimaryAccount", accountId.ToString("D")));
        if (other is not null)
            links = links.Concat(SourceLinks(other));
        if (decision.Review?.Review?.RelatedJournalEntryId is { } prior)
            links = links.Append(Link("JournalEntry", prior.ToString("D")));
        if (decision.Review?.Review?.ShortCarry is { } instruction)
            links = links.Append(Link("TaxLot", instruction.TaxLotRecordId.ToString("D")));
        var evidence = links.Distinct(StringComparer.Ordinal).Select(s => Reference(s, at, actor))
            .Concat(draft.Metadata.EvidenceReferences).ToArray();
        return draft with
        {
            Event = draft.Event with { EvidenceReferences = evidence },
            Metadata = draft.Metadata with { EvidenceReferences = evidence }
        };
    }
}
