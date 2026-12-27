using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.FinancialOperations.Ledger;

public static partial class PostedBalanceExplanationEngine
{
    private sealed record SelectedSource(LedgerJournalEntryRecord Record, LedgerEntry Line,
        decimal Amount, string SourceFingerprint, IReadOnlyList<JournalEvidenceReference> EvidenceReferences);

    private static Dictionary<(Guid JournalId, Guid EntryId), SelectedSource> SelectSources(
        PostedPeriodComparisonDto comparison,
        string accountKey,
        IReadOnlyList<LedgerJournalEntryRecord> source,
        IReadOnlyList<LedgerJournalEntryDto> projected)
    {
        if (source.Select(row => row.Entry.JournalEntryId).Distinct().Count() != source.Count
            || projected.Select(row => row.JournalEntryId).Distinct().Count() != projected.Count)
            throw new InvalidDataException("Duplicate retained or projected journal identities prevent a complete explanation.");
        var records = source.ToDictionary(row => row.Entry.JournalEntryId);
        var selected = new Dictionary<(Guid JournalId, Guid EntryId), SelectedSource>();
        var seenIds = new HashSet<Guid>();
        foreach (var journal in projected)
        {
            foreach (var line in journal.Lines)
            {
                if (line.EntryId == Guid.Empty || !seenIds.Add(line.EntryId) || line.JournalEntryId != journal.JournalEntryId)
                    throw new InvalidDataException("Duplicate, missing or conflicting posted line identities prevent a complete explanation.");
                if (PostedComparisonAccountIdentity.CreateKey(line) != accountKey)
                    continue;
                if (!records.TryGetValue(journal.JournalEntryId, out var record)
                    || journal.LedgerBookId != comparison.LedgerBookId || record.PeriodId != journal.PeriodId
                    || record.CreatedAt > comparison.AsOf || journal.CreatedAt != record.CreatedAt
                    || record.AccountingBasis != comparison.AccountingBasis
                    || record.AccountingPolicyId != comparison.AccountingPolicyId
                    || record.AccountingPolicyVersion != comparison.AccountingPolicyVersion)
                    throw new InvalidDataException("A contributing posted line cannot be bound to the declared book, period, basis, policy and knowledge cutoff.");
                var rawLines = record.Entry.Lines.Where(item => item.EntryId == line.EntryId).ToArray();
                if (rawLines.Length != 1)
                    throw new InvalidDataException("A contributing immutable journal line is missing or ambiguous.");
                var raw = rawLines[0];
                if (raw.JournalEntryId != line.JournalEntryId || raw.Timestamp != line.Timestamp
                    || raw.Debit != line.Debit || raw.Credit != line.Credit
                    || raw.Account.Name != line.AccountName || raw.Account.AccountType.ToString() != line.AccountType
                    || raw.Account.SecurityId != line.SecurityId || raw.Account.Symbol != line.Symbol
                    || !string.Equals(raw.Account.FinancialAccountId, line.FinancialAccountId, StringComparison.OrdinalIgnoreCase)
                    || raw.Currency is { } currency && currency.FunctionalCurrency != comparison.Currency)
                    throw new InvalidDataException("Projected financial operands or canonical account identity disagree with the retained posting.");
                if (!record.Entry.IsBalanced)
                    throw new InvalidDataException("An unbalanced source journal cannot establish a posted explanation.");
                var subjectId = PostedLedgerEvidenceScope.CreateLineSubjectId(comparison.FundProfileId,
                    comparison.LedgerBookId, record.PeriodId, raw);
                var evidence = record.Entry.Metadata.EvidenceReferences
                    .Where(reference => PostedLedgerEvidenceScope.AppliesToLine(reference, subjectId)).ToArray();
                if (evidence.Any(reference => reference.RetainedAtUtc > comparison.AsOf
                    || reference.ReviewedAtUtc > comparison.AsOf))
                    throw new InvalidDataException("A contributing evidence reference was retained or reviewed after the declared knowledge cutoff. A bounded explanation cannot use later support.");
                var amount = Meridian.Ledger.Ledger.CalculateNetBalance(raw.Account.AccountType, raw.Debit, raw.Credit);
                selected.Add((journal.JournalEntryId, line.EntryId),
                    new(record, raw, amount, Sha256Digest.ComputeUtf8(JsonSerializer.Serialize(record)), evidence));
            }
        }
        return selected;
    }
}
