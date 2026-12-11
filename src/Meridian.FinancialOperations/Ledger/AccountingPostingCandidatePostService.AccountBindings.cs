using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.FinancialOperations.Ledger;

public sealed partial class AccountingPostingCandidatePostService
{
    private const string ResolvedAccountsTag = "posting.resolvedAccounts.v1";

    private static bool AccountBindingsMatch(
        IReadOnlyList<PostingLineAccountBindingDto>? expected, IReadOnlyList<PostingLineAccountBindingDto>? actual)
    {
        if (expected is null || actual is null)
            return expected is null && actual is null;
        if (expected.Count != actual.Count)
            return false;
        for (var index = 0; index < expected.Count; index++)
        {
            var left = expected[index];
            var right = actual[index];
            // Decimal equality preserves value across wire representations with a different scale.
            // Dimension dictionaries compare by content, independently of member order.
            if (left is null || right is null || (left with { Dimensions = null }) != (right with { Dimensions = null })
                || !PayloadEquals(left.Dimensions, right.Dimensions))
                return false;
        }
        return true;
    }

    internal static void RequireReviewedAccounts(
        IReadOnlyList<PostingLineAccountBindingDto>? reviewed,
        AccountingPostingCandidateWriteResult rebuilt)
    {
        if (reviewed is not { Count: > 0 } || rebuilt.Candidate.ResolvedAccounts is not { } bindings
            || rebuilt.Write is not { } write || !AccountBindingsMatch(reviewed, bindings))
            throw new InvalidOperationException("The reviewed account binding is missing or stale. Build and review a fresh candidate before posting.");

        RequireJournalAccountBindings(bindings, rebuilt.Candidate.GeneratedPostingLines, write.Entry);
    }

    internal static void RequireBookCurrency(AccountingPostingCandidateWriteResult candidate, string bookCurrency)
    {
        var bindings = candidate.Candidate.ResolvedAccounts!;
        for (var index = 0; index < bindings.Count; index++)
        {
            var leg = candidate.Write!.Entry.Lines[index].Currency;
            if (!string.Equals(bindings[index].Currency, bookCurrency, StringComparison.OrdinalIgnoreCase)
                || leg is not null && !string.Equals(leg.FunctionalCurrency, bookCurrency, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(candidate.Candidate.DryRunResult.Currency,
                    leg?.TransactionCurrency ?? bookCurrency, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The reviewed account binding currency differs from the ledger book or measured journal leg.");
        }
    }

    private static void RequireJournalAccountBindings(IReadOnlyList<PostingLineAccountBindingDto> bindings,
        IReadOnlyList<GeneratedPostingLineDto> generated, JournalEntry entry, bool retained = false)
    {
        if (bindings.Count == 0 || bindings.Count != entry.Lines.Count || bindings.Count != generated.Count)
            throw new InvalidOperationException("The reviewed account binding count differs from the journal.");
        for (var index = 0; index < bindings.Count; index++)
        {
            var binding = bindings[index];
            var line = entry.Lines[index];
            if (binding is null || string.IsNullOrWhiteSpace(binding.ChartAccountNodeId)
                || binding.LineId != generated[index].LineId
                || !string.Equals(binding.AccountPath, generated[index].AccountPath?.Trim(), StringComparison.OrdinalIgnoreCase)
                || binding.AccountName != line.Account.Name || binding.AccountType != line.Account.AccountType.ToString()
                || binding.Symbol != line.Account.Symbol || binding.FinancialAccountId != line.Account.FinancialAccountId
                || binding.SecurityId != line.Account.SecurityId
                || !(retained
                    ? RetainedPostingEquivalence.AccountingAmountsMatch(line.Debit, binding.Debit)
                        && RetainedPostingEquivalence.AccountingAmountsMatch(line.Credit, binding.Credit)
                    : binding.Debit == line.Debit && binding.Credit == line.Credit)
                || binding.Currency != generated[index].Currency || !LedgerDimensionsEqual(line.Dimensions, binding.Dimensions))
                throw new InvalidOperationException($"The reviewed account binding on line {index + 1} differs from the journal.");
        }
    }

    private static LedgerJournalEntryWrite WithAccountBindingEvidence(LedgerJournalEntryWrite write, string? evidence)
    {
        if (evidence is null)
            return write;
        var entry = write.Entry;
        var tags = new Dictionary<string, string>(entry.Metadata.Tags ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase)
        {
            [ResolvedAccountsTag] = evidence
        };
        return write with
        {
            Entry = new JournalEntry(entry.JournalEntryId, entry.Timestamp, entry.Description,
            entry.Lines, entry.Metadata with { Tags = tags })
        };
    }

    private static IReadOnlyList<PostingLineAccountBindingDto>? ReadRetainedAccountBindings(
        LedgerJournalEntryRecord record, out string? evidence)
    {
        evidence = null;
        if (record.Entry.Metadata.Tags?.TryGetValue(ResolvedAccountsTag, out evidence) != true)
            return null;
        try
        {
            return JsonSerializer.Deserialize<PostingLineAccountBindingDto[]>(evidence!, CanonicalJsonOptions)
                ?? throw new InvalidOperationException("The retained account binding evidence is empty.");
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("The retained account binding evidence is invalid.", exception);
        }
    }

    private static AccountingPostingCandidateWriteResult VerifyReplayAccountBindings(
        LedgerJournalEntryRecord existing, AccountingPostingCandidateWriteResult rebuilt,
        string approvalId, IReadOnlyList<PostingLineAccountBindingDto>? reviewed)
    {
        var retained = ReadRetainedAccountBindings(existing, out var evidence);
        if (retained is null)
        {
            if (existing.Entry.Metadata.EvidenceReferences.Any(item => item.SubjectType == "PostingAccountBinding"))
                throw new InvalidOperationException("The retained approval is missing its reviewed account binding evidence.");
            if (reviewed is not null)
                throw new InvalidOperationException("The historical posting has no retained account binding to verify against the supplied preview.");
            return rebuilt with { Candidate = rebuilt.Candidate with { ResolvedAccounts = null } };
        }

        RequireReviewedAccounts(reviewed, rebuilt);
        RequireJournalAccountBindings(retained, rebuilt.Candidate.GeneratedPostingLines, existing.Entry, retained: true);
        if (!AccountBindingsMatch(retained, reviewed))
            throw new InvalidOperationException($"Ledger book '{existing.AggregateId:D}' already retains journal '{existing.Entry.JournalEntryId:D}' " +
                $"for source event '{existing.SourceEventId:D}' with different accounting content (reviewed account binding).");
        var digest = Sha256Digest.ComputeUtf8(evidence!);
        if (!existing.Entry.Metadata.EvidenceReferences.Any(item => item.EvidenceId == approvalId
            && item.Kind == nameof(AccountingPostingEvidenceKindDto.Approval) && item.SubjectType == "PostingAccountBinding"
            && item.ContentHash == digest))
            throw new InvalidOperationException("The retained approval evidence does not identify this reviewed account binding.");
        return rebuilt with
        {
            Write = WithAccountBindingEvidence(rebuilt.Write!, evidence),
            Candidate = rebuilt.Candidate with { ResolvedAccounts = retained }
        };
    }

    private static void RequireAssetJournalAccountBindings(PostingRuleJournalCandidateResultDto retained, LedgerJournalEntryRecord record)
    {
        var journalBindings = ReadRetainedAccountBindings(record, out _);
        if (!AccountBindingsMatch(journalBindings, retained.ResolvedAccounts))
            throw new InvalidOperationException("Retained journal account binding evidence differs from its reviewed Drafted result.");
        if (journalBindings is not null)
            RequireJournalAccountBindings(journalBindings, retained.GeneratedPostingLines, record.Entry, retained: true);
    }
}
