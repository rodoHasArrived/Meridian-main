using System.Globalization;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Reconciliation;
using Meridian.Domain.Reconciliation;

namespace Meridian.FinancialOperations.Reconciliation;

/// <summary>
/// Enrich the ledger engine's actual assignments without introducing a second cash leg.
/// A bank feed can withhold an automatic match, never create one.
/// </summary>
internal static class BankActivityEvidenceMatcher
{
    internal static StatementMatchingResult Apply(CanonicalStatementImport import,
        IReadOnlyList<NormalizedStatementTransaction> transactions,
        IReadOnlyDictionary<string, CanonicalStatementRow> rows,
        IReadOnlyList<InternalLedgerTransaction> ledger, StatementBankActivity bank,
        StatementToleranceProfile profile, StatementMatchingResult matched, IAccountingCalendar? calendar)
    {
        var movements = Bind(import, transactions, rows, bank);
        var decisions = new BankActivityAssignment(bank, profile, import.StatementPeriodStart, import.StatementPeriodEnd, calendar);
        var native = ledger.ToDictionary(t => t.TransactionId, StringComparer.Ordinal);
        var output = new List<StatementMatchResult>();
        var digest = bank.Digest;
        foreach (var result in matched.Results)
        {
            if (result.Kind != StatementMatchKind.Transaction)
            {
                output.Add(result);
                continue;
            }

            var references = result.AllBrokerEvidenceReferences.OrderBy(id => movements[id].Ordinal).ToArray();
            var source = references.Select(id => movements[id]).ToArray();
            var books = result.InternalRecords.OfType<InternalLedgerTransaction>().Select(t => native[t.TransactionId]).ToArray();
            var allocations = source.Select(decisions.For).ToArray();
            var feed = allocations.SelectMany(a => a.Rows).OrderBy(r => r.LineId).ToArray();
            var status = !bank.Current ? "Stale" :
                books.Any(t => !string.Equals(t.Currency, bank.Currency, StringComparison.OrdinalIgnoreCase)) ? "CurrencyConflict" :
                source.Length == 0 ? "LedgerOnly" :
                allocations.FirstOrDefault(a => a.Status is not ("Confirmed" or "StatementOnly"))?.Status ??
                (bank.FeedConnected ? "Confirmed" : "StatementOnly");
            var rules = allocations.Length == 0 ? ["bank-ledger-only-v1"] :
                allocations.Select(a => a.Rule).Distinct().Order(StringComparer.Ordinal).ToArray();
            var evidence = Evidence(string.Join(" + ", rules), status, allocations.Sum(a => a.Count), bank,
                source, feed, books.SelectMany(t => t.LedgerEntryIds).Order().ToArray(), digest) with
            {
                Classifications = references.Length == 0 ? null : references.Select(id =>
                    BankMovementClassifier.Classify(rows[id], movements[id], status)).ToArray()
            };

            var reviewed = result with { BankActivity = evidence, RuleIds = [.. result.RuleIds, .. rules] };
            if (status is not ("Confirmed" or "StatementOnly" or "LedgerOnly"))
            {
                reviewed = reviewed with
                {
                    MatchTier = StatementMatchTier.Candidate,
                    BreakCode = Code(status),
                    Confidence = 0m,
                    Explanation = $"{Explanation(status)} {result.Explanation}"
                };
            }
            else if (books.Length == 0 && source.Length > 0 && result.MatchTier == StatementMatchTier.Unmatched)
            {
                reviewed = reviewed with
                {
                    BreakCode = result.BreakCode ?? "BANK_LEDGER_MISSING",
                    Explanation = "No posted ledger entry corroborates this statement movement. " + result.Explanation
                };
            }
            output.Add(reviewed);
        }

        // Do not synthesize a statement line or journal item for an unallocated bank movement.
        foreach (var row in decisions.Unallocated())
        {
            const string rule = "bank-feed-only-v1";
            var status = decisions.Contested(row.LineId) ? "Ambiguous" : "FeedOnly";
            output.Add(new StatementMatchResult(StatementMatchKind.Transaction, StatementMatchTier.Unmatched,
                0m, [rule], $"bank-feed:{row.LineId:D}", null, new(), new(), Explanation(status))
            {
                BreakCode = Code(status),
                BankActivity = Evidence(rule, status, 0, bank, [], [row], [], digest)
            });
        }
        return new(output);
    }

    private static Dictionary<string, BankStatementMovement> Bind(CanonicalStatementImport import,
        IReadOnlyList<NormalizedStatementTransaction> transactions,
        IReadOnlyDictionary<string, CanonicalStatementRow> rows, StatementBankActivity bank)
    {
        if (!Guid.TryParse(import.FundAccountId, out var accountId) || accountId != bank.AccountId ||
            !Sha256Digest.FixedEquals(import.SourceFileHash, bank.SourceDigest) ||
            (import.ExpectedBankStatementReceiptId is { } expected && expected != bank.ReceiptId) ||
            bank.StatementDate < import.StatementPeriodStart || bank.StatementDate > import.StatementPeriodEnd ||
            bank.ReceiptId == Guid.Empty || bank.BatchId == Guid.Empty || bank.Revision < 1 ||
            transactions.Count != bank.Movements.Count || (!bank.FeedConnected && bank.Booked.Count != 0) ||
            bank.Movements.Select(m => m.LineId).Distinct().Count() != transactions.Count ||
            bank.Movements.Select(m => m.Ordinal).Distinct().Count() != transactions.Count ||
            bank.Booked.Select(r => r.LineId).Distinct().Count() != bank.Booked.Count ||
            bank.Booked.Any(r => r.Date < import.StatementPeriodStart || r.Date > import.StatementPeriodEnd ||
                r.ReceiptId == Guid.Empty || r.BatchId == Guid.Empty || r.LineId == Guid.Empty || r.Revision < 1))
            throw new InvalidDataException("Bank reconciliation evidence does not identify the retained statement and period.");

        var ordered = transactions.OrderBy(t => rows[t.EvidenceReference].SourceRowNumber);
        var members = new Dictionary<string, BankStatementMovement>(StringComparer.Ordinal);
        foreach (var (transaction, movement) in ordered.Zip(bank.Movements.OrderBy(m => m.Ordinal)))
        {
            var row = rows[transaction.EvidenceReference];
            if (row.ImportId != import.ImportId || row.Currency != bank.Currency || row.CashAmount != movement.Amount ||
                row.TradeDate != movement.Date || (row.SettlementDate ?? row.TradeDate) != movement.ValueDate ||
                (row.ExternalTransactionId ?? "") != (movement.ExternalId ?? "") ||
                movement.LineId == Guid.Empty || movement.Ordinal < 1 ||
                !members.TryAdd(transaction.EvidenceReference, movement))
                throw new InvalidDataException("A canonical movement disagrees with its bank publication.");
        }
        return members;
    }

    private static BankActivityMatchEvidence Evidence(string rule, string status, int candidates,
        StatementBankActivity bank, BankStatementMovement[] movements, BookedBankActivity[] feed,
        Guid[] ledgerIds, string digest)
    {
        decimal? source = movements.Length == 0 ? null : movements.Sum(m => m.Amount);
        decimal? booked = feed.Length == 0 ? null : feed.Sum(r => r.Amount);
        return new(rule, status, candidates, bank.AccountId, bank.Currency, bank.ReceiptId, bank.BatchId, bank.Revision,
            movements.Select(m => m.LineId).ToArray(),
            feed.Select(r => new BankActivityAllocation(r.ReceiptId, r.BatchId, r.LineId, r.Revision, r.Date,
                r.Amount.ToString(CultureInfo.InvariantCulture))).ToArray(),
            ledgerIds, Exact(source), Exact(booked),
            status is "Confirmed" or "AmountConflict" or "DateConflict" ? Exact(source - booked) : null, digest);
    }

    private static string? Exact(decimal? value) => value?.ToString(CultureInfo.InvariantCulture);

    private static string Code(string status) => status switch
    {
        "Stale" => "BANK_ACTIVITY_STALE",
        "Ambiguous" => "BANK_ACTIVITY_AMBIGUOUS",
        "AmountConflict" => "BANK_ACTIVITY_AMOUNT",
        "DateConflict" => "BANK_ACTIVITY_DATE",
        "CurrencyConflict" => "BANK_ACTIVITY_CURRENCY",
        "FeedOnly" => "BANK_ACTIVITY_FEED_ONLY",
        _ => "BANK_ACTIVITY_MISSING"
    };

    private static string Explanation(string status) => status switch
    {
        "Stale" => "Bank evidence changed or is incomplete. Reconcile the authoritative statement again.",
        "Ambiguous" => "Multiple assignments are possible. Review the bank movements together.",
        "AmountConflict" => "The bank identifier agrees but the signed amounts differ.",
        "DateConflict" => "The payment falls outside the statement period or booking and value date policy.",
        "CurrencyConflict" => "Bank and ledger movements have different native currencies.",
        "FeedOnly" => "A booked bank movement has no corresponding statement line.",
        _ => "No posted bank movement corroborates this statement line."
    };
}
